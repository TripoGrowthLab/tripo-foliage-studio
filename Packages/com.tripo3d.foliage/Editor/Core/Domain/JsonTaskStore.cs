using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace TripoFoliage.Core.Domain
{
    public sealed class SpendingPolicy
    {
        public decimal? ProjectCapCredits { get; set; }
        public decimal? SingleTaskMaxCredits { get; set; } = 150m;
    }

    public sealed class SpendingCheckResult
    {
        public bool Allowed { get; }
        public decimal ObservedSpentAndReservedCredits { get; }
        public string? RejectionReason { get; }

        private SpendingCheckResult(bool allowed, decimal observed, string? reason)
        {
            Allowed = allowed;
            ObservedSpentAndReservedCredits = observed;
            RejectionReason = reason;
        }

        public static SpendingCheckResult Allow(decimal observed) => new SpendingCheckResult(true, observed, null);
        public static SpendingCheckResult Deny(decimal observed, string reason) => new SpendingCheckResult(false, observed, reason);
    }

    /// <summary>
    /// Single-writer atomic JSON ledger stored in user-level persistent storage (outside Unity Library/).
    /// Zero native SQLite dependency.
    /// </summary>
    public sealed class JsonTaskStore
    {
        private readonly string _ledgerPath;
        private readonly string _auditLogPath;
        private readonly object _sync = new object();
        private readonly List<ProviderTask> _tasks = new List<ProviderTask>();

        public string LedgerPath => _ledgerPath;

        public JsonTaskStore(string ledgerDirectory)
        {
            if (string.IsNullOrWhiteSpace(ledgerDirectory))
                throw new ArgumentException("ledgerDirectory is required.", nameof(ledgerDirectory));
            Directory.CreateDirectory(ledgerDirectory);
            _ledgerPath = Path.Combine(ledgerDirectory, "tasks.json");
            _auditLogPath = Path.Combine(ledgerDirectory, "tasks-audit.jsonl");
            LoadFromDisk();
        }

        public IReadOnlyList<ProviderTask> GetAll()
        {
            lock (_sync)
            {
                return _tasks.OrderBy(t => t.CreatedAtUtc).Select(Clone).ToList();
            }
        }

        public IReadOnlyList<ProviderTask> GetForPlant(string plantId)
        {
            lock (_sync)
            {
                return _tasks
                    .Where(t => string.Equals(t.CorrelatedPlantId, plantId, StringComparison.Ordinal))
                    .OrderBy(t => t.CreatedAtUtc)
                    .Select(Clone)
                    .ToList();
            }
        }

        public ProviderTask? GetByLocalJobId(string localJobId)
        {
            lock (_sync)
            {
                var found = _tasks.FirstOrDefault(t => string.Equals(t.LocalJobId, localJobId, StringComparison.Ordinal));
                return found != null ? Clone(found) : null;
            }
        }

        public ProviderTask? FindReusableSucceeded(ProviderTaskKind kind, string inputDigest, Func<string, bool> blobExists)
        {
            lock (_sync)
            {
                var found = _tasks
                    .Where(t => t.Kind == kind &&
                                t.InputDigest == inputDigest &&
                                t.RemoteState == RemoteExecutionState.Succeeded &&
                                t.ArtifactState == ArtifactAvailabilityState.StagedLocal &&
                                !t.Dismissed &&
                                !string.IsNullOrWhiteSpace(t.OutputArtifactSha256) &&
                                blobExists(t.OutputArtifactSha256!))
                    .OrderByDescending(t => t.CreatedAtUtc)
                    .FirstOrDefault();
                return found != null ? Clone(found) : null;
            }
        }

        /// <summary>
        /// Computes locally observable spend (Charged + in-flight Reserved/Unknown estimates).
        /// Never excludes abandoned/expired tasks whose credits were already charged.
        /// </summary>
        public decimal GetObservedCreditsCommitted(string accountScope, TripoRegion region)
        {
            lock (_sync)
            {
                decimal total = 0m;
                foreach (var t in _tasks)
                {
                    if (!string.Equals(t.AccountScope, accountScope, StringComparison.Ordinal) || t.Region != region)
                        continue;

                    if (t.BillingState == BillingState.Charged)
                        total += t.ActualCreditsCharged ?? t.EstimatedCredits;
                    else if (t.BillingState == BillingState.Reserved ||
                             (t.BillingState == BillingState.Unknown && t.BlocksConcurrentSubmission))
                        total += t.EstimatedCredits;
                }
                return total;
            }
        }

        public SpendingCheckResult CheckSpending(string accountScope, TripoRegion region, decimal estimatedCredits, SpendingPolicy policy)
        {
            decimal observed = GetObservedCreditsCommitted(accountScope, region);
            if (policy.SingleTaskMaxCredits.HasValue && estimatedCredits > policy.SingleTaskMaxCredits.Value)
            {
                return SpendingCheckResult.Deny(observed,
                    $"Estimated task cost ({estimatedCredits:F1} credits) exceeds single-task limit ({policy.SingleTaskMaxCredits.Value:F1}).");
            }
            if (policy.ProjectCapCredits.HasValue && observed + estimatedCredits > policy.ProjectCapCredits.Value)
            {
                return SpendingCheckResult.Deny(observed,
                    $"Locally observed spend ({observed:F1}) + estimate ({estimatedCredits:F1}) exceeds project cap ({policy.ProjectCapCredits.Value:F1} credits).");
            }
            return SpendingCheckResult.Allow(observed);
        }

        /// <summary>
        /// Atomically acquires the per-(plantId, kind) submission mutex, validates spending cap, and persists a NotSubmitted task.
        /// </summary>
        public ProviderTask CreatePreparedTask(
            string accountScope,
            TripoRegion region,
            ProviderTaskKind kind,
            string wireModel,
            string inputDigest,
            string plantId,
            decimal estimatedCredits,
            SpendingPolicy policy,
            string? requestSummary = null)
        {
            lock (_sync)
            {
                var blocking = _tasks.FirstOrDefault(t =>
                    string.Equals(t.CorrelatedPlantId, plantId, StringComparison.Ordinal) &&
                    t.Kind == kind &&
                    t.BlocksConcurrentSubmission);

                if (blocking != null)
                {
                    throw new InvalidOperationException(
                        $"Cannot submit new {kind} task for plant '{plantId}': existing task '{blocking.LocalJobId}' is still active or requires attention (remote={blocking.RemoteState}, artifact={blocking.ArtifactState}, resolution={blocking.Resolution}).");
                }

                var spend = CheckSpending(accountScope, region, estimatedCredits, policy);
                if (!spend.Allowed)
                    throw new InvalidOperationException(spend.RejectionReason);

                var now = DateTimeOffset.UtcNow;
                var task = new ProviderTask
                {
                    LocalJobId = Guid.NewGuid().ToString("D"),
                    AccountScope = accountScope,
                    Region = region,
                    Kind = kind,
                    WireModel = wireModel,
                    InputDigest = inputDigest,
                    CorrelatedPlantId = plantId,
                    RemoteState = RemoteExecutionState.NotSubmitted,
                    BillingState = BillingState.Unknown,
                    ArtifactState = ArtifactAvailabilityState.None,
                    Resolution = ManualResolutionState.Open,
                    EstimatedCredits = estimatedCredits,
                    RequestSummary = requestSummary,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                };

                _tasks.Add(task);
                PersistLocked("create", task);
                return Clone(task);
            }
        }

        public ProviderTask Mutate(string localJobId, string reason, Action<ProviderTask> mutator)
        {
            lock (_sync)
            {
                var task = _tasks.FirstOrDefault(t => string.Equals(t.LocalJobId, localJobId, StringComparison.Ordinal))
                    ?? throw new KeyNotFoundException($"ProviderTask '{localJobId}' not found.");

                var prevRemote = task.RemoteState;
                mutator(task);
                ValidateInvariants(prevRemote, task);
                task.UpdatedAtUtc = DateTimeOffset.UtcNow;
                if ((task.RemoteState == RemoteExecutionState.Failed || task.RemoteState == RemoteExecutionState.Cancelled) && task.TerminalAtUtc == null)
                    task.TerminalAtUtc = task.UpdatedAtUtc;
                if (task.RemoteState == RemoteExecutionState.Succeeded && task.ArtifactState == ArtifactAvailabilityState.StagedLocal && task.TerminalAtUtc == null)
                    task.TerminalAtUtc = task.UpdatedAtUtc;

                PersistLocked(reason, task);
                return Clone(task);
            }
        }

        private static void ValidateInvariants(RemoteExecutionState prevRemote, ProviderTask task)
        {
            // Terminal remote states cannot revert back to NotSubmitted / Polling
            if ((prevRemote == RemoteExecutionState.Failed || prevRemote == RemoteExecutionState.Cancelled) &&
                task.RemoteState != prevRemote)
            {
                throw new InvalidOperationException($"Illegal remote state transition: {prevRemote} -> {task.RemoteState}.");
            }
            if (prevRemote == RemoteExecutionState.Succeeded && task.RemoteState != RemoteExecutionState.Succeeded)
            {
                throw new InvalidOperationException($"Succeeded remote state is irreversible ({prevRemote} -> {task.RemoteState}).");
            }
            if (task.RemoteState == RemoteExecutionState.Polling && string.IsNullOrWhiteSpace(task.RemoteTaskId))
            {
                throw new InvalidOperationException("Polling state requires non-empty RemoteTaskId.");
            }
            if (task.ArtifactState == ArtifactAvailabilityState.StagedLocal && string.IsNullOrWhiteSpace(task.OutputArtifactSha256))
            {
                throw new InvalidOperationException("StagedLocal artifact state requires OutputArtifactSha256.");
            }
        }

        private void LoadFromDisk()
        {
            if (!File.Exists(_ledgerPath)) return;
            var json = File.ReadAllText(_ledgerPath);
            if (string.IsNullOrWhiteSpace(json)) return;
            var loaded = JsonConvert.DeserializeObject<List<ProviderTask>>(json);
            if (loaded != null)
            {
                _tasks.Clear();
                _tasks.AddRange(loaded);
            }
        }

        private void PersistLocked(string eventName, ProviderTask changed)
        {
            var json = JsonConvert.SerializeObject(_tasks, Formatting.Indented);
            string tmp = _ledgerPath + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp, json);
            if (File.Exists(_ledgerPath))
            {
                File.Replace(tmp, _ledgerPath, null);
            }
            else
            {
                File.Move(tmp, _ledgerPath);
            }

            try
            {
                var auditLine = JsonConvert.SerializeObject(new
                {
                    at = DateTimeOffset.UtcNow,
                    ev = eventName,
                    jobId = changed.LocalJobId,
                    remoteId = changed.RemoteTaskId,
                    remote = changed.RemoteState.ToString(),
                    billing = changed.BillingState.ToString(),
                    artifact = changed.ArtifactState.ToString(),
                    resolution = changed.Resolution.ToString(),
                    credits = changed.ActualCreditsCharged
                });
                File.AppendAllText(_auditLogPath, auditLine + Environment.NewLine);
            }
            catch
            {
                // Audit log is best-effort diagnostics; tasks.json is the sole source of truth.
            }
        }

        private static ProviderTask Clone(ProviderTask src)
        {
            return JsonConvert.DeserializeObject<ProviderTask>(JsonConvert.SerializeObject(src))!;
        }
    }
}
