using System;
using System.Collections.Generic;
using System.Linq;

namespace TripoFoliage.Core.Domain
{
    public enum CloudStageStatus
    {
        IdleNeedsGeneration,
        InProgress,
        CandidateReadyForReview,
        RequiresAttention,
        Failed,
        UpToDateAdopted
    }

    public sealed class CloudStageView
    {
        public ProviderTaskKind Kind { get; set; }
        public CloudStageStatus Status { get; set; }
        public string? ActiveOrCandidateJobId { get; set; }
        public string? CandidateArtifactSha256 { get; set; }
        public RemoteExecutionState? RemoteState { get; set; }
        public ArtifactAvailabilityState? ArtifactState { get; set; }
        public int? ErrorCode { get; set; }
        public string? Message { get; set; }
    }

    public enum AdoptedFreshnessStatus
    {
        NotAdoptedYet,
        Fresh,
        OutdatedAgainstCurrentSpec
    }

    public sealed class AdoptedValidityView
    {
        public AdoptedFreshnessStatus Image2DFreshness { get; set; }
        public AdoptedFreshnessStatus Model3DFreshness { get; set; }
        public bool CanEditLocalGeometryNow { get; set; }
    }

    public enum LocalBuildStatus
    {
        WaitingForAdoptedSources,
        MissingSourceAssets,
        NeedsLocalBuild,
        ReadyInPalette
    }

    public sealed class LocalBuildView
    {
        public LocalBuildStatus Status { get; set; }
        public List<string> MissingSourceFiles { get; set; } = new List<string>();
        public int[] ActualLodTris { get; set; } = Array.Empty<int>();
    }

    public sealed class PlantProjection
    {
        public string PlantId { get; set; } = string.Empty;
        public CloudStageView Cloud2D { get; set; } = new CloudStageView { Kind = ProviderTaskKind.Image2D };
        public CloudStageView? Cloud3D { get; set; }
        public AdoptedValidityView AdoptedValidity { get; set; } = new AdoptedValidityView();
        public LocalBuildView LocalBuild { get; set; } = new LocalBuildView();
    }

    /// <summary>
    /// Pure 3-dimensional orthogonal UI projector.
    /// Guarantees:
    /// 1) Re-rolling an already adopted plant surfaces CandidateReadyForReview without swallowing it.
    /// 2) Dismissing a candidate returns to Idle/UpToDate without mutating immutable remote states.
    /// 3) Changing 2D/crop/tier marks old adopted 3D as OutdatedAgainstCurrentSpec instead of silently reusing it.
    /// 4) Missing Sources/ files return MissingSourceAssets (never infinite rebuild loop), and never inspect local sourcePhoto.
    /// 5) A cloud RequiresAttention on one stage never locks out free local geometry tuning of already adopted sources.
    /// </summary>
    public static class PlantStateProjector
    {
        public static PlantProjection Project(
            PlantSpec spec,
            IReadOnlyList<ProviderTask> tasksForPlant,
            Func<string, string, bool> sourceAssetExists,
            Func<string, bool> stagingCandidateExists,
            Func<string, bool> generatedAssetExists,
            PackBuildManifest? packManifest,
            string current2DInputDigest,
            string? current3DInputDigest,
            string currentSpecDigest,
            string currentAtlasDigest)
        {
            var ordered = tasksForPlant.OrderBy(t => t.CreatedAtUtc).ToList();

            var cloud2D = ProjectCloudStage(
                ProviderTaskKind.Image2D,
                ordered,
                current2DInputDigest,
                spec.Adopted2D,
                stagingCandidateExists);

            CloudStageView? cloud3D = null;
            if (spec.Requires3D)
            {
                cloud3D = ProjectCloudStage(
                    ProviderTaskKind.Model3D,
                    ordered,
                    current3DInputDigest,
                    spec.GetAdopted3D(),
                    stagingCandidateExists);
            }

            var validity = ProjectValidity(spec, current2DInputDigest, current3DInputDigest, sourceAssetExists);
            var build = ProjectLocalBuild(spec, sourceAssetExists, generatedAssetExists, packManifest, currentSpecDigest, currentAtlasDigest);

            return new PlantProjection
            {
                PlantId = spec.PlantId,
                Cloud2D = cloud2D,
                Cloud3D = cloud3D,
                AdoptedValidity = validity,
                LocalBuild = build
            };
        }

        private static CloudStageView ProjectCloudStage(
            ProviderTaskKind kind,
            List<ProviderTask> orderedTasks,
            string? currentInputDigest,
            AdoptedArtifact? adopted,
            Func<string, bool> stagingCandidateExists)
        {
            var stageTasks = orderedTasks.Where(t => t.Kind == kind).ToList();

            // 1. Unresolved attention blocks new submissions for THIS stage
            var attention = stageTasks.LastOrDefault(t => t.RequiresAttention);
            if (attention != null)
            {
                return new CloudStageView
                {
                    Kind = kind,
                    Status = CloudStageStatus.RequiresAttention,
                    ActiveOrCandidateJobId = attention.LocalJobId,
                    RemoteState = attention.RemoteState,
                    ArtifactState = attention.ArtifactState,
                    ErrorCode = attention.ApiErrorCode,
                    Message = attention.ErrorMessage ?? "Task requires reconciliation or user confirmation before resubmitting."
                };
            }

            // 2. Active in-flight job
            var inFlight = stageTasks.LastOrDefault(t => t.IsInFlight);
            if (inFlight != null)
            {
                return new CloudStageView
                {
                    Kind = kind,
                    Status = CloudStageStatus.InProgress,
                    ActiveOrCandidateJobId = inFlight.LocalJobId,
                    RemoteState = inFlight.RemoteState,
                    ArtifactState = inFlight.ArtifactState
                };
            }

            if (string.IsNullOrEmpty(currentInputDigest))
            {
                return new CloudStageView
                {
                    Kind = kind,
                    Status = CloudStageStatus.IdleNeedsGeneration,
                    Message = kind == ProviderTaskKind.Model3D ? "Adopt a 2D sheet first." : "Select a source photo."
                };
            }

            // 3. Matching succeeded un-dismissed candidate that differs from current adopted sha (supports Re-roll!)
            var matching = stageTasks.Where(t => t.InputDigest == currentInputDigest).ToList();
            var unreviewedCandidate = matching.LastOrDefault(t =>
                t.RemoteState == RemoteExecutionState.Succeeded &&
                t.ArtifactState == ArtifactAvailabilityState.StagedLocal &&
                !t.Dismissed &&
                !string.IsNullOrWhiteSpace(t.OutputArtifactSha256) &&
                stagingCandidateExists(t.OutputArtifactSha256!) &&
                !string.Equals(t.OutputArtifactSha256, adopted?.Sha256, StringComparison.Ordinal));

            if (unreviewedCandidate != null)
            {
                return new CloudStageView
                {
                    Kind = kind,
                    Status = CloudStageStatus.CandidateReadyForReview,
                    ActiveOrCandidateJobId = unreviewedCandidate.LocalJobId,
                    CandidateArtifactSha256 = unreviewedCandidate.OutputArtifactSha256,
                    RemoteState = unreviewedCandidate.RemoteState,
                    ArtifactState = unreviewedCandidate.ArtifactState
                };
            }

            // 4. Current adopted artifact already matches current input digest
            if (adopted != null && string.Equals(adopted.GenerationInputDigest, currentInputDigest, StringComparison.Ordinal))
            {
                return new CloudStageView
                {
                    Kind = kind,
                    Status = CloudStageStatus.UpToDateAdopted
                };
            }

            // 5. Latest matching task failed (only surface failure if no newer valid adopted/candidate exists)
            var lastMatching = matching.LastOrDefault();
            if (lastMatching != null && lastMatching.RemoteState == RemoteExecutionState.Failed)
            {
                return new CloudStageView
                {
                    Kind = kind,
                    Status = CloudStageStatus.Failed,
                    ActiveOrCandidateJobId = lastMatching.LocalJobId,
                    RemoteState = lastMatching.RemoteState,
                    ErrorCode = lastMatching.ApiErrorCode,
                    Message = lastMatching.ErrorMessage
                };
            }

            return new CloudStageView
            {
                Kind = kind,
                Status = CloudStageStatus.IdleNeedsGeneration
            };
        }

        private static AdoptedValidityView ProjectValidity(
            PlantSpec spec,
            string current2DInputDigest,
            string? current3DInputDigest,
            Func<string, string, bool> sourceAssetExists)
        {
            var img2D = spec.Adopted2D == null
                ? AdoptedFreshnessStatus.NotAdoptedYet
                : (string.Equals(spec.Adopted2D.GenerationInputDigest, current2DInputDigest, StringComparison.Ordinal)
                    ? AdoptedFreshnessStatus.Fresh
                    : AdoptedFreshnessStatus.OutdatedAgainstCurrentSpec);

            AdoptedFreshnessStatus model3D;
            if (!spec.Requires3D)
            {
                model3D = AdoptedFreshnessStatus.Fresh;
            }
            else
            {
                var adopted3D = spec.GetAdopted3D();
                if (adopted3D == null)
                    model3D = AdoptedFreshnessStatus.NotAdoptedYet;
                else if (current3DInputDigest != null && string.Equals(adopted3D.GenerationInputDigest, current3DInputDigest, StringComparison.Ordinal))
                    model3D = AdoptedFreshnessStatus.Fresh;
                else
                    model3D = AdoptedFreshnessStatus.OutdatedAgainstCurrentSpec;
            }

            bool hasAllSources = spec.Adopted2D != null &&
                                 (!spec.Requires3D || spec.GetAdopted3D() != null) &&
                                 spec.GetRequiredSourceAssets().All(req => sourceAssetExists(req.Sha256, req.Extension));

            return new AdoptedValidityView
            {
                Image2DFreshness = img2D,
                Model3DFreshness = model3D,
                CanEditLocalGeometryNow = hasAllSources
            };
        }

        private static LocalBuildView ProjectLocalBuild(
            PlantSpec spec,
            Func<string, string, bool> sourceAssetExists,
            Func<string, bool> generatedAssetExists,
            PackBuildManifest? packManifest,
            string currentSpecDigest,
            string currentAtlasDigest)
        {
            if (spec.Adopted2D == null || (spec.Requires3D && spec.GetAdopted3D() == null))
            {
                return new LocalBuildView { Status = LocalBuildStatus.WaitingForAdoptedSources };
            }

            var missing = new List<string>();
            foreach (var (sha, ext) in spec.GetRequiredSourceAssets())
            {
                if (!sourceAssetExists(sha, ext))
                    missing.Add($"{sha}{ext}");
            }

            if (missing.Count > 0)
            {
                return new LocalBuildView
                {
                    Status = LocalBuildStatus.MissingSourceAssets,
                    MissingSourceFiles = missing
                };
            }

            if (packManifest == null ||
                packManifest.CoreAlgoVersion != CoreConstants.CoreAlgoVersion ||
                !string.Equals(packManifest.AtlasInputDigest, currentAtlasDigest, StringComparison.Ordinal) ||
                !packManifest.Plants.TryGetValue(spec.PlantId, out var entry) ||
                !string.Equals(entry.SpecInputDigest, currentSpecDigest, StringComparison.Ordinal))
            {
                return new LocalBuildView { Status = LocalBuildStatus.NeedsLocalBuild };
            }

            // Also verify physical generated assets exist (never trust manifest blindly)
            foreach (var relPath in entry.ExpectedAssetGuids.Keys)
            {
                if (!generatedAssetExists(relPath))
                    return new LocalBuildView { Status = LocalBuildStatus.NeedsLocalBuild };
            }

            return new LocalBuildView
            {
                Status = LocalBuildStatus.ReadyInPalette,
                ActualLodTris = entry.ActualLodTris
            };
        }
    }
}
