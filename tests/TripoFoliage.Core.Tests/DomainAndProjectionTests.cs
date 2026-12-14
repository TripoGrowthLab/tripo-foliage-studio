using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using TripoFoliage.Core.Api;
using TripoFoliage.Core.Domain;
using Xunit;

namespace TripoFoliage.Core.Tests
{
    internal sealed class StubApiForRecovery : ITripoApiClient
    {
        public TripoRegion Region => TripoRegion.Global;
        public List<TripoUsageHistoryItem> HistoryItems { get; } = new List<TripoUsageHistoryItem>();

        public Task<TripoBalanceData> GetBalanceAsync(CancellationToken ct) => Task.FromResult(new TripoBalanceData { Balance = 1000m });
        public Task<string> UploadImageAsync(string fileName, byte[] bytes, string mimeType, CancellationToken ct) => Task.FromResult("file_stub");
        public Task<string> CreateImageToImageAsync(ImageToImageRequest request, CancellationToken ct) => Task.FromResult("remote_2d");
        public Task<string> CreateImageToModelAsync(ImageToModelRequest request, CancellationToken ct) => Task.FromResult("remote_3d");
        public Task<TripoTaskDetailData> GetTaskAsync(string taskId, CancellationToken ct) => Task.FromResult(new TripoTaskDetailData { TaskId = taskId, Status = "success" });
        public Task<byte[]> DownloadArtifactAsync(string signedUrl, CancellationToken ct) => Task.FromResult(Array.Empty<byte>());
        public Task<IReadOnlyList<TripoUsageHistoryItem>> ListAllUsageHistoryAsync(DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<TripoUsageHistoryItem>>(HistoryItems.ToList());
    }

    public sealed class DomainAndProjectionTests : IDisposable
    {
        private readonly string _tempDir;

        public DomainAndProjectionTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "tripo_foliage_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        [Fact]
        public void PlantSpec_DiscriminatedUnion_RoundTripsAndRejectsInvalidKind()
        {
            var blade = new PlantSpec
            {
                PlantId = "grass_01",
                DisplayName = "Meadow Grass",
                Kind = PlantKind.Blade,
                Payload = new BladePayload { BladeMode = BladeGeometryMode.CurvedStrip, ClusterBladeCount = 7 }
            };

            string json = JsonConvert.SerializeObject(blade);
            Assert.DoesNotContain("Adopted3D", json);
            var back = JsonConvert.DeserializeObject<PlantSpec>(json)!;
            Assert.Equal(PlantKind.Blade, back.Kind);
            Assert.IsType<BladePayload>(back.Payload);
            Assert.False(back.Requires3D);

            string badJson = json.Replace("\"Blade\"", "\"InvalidSpecies\"");
            Assert.Throws<JsonSerializationException>(() => JsonConvert.DeserializeObject<PlantSpec>(badJson));
        }

        [Fact]
        public async Task ProviderTask_ExpiredUnrecoverable_HasCleanEscapeHatchAndPreservesBilling()
        {
            var store = new JsonTaskStore(_tempDir);
            var policy = new SpendingPolicy { ProjectCapCredits = 100m };

            var task = store.CreatePreparedTask("acct1", TripoRegion.Global, ProviderTaskKind.Model3D,
                "v3.1-20260211", "digest_a", "poppy", 40m, policy);

            store.Mutate(task.LocalJobId, "remote-succeeded-then-expired", t =>
            {
                t.RemoteTaskId = "remote_1";
                t.RemoteState = RemoteExecutionState.Succeeded;
                t.BillingState = BillingState.Charged;
                t.ActualCreditsCharged = 40m;
                t.ActualCostUsd = 0.40m;
                t.ArtifactState = ArtifactAvailabilityState.ExpiredUnrecoverable;
            });

            var current = store.GetByLocalJobId(task.LocalJobId)!;
            Assert.True(current.RequiresAttention);
            Assert.True(current.BlocksConcurrentSubmission);

            // Cannot submit concurrent duplicate while unresolved
            Assert.Throws<InvalidOperationException>(() =>
                store.CreatePreparedTask("acct1", TripoRegion.Global, ProviderTaskKind.Model3D,
                    "v3.1-20260211", "digest_a", "poppy", 40m, policy));

            // Abandon tracking of expired file -> unblocks new submission while keeping 40 credits charged in ledger!
            var recovery = new TaskRecoveryService(store, new StubApiForRecovery());
            var (abandoned, updated, _) = await recovery.AbandonTrackingAsync(task.LocalJobId, userAcknowledgedDuplicateBillingRisk: false, CancellationToken.None);

            Assert.True(abandoned);
            Assert.False(updated.RequiresAttention);
            Assert.False(updated.BlocksConcurrentSubmission);
            Assert.Equal(BillingState.Charged, updated.BillingState);
            Assert.Equal(40m, store.GetObservedCreditsCommitted("acct1", TripoRegion.Global));

            // Now a new independent task can be submitted (total 40 + 40 = 80 <= 100 cap)
            var next = store.CreatePreparedTask("acct1", TripoRegion.Global, ProviderTaskKind.Model3D,
                "v3.1-20260211", "digest_b", "poppy", 40m, policy);
            Assert.NotEqual(task.LocalJobId, next.LocalJobId);
        }

        [Fact]
        public async Task SubmitUnknown_EnforcesCooldownAndRecoversFromUsageHistory()
        {
            var store = new JsonTaskStore(_tempDir);
            var api = new StubApiForRecovery();
            var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

            var task = store.CreatePreparedTask("acct1", TripoRegion.Global, ProviderTaskKind.Image2D,
                "chat_image_2.5_flare", "dig2d", "tulip", 10m, new SpendingPolicy());
            store.Mutate(task.LocalJobId, "network-dropped-on-post", t =>
            {
                t.CreatedAtUtc = now;
                t.RemoteState = RemoteExecutionState.SubmitUnknown;
            });

            // 1. Before 3-minute cooldown expires, abandon must be blocked
            var recoveryEarly = new TaskRecoveryService(store, api, () => now + TimeSpan.FromSeconds(45));
            var earlyRes = await recoveryEarly.AbandonTrackingAsync(task.LocalJobId, userAcknowledgedDuplicateBillingRisk: true, CancellationToken.None);
            Assert.False(earlyRes.Abandoned);
            Assert.Contains("Cooldown", earlyRes.Message);

            // 2. When remote task finishes and appears in usage/history with matching external_task_id, recovery links it!
            api.HistoryItems.Add(new TripoUsageHistoryItem
            {
                TaskId = "tripo_real_999",
                ExternalTaskId = task.LocalJobId,
                CreditsConsumed = 10m,
                CostAmountRaw = "0.10",
                Status = "success"
            });

            var recoveryLater = new TaskRecoveryService(store, api, () => now + TimeSpan.FromMinutes(4));
            var report = await recoveryLater.RecoverOnStartupAsync(CancellationToken.None);
            Assert.Contains(task.LocalJobId, report.ReconciledFromHistoryJobIds);

            var reconciled = store.GetByLocalJobId(task.LocalJobId)!;
            Assert.Equal("tripo_real_999", reconciled.RemoteTaskId);
            Assert.Equal(RemoteExecutionState.Succeeded, reconciled.RemoteState);
            Assert.Equal(ArtifactAvailabilityState.Downloadable, reconciled.ArtifactState);
            Assert.Equal(BillingState.Charged, reconciled.BillingState);
        }

        [Fact]
        public void Projector_WitnessScenario_AdoptA_ChangeInput_RunB_LateCallbackA_Restart()
        {
            var style = new StyleSpec();
            var spec = new PlantSpec
            {
                PlantId = "poppy",
                DisplayName = "Poppy",
                Kind = PlantKind.HybridFlower,
                OptionalSourcePhoto = new OptionalPhotoRef { Sha256 = "photo_missing_on_teammate_machine", OriginalFileName = "p.jpg" },
                Payload = new HybridFlowerPayload { HeadFaceLimit = 500 }
            };

            string dig2D_A = DigestUtility.Compute2DInputDigest(style, spec.Kind, "red poppy", "photo_A");
            spec.Adopted2D = new AdoptedArtifact { Sha256 = "sha2d_A", GenerationInputDigest = dig2D_A };
            string dig3D_A = DigestUtility.Compute3DInputDigest(spec)!;
            ((HybridFlowerPayload)spec.Payload).Adopted3D = new AdoptedArtifact { Sha256 = "sha3d_A", GenerationInputDigest = dig3D_A };

            // Step 1: User edits 3D face limit (changing 3D input digest to B) while keeping old Adopted3D = sha3d_A
            ((HybridFlowerPayload)spec.Payload).HeadFaceLimit = 900;
            spec.SpecVersion++;
            string dig3D_B = DigestUtility.Compute3DInputDigest(spec)!;
            Assert.NotEqual(dig3D_A, dig3D_B);

            // Step 2: Late callback for A completes + new task B is Polling
            var tasks = new List<ProviderTask>
            {
                new ProviderTask
                {
                    LocalJobId = "job_3d_late_A",
                    Kind = ProviderTaskKind.Model3D,
                    CorrelatedPlantId = "poppy",
                    InputDigest = dig3D_A,
                    RemoteTaskId = "rA",
                    RemoteState = RemoteExecutionState.Succeeded,
                    ArtifactState = ArtifactAvailabilityState.StagedLocal,
                    OutputArtifactSha256 = "sha3d_late_A",
                    CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-2)
                },
                new ProviderTask
                {
                    LocalJobId = "job_3d_B",
                    Kind = ProviderTaskKind.Model3D,
                    CorrelatedPlantId = "poppy",
                    InputDigest = dig3D_B,
                    RemoteTaskId = "rB",
                    RemoteState = RemoteExecutionState.Polling,
                    CreatedAtUtc = DateTimeOffset.UtcNow
                }
            };

            var existingSources = new HashSet<string> { "sha2d_A.png", "sha3d_A.glb" };
            var proj = PlantStateProjector.Project(
                spec,
                tasks,
                sourceAssetExists: (sha, ext) => existingSources.Contains(sha + ext),
                stagingCandidateExists: sha => sha == "sha3d_late_A",
                generatedAssetExists: _ => false,
                packManifest: null,
                current2DInputDigest: dig2D_A,
                current3DInputDigest: dig3D_B,
                currentSpecDigest: DigestUtility.ComputeLocalBuildSpecDigest(spec),
                currentAtlasDigest: "atlas_1");

            // Assertions:
            // 1) Old adopted 3D is explicitly flagged OutdatedAgainstCurrentSpec (never silently treated as fresh!)
            Assert.Equal(AdoptedFreshnessStatus.OutdatedAgainstCurrentSpec, proj.AdoptedValidity.Model3DFreshness);
            // 2) Free local geometry tuning remains unlocked because Sources/ still has sha2d_A + sha3d_A
            Assert.True(proj.AdoptedValidity.CanEditLocalGeometryNow);
            // 3) Missing local sourcePhoto does NOT cause MissingSourceAssets on teammate machine
            Assert.Equal(LocalBuildStatus.NeedsLocalBuild, proj.LocalBuild.Status);
            // 4) Active B is shown InProgress; late A does not hijack 3D review
            Assert.Equal(CloudStageStatus.InProgress, proj.Cloud3D!.Status);
            Assert.Equal("job_3d_B", proj.Cloud3D.ActiveOrCandidateJobId);

            // Step 3: Even after B finishes and is dismissed, late A (old digest) still never appears as candidate for B
            tasks[1].RemoteState = RemoteExecutionState.Succeeded;
            tasks[1].ArtifactState = ArtifactAvailabilityState.StagedLocal;
            tasks[1].OutputArtifactSha256 = "sha3d_B";

            // Re-roll surfacing check: B differs from adopted sha3d_A -> MUST surface CandidateReadyForReview!
            var projReview = PlantStateProjector.Project(
                spec, tasks, (sha, ext) => existingSources.Contains(sha + ext),
                sha => sha == "sha3d_B" || sha == "sha3d_late_A", _ => false, null,
                dig2D_A, dig3D_B, DigestUtility.ComputeLocalBuildSpecDigest(spec), "atlas_1");
            Assert.Equal(CloudStageStatus.CandidateReadyForReview, projReview.Cloud3D!.Status);
            Assert.Equal("sha3d_B", projReview.Cloud3D.CandidateArtifactSha256);

            // Dismissing B cleanly returns to IdleNeedsGeneration (no deadlock)
            tasks[1].Dismissed = true;
            var projDismissed = PlantStateProjector.Project(
                spec, tasks, (sha, ext) => existingSources.Contains(sha + ext),
                sha => sha == "sha3d_B", _ => false, null,
                dig2D_A, dig3D_B, DigestUtility.ComputeLocalBuildSpecDigest(spec), "atlas_1");
            Assert.Equal(CloudStageStatus.IdleNeedsGeneration, projDismissed.Cloud3D!.Status);
        }

        [Fact]
        public void Projector_MissingAdoptedSourceAsset_StopsRebuildLoop()
        {
            var spec = new PlantSpec
            {
                PlantId = "fern",
                Kind = PlantKind.Blade,
                Adopted2D = new AdoptedArtifact { Sha256 = "missing_sha", GenerationInputDigest = "d1" },
                Payload = new BladePayload()
            };

            var proj = PlantStateProjector.Project(
                spec, Array.Empty<ProviderTask>(),
                sourceAssetExists: (_, __) => false,
                stagingCandidateExists: _ => false,
                generatedAssetExists: _ => false,
                packManifest: null,
                current2DInputDigest: "d1",
                current3DInputDigest: null,
                currentSpecDigest: "sd1",
                currentAtlasDigest: "ad1");

            Assert.Equal(LocalBuildStatus.MissingSourceAssets, proj.LocalBuild.Status);
            Assert.Contains("missing_sha.png", proj.LocalBuild.MissingSourceFiles);
            Assert.False(proj.AdoptedValidity.CanEditLocalGeometryNow);
        }
    }
}
