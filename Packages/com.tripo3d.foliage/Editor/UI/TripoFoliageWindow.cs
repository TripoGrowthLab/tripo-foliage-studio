using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using TripoFoliage.Core.Api;
using TripoFoliage.Core.Domain;
using TripoFoliage.Core.Geometry;
using TripoFoliage.Core.IO;
using TripoFoliage.Editor.Brush;
using TripoFoliage.Editor.UnityAdapters;
using UnityEditor;
using UnityEngine;

namespace TripoFoliage.Editor.UI
{
    /// <summary>
    /// Thin Unity Editor UI surface over TripoFoliage.Core.
    /// Renders the 3-dimensional PlantProjection and dispatches commands; owns zero domain workflow state.
    /// </summary>
    public sealed class TripoFoliageWindow : EditorWindow
    {
        private string _packId = "default-meadow";
        private string _newPlantName = "Field Poppy";
        private PlantKind _newPlantKind = PlantKind.HybridFlower;
        private string _newPhotoPath = string.Empty;
        private string _balanceLabel = "Balance: (not checked)";
        private string _statusMessage = string.Empty;
        private Vector2 _scroll;

        private JsonTaskStore? _taskStore;
        private readonly PackBuildCoordinator _coordinator = new PackBuildCoordinator();
        private readonly UnityImageCodec _codec = new UnityImageCodec();
        private FoliageBrushPreset? _runtimeBrushPreset;
        private Texture2D? _previewTex;
        private string? _previewSha;

        [MenuItem("Tools/Tripo Foliage Studio")]
        public static void Open()
        {
            GetWindow<TripoFoliageWindow>("Tripo Foliage Studio");
        }

        private void OnEnable()
        {
            _taskStore = new JsonTaskStore(TripoAuthStore.GetPersistentLedgerDirectory());
            string? leaked = TripoAuthStore.ScanAssetsForLeakedKeyFile();
            if (leaked != null)
            {
                EditorUtility.DisplayDialog("Security Warning",
                    $"Potential API key or .env file detected inside Assets/: {leaked}\nRemove it immediately so it is not committed to Git.",
                    "OK");
            }
            _ = RunStartupRecoveryAsync();
        }

        private void OnDisable()
        {
            FoliageBrushTool.Disable();
            if (_previewTex != null) { DestroyImmediate(_previewTex); _previewTex = null; }
        }

        private void OnGUI()
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            DrawAuthHeader();
            EditorGUILayout.Space(6);
            DrawPackHeader();
            EditorGUILayout.Space(6);
            DrawNewPlantCreator();
            EditorGUILayout.Space(8);
            DrawPlantList();
            EditorGUILayout.Space(8);
            DrawBrushSection();

            if (!string.IsNullOrEmpty(_statusMessage))
            {
                EditorGUILayout.HelpBox(_statusMessage, MessageType.Info);
            }
            EditorGUILayout.EndScrollView();
        }

        private void DrawAuthHeader()
        {
            EditorGUILayout.LabelField("1. Tripo OpenAPI v3 Connection (Single Key)", EditorStyles.boldLabel);
            using (new EditorGUILayout.VerticalScope("box"))
            {
                var region = (TripoRegion)EditorGUILayout.EnumPopup("Region", TripoAuthStore.GetRegion());
                if (region != TripoAuthStore.GetRegion()) TripoAuthStore.SetRegion(region);

                if (TripoAuthStore.IsKeyFromEnvironment)
                {
                    EditorGUILayout.LabelField("TRIPO_API_KEY", "Loaded from environment variable");
                }
                else
                {
                    string cur = TripoAuthStore.GetApiKey();
                    string next = EditorGUILayout.PasswordField("TRIPO_API_KEY", cur);
                    if (next != cur) TripoAuthStore.SetApiKey(next);
                }

                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField(_balanceLabel);
                    if (GUILayout.Button("Test & Refresh Balance", GUILayout.Width(170)))
                        _ = RefreshBalanceAsync();
                }
            }
        }

        private void DrawPackHeader()
        {
            EditorGUILayout.LabelField("2. Active Foliage Pack (Shared Atlas)", EditorStyles.boldLabel);
            using (new EditorGUILayout.VerticalScope("box"))
            {
                var pack = PackBuildCoordinator.LoadOrCreatePack(_packId);
                _packId = EditorGUILayout.TextField("Pack ID", _packId);
                pack.AtlasResolution = EditorGUILayout.IntPopup("Atlas Resolution", pack.AtlasResolution, new[] { "1024", "2048", "4096" }, new[] { 1024, 2048, 4096 });
                pack.NormalMapStrength = EditorGUILayout.Slider("Auto Normal Strength ($0)", pack.NormalMapStrength, 0f, 3.0f);
                pack.Style.PromptPrefix = EditorGUILayout.TextField("Style Prompt Prefix", pack.Style.PromptPrefix);

                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Save Pack Spec"))
                    {
                        PackBuildCoordinator.SavePackSpec(pack);
                        _statusMessage = $"Saved pack.json for '{pack.PackId}'.";
                    }
                    if (GUILayout.Button("Rebuild Shared Atlas & Prefabs (0 Credits)"))
                    {
                        try
                        {
                            var res = _coordinator.RebuildPack(_packId);
                            _statusMessage = $"Rebuilt pack '{_packId}': {res.Plants.Count} plants, {res.Atlas.TileUvRects.Count} tiles packed into {res.Atlas.AtlasBaseMap.Width}x{res.Atlas.AtlasBaseMap.Height} Atlas.";
                        }
                        catch (Exception ex)
                        {
                            _statusMessage = $"Rebuild failed: {ex.Message}";
                        }
                    }
                }
            }
        }

        private void DrawNewPlantCreator()
        {
            EditorGUILayout.LabelField("3. Add Plant From Single Photo", EditorStyles.boldLabel);
            using (new EditorGUILayout.VerticalScope("box"))
            {
                _newPlantName = EditorGUILayout.TextField("Display Name", _newPlantName);
                _newPlantKind = (PlantKind)EditorGUILayout.EnumPopup("Morphology", _newPlantKind);
                string costHint = _newPlantKind switch
                {
                    PlantKind.Blade => "Est. cost: $0.10 (2D Sheet only · 0 cloud 3D calls)",
                    PlantKind.CardFlower => "Est. cost: $0.10 (Sculpted cupped 2D blossom + 3D stem · 0 cloud 3D calls)",
                    _ => "Est. cost: $0.50 (2D Sheet $0.10 + Tripo 3D flower head $0.40)"
                };
                EditorGUILayout.LabelField("Cost Tier", costHint, EditorStyles.miniLabel);
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.TextField("Source Photo", _newPhotoPath);
                    if (GUILayout.Button("Browse...", GUILayout.Width(80)))
                    {
                        string picked = EditorUtility.OpenFilePanel("Select Plant Photo (PNG/JPEG)", "", "png,jpg,jpeg");
                        if (!string.IsNullOrEmpty(picked)) _newPhotoPath = picked;
                    }
                }

                if (GUILayout.Button("Create Plant Recipe"))
                {
                    if (!File.Exists(_newPhotoPath))
                    {
                        _statusMessage = "Please select an existing PNG or JPEG plant photo first.";
                        return;
                    }
                    byte[] raw = File.ReadAllBytes(_newPhotoPath);
                    string sha = DigestUtility.Sha256Bytes(raw);
                    string photoCache = Path.Combine(TripoAuthStore.GetLibraryStagingDirectory(), "photos");
                    Directory.CreateDirectory(photoCache);
                    string ext = Path.GetExtension(_newPhotoPath).ToLowerInvariant();
                    File.WriteAllBytes(Path.Combine(photoCache, sha + ext), raw);

                    string id = _newPlantName.Trim().ToLowerInvariant().Replace(" ", "_");
                    var spec = new PlantSpec
                    {
                        PlantId = id,
                        DisplayName = _newPlantName.Trim(),
                        Kind = _newPlantKind,
                        SpeciesPromptHint = _newPlantName.Trim(),
                        OptionalSourcePhoto = new OptionalPhotoRef { Sha256 = sha, OriginalFileName = Path.GetFileName(_newPhotoPath) },
                        Payload = _newPlantKind switch
                        {
                            PlantKind.Blade => (PlantPayload)new BladePayload(),
                            PlantKind.CardFlower => new CardFlowerPayload(),
                            _ => new HybridFlowerPayload()
                        }
                    };
                    PackBuildCoordinator.SavePlantSpec(_packId, spec);
                    _statusMessage = $"Created PlantSpec '{id}'. Click 'Generate 2D Sheet ($0.10)' below.";
                }
            }
        }

        private void DrawPlantList()
        {
            EditorGUILayout.LabelField("4. Plants in Pack (3-Dimensional Projection)", EditorStyles.boldLabel);
            var pack = PackBuildCoordinator.LoadOrCreatePack(_packId);
            var plants = PackBuildCoordinator.LoadAllPlantsInPack(_packId);
            string sourcesDir = Path.Combine(PackBuildCoordinator.ToFullPath(PackBuildCoordinator.GetPackAssetRoot(_packId)), "Sources");
            string genDir = Path.Combine(PackBuildCoordinator.ToFullPath(PackBuildCoordinator.GetPackAssetRoot(_packId)), "Generated");
            string manifestPath = Path.Combine(genDir, ".build-manifest.json");
            PackBuildManifest? manifest = File.Exists(manifestPath)
                ? JsonConvert.DeserializeObject<PackBuildManifest>(File.ReadAllText(manifestPath))
                : null;

            string candDir = Path.Combine(TripoAuthStore.GetLibraryStagingDirectory(), "candidates");

            foreach (var spec in plants.Where(p => !p.Retired))
            {
                var tasks = _taskStore?.GetForPlant(spec.PlantId) ?? Array.Empty<ProviderTask>();
                string dig2D = spec.OptionalSourcePhoto != null
                    ? DigestUtility.Compute2DInputDigest(pack.Style, spec.Kind, spec.SpeciesPromptHint, spec.OptionalSourcePhoto.Sha256)
                    : string.Empty;
                string? dig3D = DigestUtility.Compute3DInputDigest(spec);
                string specDigest = DigestUtility.ComputeLocalBuildSpecDigest(spec);

                var proj = PlantStateProjector.Project(
                    spec,
                    tasks,
                    sourceAssetExists: (sha, ext) => File.Exists(Path.Combine(sourcesDir, sha + ext)),
                    stagingCandidateExists: sha => File.Exists(Path.Combine(candDir, sha + ".png")) || File.Exists(Path.Combine(candDir, sha + ".glb")),
                    generatedAssetExists: rel => File.Exists(Path.Combine(genDir, rel)),
                    packManifest: manifest,
                    current2DInputDigest: dig2D,
                    current3DInputDigest: dig3D,
                    currentSpecDigest: specDigest,
                    currentAtlasDigest: manifest?.AtlasInputDigest ?? string.Empty);

                using (new EditorGUILayout.VerticalScope("box"))
                {
                    EditorGUILayout.LabelField($"{spec.DisplayName} ({spec.PlantId}) [{spec.Kind}]", EditorStyles.boldLabel);
                    EditorGUILayout.LabelField($"2D: {proj.Cloud2D.Status} | 3D: {proj.Cloud3D?.Status.ToString() ?? "N/A"} | Build: {proj.LocalBuild.Status}");

                    if (proj.AdoptedValidity.Model3DFreshness == AdoptedFreshnessStatus.OutdatedAgainstCurrentSpec)
                        EditorGUILayout.HelpBox("Adopted 3D flower head is outdated against current 2D/crop/tier. Local geometry editing remains available.", MessageType.Warning);

                    if (proj.LocalBuild.Status == LocalBuildStatus.MissingSourceAssets)
                        EditorGUILayout.HelpBox($"Missing Sources/ files: {string.Join(", ", proj.LocalBuild.MissingSourceFiles)}", MessageType.Error);

                    using (new EditorGUILayout.HorizontalScope())
                    {
                        if (proj.Cloud2D.Status == CloudStageStatus.IdleNeedsGeneration || proj.Cloud2D.Status == CloudStageStatus.Failed || proj.Cloud2D.Status == CloudStageStatus.UpToDateAdopted)
                        {
                            if (GUILayout.Button("Generate 2D Sheet ($0.10)"))
                                _ = Submit2DAsync(pack, spec, dig2D);
                        }

                        if (proj.Cloud2D.Status == CloudStageStatus.CandidateReadyForReview && proj.Cloud2D.CandidateArtifactSha256 != null)
                        {
                            if (GUILayout.Button("Adopt 2D Candidate"))
                                Adopt2DCandidate(spec, proj.Cloud2D.CandidateArtifactSha256, dig2D);
                            if (GUILayout.Button("Dismiss 2D"))
                                _taskStore?.Mutate(proj.Cloud2D.ActiveOrCandidateJobId!, "dismiss-2d", t => t.Dismissed = true);
                        }

                        if (spec.Requires3D && spec.Adopted2D != null && dig3D != null &&
                            (proj.Cloud3D?.Status == CloudStageStatus.IdleNeedsGeneration || proj.Cloud3D?.Status == CloudStageStatus.Failed || proj.AdoptedValidity.Model3DFreshness == AdoptedFreshnessStatus.OutdatedAgainstCurrentSpec))
                        {
                            if (GUILayout.Button("Generate 3D Head ($0.40)"))
                                _ = Submit3DAsync(spec, dig3D);
                        }

                        if (proj.Cloud3D?.Status == CloudStageStatus.CandidateReadyForReview && proj.Cloud3D.CandidateArtifactSha256 != null && dig3D != null)
                        {
                            if (GUILayout.Button("Adopt 3D Candidate"))
                                Adopt3DCandidate(spec, proj.Cloud3D.CandidateArtifactSha256, dig3D);
                        }

                        if (spec.Kind == PlantKind.CardFlower && GUILayout.Button("Upgrade to 3D Head ($0.40)"))
                        {
                            SwitchFlowerMode(spec, toHybrid3D: true);
                        }
                        else if (spec.Kind == PlantKind.HybridFlower && GUILayout.Button("Switch to $0.10 CardFlower ($0)"))
                        {
                            SwitchFlowerMode(spec, toHybrid3D: false);
                        }
                    }

                    // Show 2D review preview thumbnail when awaiting review
                    if (proj.Cloud2D.Status == CloudStageStatus.CandidateReadyForReview && proj.Cloud2D.CandidateArtifactSha256 != null)
                    {
                        EnsurePreviewLoaded(Path.Combine(candDir, proj.Cloud2D.CandidateArtifactSha256 + ".png"), proj.Cloud2D.CandidateArtifactSha256);
                        if (_previewTex != null)
                        {
                            Rect r = GUILayoutUtility.GetRect(180, 180, GUILayout.ExpandWidth(false));
                            GUI.DrawTexture(r, _previewTex, ScaleMode.ScaleToFit);
                        }
                    }
                }
            }
        }

        private void DrawBrushSection()
        {
            EditorGUILayout.LabelField("5. SceneView Biome Brush", EditorStyles.boldLabel);
            using (new EditorGUILayout.VerticalScope("box"))
            {
                if (_runtimeBrushPreset == null)
                {
                    _runtimeBrushPreset = CreateInstance<FoliageBrushPreset>();
                    _runtimeBrushPreset.PackId = _packId;
                }

                _runtimeBrushPreset.BrushRadiusMeters = EditorGUILayout.Slider("Brush Radius (m)", _runtimeBrushPreset.BrushRadiusMeters, 0.5f, 20f);
                _runtimeBrushPreset.DensityPerSqMeter = EditorGUILayout.Slider("Density (/m²)", _runtimeBrushPreset.DensityPerSqMeter, 0.2f, 20f);
                _runtimeBrushPreset.MaxSlopeDeg = EditorGUILayout.Slider("Max Slope (deg)", _runtimeBrushPreset.MaxSlopeDeg, 0f, 90f);

                using (new EditorGUILayout.HorizontalScope())
                {
                    if (!FoliageBrushTool.IsActive)
                    {
                        if (GUILayout.Button("Activate SceneView Brush"))
                        {
                            var container = FoliageBrushTool.FindOrCreateContainerForPack(_packId);
                            _runtimeBrushPreset.Species.Clear();
                            foreach (var slot in container.Species)
                                _runtimeBrushPreset.Species.Add(new BrushSpeciesWeight { PlantId = slot.PlantId, Weight = 50f });
                            FoliageBrushTool.Enable(_runtimeBrushPreset, container);
                            _statusMessage = "Brush active in SceneView. Left-Click to paint, Shift+Left-Click to erase.";
                        }
                    }
                    else
                    {
                        if (GUILayout.Button("Stop Brush"))
                            FoliageBrushTool.Disable();
                    }
                }
            }
        }

        private TripoApiClient CreateClient()
        {
            return new TripoApiClient(new TripoApiClientOptions
            {
                Region = TripoAuthStore.GetRegion(),
                ApiKey = TripoAuthStore.GetApiKey()
            });
        }

        private async Task RefreshBalanceAsync()
        {
            try
            {
                using var api = CreateClient();
                var bal = await api.GetBalanceAsync(CancellationToken.None);
                _balanceLabel = $"Balance: {bal.Balance:F1} credits (${bal.BalanceAmountUsd:F2} {bal.Currency})";
            }
            catch (Exception ex)
            {
                _balanceLabel = $"Auth/Network error: {ex.Message}";
            }
            Repaint();
        }

        private async Task RunStartupRecoveryAsync()
        {
            if (_taskStore == null || string.IsNullOrWhiteSpace(TripoAuthStore.GetApiKey())) return;
            try
            {
                using var api = CreateClient();
                var svc = new TaskRecoveryService(_taskStore, api);
                var rep = await svc.RecoverOnStartupAsync(CancellationToken.None);
                if (rep.ReconciledFromHistoryJobIds.Count > 0 || rep.PendingAttentionJobIds.Count > 0)
                {
                    _statusMessage = $"Recovery: reconciled={rep.ReconciledFromHistoryJobIds.Count}, attention={rep.PendingAttentionJobIds.Count}.";
                    Repaint();
                }
            }
            catch
            {
                // Offline startup is non-fatal
            }
        }

        private async Task Submit2DAsync(FoliagePackSpec pack, PlantSpec spec, string dig2D)
        {
            if (_taskStore == null || spec.OptionalSourcePhoto == null) return;
            if (!EditorUtility.DisplayDialog("Confirm Tripo 2D Generation",
                $"Generate 2K transparent Botanical Sheet for '{spec.DisplayName}'?\nEstimated cost: 10.0 credits ($0.10).", "Generate", "Cancel"))
                return;

            string photoDir = Path.Combine(TripoAuthStore.GetLibraryStagingDirectory(), "photos");
            string? photoFile = Directory.GetFiles(photoDir, spec.OptionalSourcePhoto.Sha256 + ".*").FirstOrDefault();
            if (photoFile == null) { _statusMessage = "Source photo missing from local cache."; return; }

            var policy = new SpendingPolicy { ProjectCapCredits = TripoAuthStore.GetProjectSpendingCapCredits() };
            var job = _taskStore.CreatePreparedTask("default", TripoAuthStore.GetRegion(), ProviderTaskKind.Image2D,
                pack.Style.ImageModel, dig2D, spec.PlantId, 10m, policy, spec.DisplayName);

            try
            {
                using var api = CreateClient();
                byte[] photoBytes = File.ReadAllBytes(photoFile);
                string mime = photoFile.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
                string token = await api.UploadImageAsync(Path.GetFileName(photoFile), photoBytes, mime, CancellationToken.None);

                _taskStore.Mutate(job.LocalJobId, "mark-submitting", t => t.RemoteState = RemoteExecutionState.SubmitUnknown);
                string remoteId = await api.CreateImageToImageAsync(new ImageToImageRequest
                {
                    Model = pack.Style.ImageModel,
                    InputFileToken = token,
                    Prompt = BotanicalPromptBuilder.Build2DSheetPrompt(pack.Style, spec),
                    NegativePrompt = pack.Style.NegativePrompt,
                    Size = pack.Style.ImageSize,
                    Quality = pack.Style.ImageQuality,
                    ExternalTaskId = job.LocalJobId
                }, CancellationToken.None);

                _taskStore.Mutate(job.LocalJobId, "submitted", t =>
                {
                    t.RemoteTaskId = remoteId;
                    t.RemoteState = RemoteExecutionState.Polling;
                    t.BillingState = BillingState.Reserved;
                });

                await PollAndDownloadAsync(api, job.LocalJobId, remoteId, is3D: false);
            }
            catch (TripoApiException ex) when (ex.IsConfirmedNotSubmitted)
            {
                _taskStore.Mutate(job.LocalJobId, "rejected", t =>
                {
                    t.RemoteState = RemoteExecutionState.Failed;
                    t.BillingState = BillingState.Refunded;
                    t.ApiErrorCode = ex.ApiCode;
                    t.ErrorMessage = ex.Message;
                });
                _statusMessage = $"2D request rejected ({ex.Category}): {ex.Message}";
            }
            catch (Exception ex)
            {
                _statusMessage = $"2D request interrupted (kept in SubmitUnknown/attention): {ex.Message}";
            }
            Repaint();
        }

        private async Task Submit3DAsync(PlantSpec spec, string dig3D)
        {
            if (_taskStore == null || !(spec.Payload is HybridFlowerPayload hf) || spec.Adopted2D == null) return;
            if (!EditorUtility.DisplayDialog("Confirm Tripo 3D Generation",
                $"Generate 3D low-poly flower head for '{spec.DisplayName}' (v3.1 smart_low_poly, face_limit={hf.HeadFaceLimit})?\nEstimated cost: 40.0 credits ($0.40).", "Generate", "Cancel"))
                return;

            string srcPng = Path.Combine(PackBuildCoordinator.ToFullPath(PackBuildCoordinator.GetPackAssetRoot(_packId)), "Sources", spec.Adopted2D.Sha256 + ".png");
            var sheet = _codec.DecodeRgba(File.ReadAllBytes(srcPng));
            var headPart = spec.Parts.FirstOrDefault(p => p.Role == PlantPartRole.FlowerHead);
            var cropped = headPart != null ? sheet.CropNormalized(headPart.CropRectNorm) : sheet.Crop(0, 0, sheet.Width, sheet.Height / 2);
            byte[] cropPng = _codec.EncodePng(cropped);

            var policy = new SpendingPolicy { ProjectCapCredits = TripoAuthStore.GetProjectSpendingCapCredits() };
            var job = _taskStore.CreatePreparedTask("default", TripoAuthStore.GetRegion(), ProviderTaskKind.Model3D,
                hf.Model3DWireVersion, dig3D, spec.PlantId, 40m, policy, spec.DisplayName);

            try
            {
                using var api = CreateClient();
                string token = await api.UploadImageAsync($"{spec.PlantId}_head.png", cropPng, "image/png", CancellationToken.None);

                _taskStore.Mutate(job.LocalJobId, "mark-submitting-3d", t => t.RemoteState = RemoteExecutionState.SubmitUnknown);
                string remoteId = await api.CreateImageToModelAsync(new ImageToModelRequest
                {
                    Model = hf.Model3DWireVersion,
                    InputFileToken = token,
                    SmartLowPoly = true,
                    FaceLimit = hf.HeadFaceLimit,
                    Texture = true,
                    Pbr = false,
                    TextureVersion = hf.TextureVersion,
                    TextureQuality = hf.TextureQuality,
                    Delight = hf.Delight,
                    ExternalTaskId = job.LocalJobId
                }, CancellationToken.None);

                _taskStore.Mutate(job.LocalJobId, "submitted-3d", t =>
                {
                    t.RemoteTaskId = remoteId;
                    t.RemoteState = RemoteExecutionState.Polling;
                    t.BillingState = BillingState.Reserved;
                });

                await PollAndDownloadAsync(api, job.LocalJobId, remoteId, is3D: true);
            }
            catch (TripoApiException ex) when (ex.IsConfirmedNotSubmitted)
            {
                _taskStore.Mutate(job.LocalJobId, "rejected-3d", t =>
                {
                    t.RemoteState = RemoteExecutionState.Failed;
                    t.BillingState = BillingState.Refunded;
                    t.ApiErrorCode = ex.ApiCode;
                    t.ErrorMessage = ex.Message;
                });
                _statusMessage = $"3D request rejected ({ex.Category}): {ex.Message}";
            }
            catch (Exception ex)
            {
                _statusMessage = $"3D request interrupted (kept in SubmitUnknown/attention): {ex.Message}";
            }
            Repaint();
        }

        private async Task PollAndDownloadAsync(TripoApiClient api, string localJobId, string remoteId, bool is3D)
        {
            if (_taskStore == null) return;
            for (int i = 0; i < 180; i++)
            {
                var detail = await api.GetTaskAsync(remoteId, CancellationToken.None);
                if (detail.Status == "success")
                {
                    if (detail.FilesExpired)
                    {
                        _taskStore.Mutate(localJobId, "files-expired", t =>
                        {
                            t.RemoteState = RemoteExecutionState.Succeeded;
                            t.BillingState = BillingState.Charged;
                            t.ActualCreditsCharged = detail.CreditsConsumed;
                            t.ActualCostUsd = detail.CostAmountDecimal;
                            t.ArtifactState = ArtifactAvailabilityState.ExpiredUnrecoverable;
                        });
                        return;
                    }

                    string? url = is3D ? detail.Output?.ModelUrl : detail.Output?.GeneratedImageUrl;
                    if (string.IsNullOrEmpty(url)) throw new InvalidOperationException("Task succeeded without output download URL.");

                    byte[] bytes = await api.DownloadArtifactAsync(url!, CancellationToken.None);
                    string sha = DigestUtility.Sha256Bytes(bytes);
                    string candDir = Path.Combine(TripoAuthStore.GetLibraryStagingDirectory(), "candidates");
                    Directory.CreateDirectory(candDir);
                    string ext = is3D ? ".glb" : ".png";
                    string dst = Path.Combine(candDir, sha + ext);
                    string tmp = dst + ".tmp." + Guid.NewGuid().ToString("N");
                    File.WriteAllBytes(tmp, bytes);
                    if (File.Exists(dst)) File.Delete(dst);
                    File.Move(tmp, dst);

                    _taskStore.Mutate(localJobId, "staged-local", t =>
                    {
                        t.RemoteState = RemoteExecutionState.Succeeded;
                        t.BillingState = BillingState.Charged;
                        t.ActualCreditsCharged = detail.CreditsConsumed;
                        t.ActualCostUsd = detail.CostAmountDecimal;
                        t.FilesExpireAtUtc = detail.FilesExpireAtUtc;
                        t.OutputArtifactSha256 = sha;
                        t.ArtifactState = ArtifactAvailabilityState.StagedLocal;
                    });
                    _statusMessage = $"{(is3D ? "3D" : "2D")} ready for review ({detail.CreditsConsumed:F1} credits).";
                    return;
                }
                if (detail.Status == "failed" || detail.Status == "cancelled" || detail.Status == "banned")
                {
                    _taskStore.Mutate(localJobId, "remote-failed", t =>
                    {
                        t.RemoteState = RemoteExecutionState.Failed;
                        t.BillingState = BillingState.Refunded;
                        t.ErrorMessage = $"Remote task ended with status={detail.Status}.";
                    });
                    return;
                }
                await Task.Delay(3000);
            }
        }

        private void Adopt2DCandidate(PlantSpec spec, string sha256, string dig2D)
        {
            string src = Path.Combine(TripoAuthStore.GetLibraryStagingDirectory(), "candidates", sha256 + ".png");
            byte[] bytes = File.ReadAllBytes(src);
            PackBuildCoordinator.CommitAdoptedSourceFile(_packId, sha256, ".png", bytes);
            var img = _codec.DecodeRgba(bytes);

            spec.Adopted2D = new AdoptedArtifact { Sha256 = sha256, GenerationInputDigest = dig2D, AdoptedAtUtc = DateTimeOffset.UtcNow };
            spec.Parts = AlphaPartDetector.DetectCandidateParts(img, spec.Kind);
            spec.SpecVersion++;
            PackBuildCoordinator.SavePlantSpec(_packId, spec);
            _statusMessage = $"Adopted 2D sheet ({spec.Parts.Count} parts auto-detected) into Assets/.../Sources/.";
        }

        private void Adopt3DCandidate(PlantSpec spec, string sha256, string dig3D)
        {
            if (!(spec.Payload is HybridFlowerPayload hf)) return;
            string src = Path.Combine(TripoAuthStore.GetLibraryStagingDirectory(), "candidates", sha256 + ".glb");
            byte[] bytes = File.ReadAllBytes(src);
            PackBuildCoordinator.CommitAdoptedSourceFile(_packId, sha256, ".glb", bytes);

            hf.Adopted3D = new AdoptedArtifact { Sha256 = sha256, GenerationInputDigest = dig3D, AdoptedAtUtc = DateTimeOffset.UtcNow };
            spec.SpecVersion++;
            PackBuildCoordinator.SavePlantSpec(_packId, spec);
            _statusMessage = "Adopted 3D flower head GLB into Assets/.../Sources/. Click Rebuild Shared Atlas to paint!";
        }

        private void SwitchFlowerMode(PlantSpec spec, bool toHybrid3D)
        {
            if (toHybrid3D && spec.Payload is CardFlowerPayload cf)
            {
                spec.Kind = PlantKind.HybridFlower;
                spec.Payload = new HybridFlowerPayload
                {
                    LeafConfig = cf.LeafConfig,
                    StemSides = cf.StemSides,
                    StemHeightRatio = cf.StemHeightRatio,
                    StemBaseRadiusMeters = cf.StemBaseRadiusMeters,
                    StemTipRadiusMeters = cf.StemTipRadiusMeters,
                    StemCurveMeters = cf.StemCurveMeters,
                    HeadScale = cf.HeadScale
                };
            }
            else if (!toHybrid3D && spec.Payload is HybridFlowerPayload hf)
            {
                spec.Kind = PlantKind.CardFlower;
                spec.Payload = new CardFlowerPayload
                {
                    LeafConfig = hf.LeafConfig,
                    StemSides = hf.StemSides,
                    StemHeightRatio = hf.StemHeightRatio,
                    StemBaseRadiusMeters = hf.StemBaseRadiusMeters,
                    StemTipRadiusMeters = hf.StemTipRadiusMeters,
                    StemCurveMeters = hf.StemCurveMeters,
                    HeadScale = hf.HeadScale
                };
            }
            spec.SpecVersion++;
            PackBuildCoordinator.SavePlantSpec(_packId, spec);
            _statusMessage = $"Switched '{spec.DisplayName}' to {spec.Kind}. Click Rebuild Shared Atlas ($0) to apply.";
        }

        private void EnsurePreviewLoaded(string pngPath, string sha)
        {
            if (_previewSha == sha && _previewTex != null) return;
            if (!File.Exists(pngPath)) return;
            if (_previewTex != null) DestroyImmediate(_previewTex);
            _previewTex = new Texture2D(2, 2);
            _previewTex.LoadImage(File.ReadAllBytes(pngPath));
            _previewSha = sha;
        }
    }
}
