using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TripoFoliage.Core.Api;

namespace TripoFoliage.Core.Domain
{
    public sealed class RecoveryReport
    {
        public List<string> CancelledUnsentJobIds { get; } = new List<string>();
        public List<string> ReconciledFromHistoryJobIds { get; } = new List<string>();
        public List<string> ResumedPollingJobIds { get; } = new List<string>();
        public List<string> PendingAttentionJobIds { get; } = new List<string>();
    }

    /// <summary>
    /// Handles Domain Reload / startup recovery and delayed reconciliation for SubmitUnknown tasks.
    /// Respects Tripo v3 contract: GET /v3/account/usage/history only lists succeeded tasks,
    /// so SubmitUnknown requires a cooldown window + final history check before user abandonment.
    /// </summary>
    public sealed class TaskRecoveryService
    {
        public static readonly TimeSpan DefaultAbandonCooldown = TimeSpan.FromMinutes(3);

        private readonly JsonTaskStore _store;
        private readonly ITripoApiClient _api;
        private readonly Func<DateTimeOffset> _utcNow;

        public TaskRecoveryService(JsonTaskStore store, ITripoApiClient api, Func<DateTimeOffset>? utcNow = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        }

        public async Task<RecoveryReport> RecoverOnStartupAsync(CancellationToken ct)
        {
            var report = new RecoveryReport();
            var tasks = _store.GetAll();

            // 1. Clean up tasks that never sent HTTP POST
            foreach (var t in tasks.Where(x => x.RemoteState == RemoteExecutionState.NotSubmitted && x.Resolution == ManualResolutionState.Open))
            {
                _store.Mutate(t.LocalJobId, "startup-cancel-unsent", x =>
                {
                    x.RemoteState = RemoteExecutionState.Cancelled;
                    x.BillingState = BillingState.Refunded;
                    x.ErrorMessage = "Cancelled on startup before HTTP submission.";
                });
                report.CancelledUnsentJobIds.Add(t.LocalJobId);
            }

            // 2. Try delayed reconciliation for SubmitUnknown tasks via usage/history (matches external_task_id)
            var unknowns = tasks.Where(x => x.RemoteState == RemoteExecutionState.SubmitUnknown && x.Resolution == ManualResolutionState.Open).ToList();
            if (unknowns.Count > 0)
            {
                var earliest = unknowns.Min(u => u.CreatedAtUtc) - TimeSpan.FromMinutes(2);
                var latest = _utcNow() + TimeSpan.FromMinutes(2);
                var historyItems = await _api.ListAllUsageHistoryAsync(earliest, latest, ct).ConfigureAwait(false);
                var byExternalId = historyItems
                    .Where(h => !string.IsNullOrWhiteSpace(h.ExternalTaskId))
                    .GroupBy(h => h.ExternalTaskId!, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

                foreach (var u in unknowns)
                {
                    if (byExternalId.TryGetValue(u.LocalJobId, out var hit))
                    {
                        _store.Mutate(u.LocalJobId, "reconciled-from-usage-history", x =>
                        {
                            x.RemoteTaskId = hit.TaskId;
                            x.RemoteState = RemoteExecutionState.Succeeded;
                            x.BillingState = BillingState.Charged;
                            x.ActualCreditsCharged = hit.CreditsConsumed;
                            x.ActualCostUsd = hit.CostAmountDecimal;
                            x.ArtifactState = ArtifactAvailabilityState.Downloadable;
                            x.Resolution = ManualResolutionState.LinkedRemote;
                            x.ErrorMessage = null;
                        });
                        report.ReconciledFromHistoryJobIds.Add(u.LocalJobId);
                    }
                    else
                    {
                        report.PendingAttentionJobIds.Add(u.LocalJobId);
                    }
                }
            }

            // 3. Report tasks ready to resume polling or download
            foreach (var t in _store.GetAll())
            {
                if (t.Resolution == ManualResolutionState.Open &&
                    (t.RemoteState == RemoteExecutionState.Polling ||
                     (t.RemoteState == RemoteExecutionState.Succeeded && t.ArtifactState == ArtifactAvailabilityState.Downloadable)))
                {
                    report.ResumedPollingJobIds.Add(t.LocalJobId);
                }
                else if (t.RequiresAttention && !report.PendingAttentionJobIds.Contains(t.LocalJobId))
                {
                    report.PendingAttentionJobIds.Add(t.LocalJobId);
                }
            }

            return report;
        }

        public ProviderTask LinkRemoteTaskIdManually(string localJobId, string remoteTaskId)
        {
            if (string.IsNullOrWhiteSpace(remoteTaskId))
                throw new ArgumentException("remoteTaskId is required.", nameof(remoteTaskId));

            return _store.Mutate(localJobId, "manual-link-remote-task", t =>
            {
                t.RemoteTaskId = remoteTaskId.Trim();
                if (t.RemoteState == RemoteExecutionState.SubmitUnknown)
                    t.RemoteState = RemoteExecutionState.Polling;
                t.Resolution = ManualResolutionState.LinkedRemote;
                t.ErrorMessage = null;
            });
        }

        /// <summary>
        /// Safely abandons tracking of a RequiresAttention task (e.g., ExpiredUnrecoverable or post-cooldown SubmitUnknown).
        /// For SubmitUnknown: enforces cooldown AND runs a final usage/history check first.
        /// For Charged/ExpiredUnrecoverable: preserves billing facts so SpendingPolicy never undercounts.
        /// </summary>
        public async Task<(bool Abandoned, ProviderTask Task, string Message)> AbandonTrackingAsync(
            string localJobId,
            bool userAcknowledgedDuplicateBillingRisk,
            CancellationToken ct)
        {
            var task = _store.GetByLocalJobId(localJobId)
                ?? throw new KeyNotFoundException($"ProviderTask '{localJobId}' not found.");

            if (!task.RequiresAttention)
                return (false, task, "Task does not require attention.");

            // Case 1: Remote succeeded, but 7-day files expired -> safe to abandon tracking while preserving BillingState=Charged
            if (task.RemoteState == RemoteExecutionState.Succeeded && task.ArtifactState == ArtifactAvailabilityState.ExpiredUnrecoverable)
            {
                var updated = _store.Mutate(localJobId, "abandon-expired-artifact", t =>
                {
                    t.Resolution = ManualResolutionState.AbandonedByUser;
                });
                return (true, updated, "Expired task archived. Charged credits remain recorded in ledger.");
            }

            // Case 2: SubmitUnknown -> enforce cooldown + final usage/history check + explicit user acknowledgment
            if (task.RemoteState == RemoteExecutionState.SubmitUnknown)
            {
                var elapsed = _utcNow() - task.CreatedAtUtc;
                if (elapsed < DefaultAbandonCooldown)
                {
                    var remain = (int)Math.Ceiling((DefaultAbandonCooldown - elapsed).TotalSeconds);
                    return (false, task, $"Cooldown active ({remain}s remaining). Remote task may still be queued/running and absent from usage/history.");
                }

                // Final check against usage/history before allowing abandonment
                var history = await _api.ListAllUsageHistoryAsync(task.CreatedAtUtc - TimeSpan.FromMinutes(2), _utcNow() + TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
                var hit = history.FirstOrDefault(h => string.Equals(h.ExternalTaskId, task.LocalJobId, StringComparison.Ordinal));
                if (hit != null)
                {
                    var recovered = _store.Mutate(localJobId, "final-check-recovered", t =>
                    {
                        t.RemoteTaskId = hit.TaskId;
                        t.RemoteState = RemoteExecutionState.Succeeded;
                        t.BillingState = BillingState.Charged;
                        t.ActualCreditsCharged = hit.CreditsConsumed;
                        t.ActualCostUsd = hit.CostAmountDecimal;
                        t.ArtifactState = ArtifactAvailabilityState.Downloadable;
                        t.Resolution = ManualResolutionState.LinkedRemote;
                        t.ErrorMessage = null;
                    });
                    return (false, recovered, $"Recovered existing remote task {hit.TaskId} from usage history; no need to resubmit.");
                }

                if (!userAcknowledgedDuplicateBillingRisk)
                {
                    return (false, task, "User must explicitly acknowledge potential duplicate billing risk before abandoning SubmitUnknown.");
                }

                var abandoned = _store.Mutate(localJobId, "abandon-submit-unknown", t =>
                {
                    t.Resolution = ManualResolutionState.AbandonedByUser;
                    t.ErrorMessage = "User abandoned tracking after cooldown and final history check.";
                });
                return (true, abandoned, "Tracking abandoned by user.");
            }

            return (false, task, "Unhandled attention state.");
        }
    }
}
