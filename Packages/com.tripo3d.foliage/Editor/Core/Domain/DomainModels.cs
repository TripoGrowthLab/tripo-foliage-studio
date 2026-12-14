using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace TripoFoliage.Core.Domain
{
    public static class CoreConstants
    {
        public const int CurrentSchemaVersion = 1;
        public const string CoreAlgoVersion = "0.5.0";
    }

    public enum TripoRegion
    {
        Global,
        China
    }

    public enum ProviderTaskKind
    {
        Image2D,
        Model3D
    }

    // --- 4 Orthogonal Fact Dimensions of ProviderTask (No single-enum deadlock) ---

    public enum RemoteExecutionState
    {
        NotSubmitted,
        SubmitUnknown,
        Polling,
        Succeeded,
        Failed,
        Cancelled
    }

    public enum BillingState
    {
        Unknown,
        Reserved,
        Charged,
        Refunded
    }

    public enum ArtifactAvailabilityState
    {
        None,
        Downloadable,
        StagedLocal,
        ExpiredUnrecoverable
    }

    public enum ManualResolutionState
    {
        Open,
        LinkedRemote,
        AbandonedByUser
    }

    public sealed class ProviderTask
    {
        public string LocalJobId { get; set; } = Guid.NewGuid().ToString("D");
        public string AccountScope { get; set; } = "default";
        [JsonConverter(typeof(StringEnumConverter))]
        public TripoRegion Region { get; set; } = TripoRegion.Global;
        [JsonConverter(typeof(StringEnumConverter))]
        public ProviderTaskKind Kind { get; set; }
        public string WireModel { get; set; } = string.Empty;
        public string InputDigest { get; set; } = string.Empty;
        public string CorrelatedPlantId { get; set; } = string.Empty;
        public string? RemoteTaskId { get; set; }

        [JsonConverter(typeof(StringEnumConverter))]
        public RemoteExecutionState RemoteState { get; set; } = RemoteExecutionState.NotSubmitted;
        [JsonConverter(typeof(StringEnumConverter))]
        public BillingState BillingState { get; set; } = BillingState.Unknown;
        [JsonConverter(typeof(StringEnumConverter))]
        public ArtifactAvailabilityState ArtifactState { get; set; } = ArtifactAvailabilityState.None;
        [JsonConverter(typeof(StringEnumConverter))]
        public ManualResolutionState Resolution { get; set; } = ManualResolutionState.Open;

        public decimal EstimatedCredits { get; set; }
        public decimal? ActualCreditsCharged { get; set; }
        public decimal? ActualCostUsd { get; set; }

        public string? OutputArtifactSha256 { get; set; }
        public DateTimeOffset? FilesExpireAtUtc { get; set; }
        public bool Dismissed { get; set; }

        public int? ApiErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public string? RequestSummary { get; set; }

        public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? TerminalAtUtc { get; set; }

        [JsonIgnore]
        public bool IsInFlight =>
            Resolution == ManualResolutionState.Open &&
            (RemoteState == RemoteExecutionState.NotSubmitted ||
             RemoteState == RemoteExecutionState.Polling ||
             (RemoteState == RemoteExecutionState.Succeeded && ArtifactState == ArtifactAvailabilityState.Downloadable));

        [JsonIgnore]
        public bool RequiresAttention =>
            Resolution == ManualResolutionState.Open &&
            (RemoteState == RemoteExecutionState.SubmitUnknown ||
             (RemoteState == RemoteExecutionState.Succeeded && ArtifactState == ArtifactAvailabilityState.ExpiredUnrecoverable));

        [JsonIgnore]
        public bool BlocksConcurrentSubmission => IsInFlight || RequiresAttention;
    }

    // --- Pack & Style Spec (Git Source of Truth) ---

    public sealed class StyleSpec
    {
        public string StyleName { get; set; } = "Stylized Hand-Painted";
        public string PromptPrefix { get; set; } =
            "Stylized hand-painted game foliage botanical specimen sheet, clean flat front view on pure transparent background, zero cast shadows, evenly lit delight albedo.";
        public string NegativePrompt { get; set; } = "ground, soil, pot, cast shadow, overlapping leaves, background scenery, text, watermark";
        public string ImageModel { get; set; } = "chat_image_2.5_flare";
        public string ImageSize { get; set; } = "2048x2048";
        public string ImageQuality { get; set; } = "medium";
    }

    public sealed class FoliagePackSpec
    {
        public int SchemaVersion { get; set; } = CoreConstants.CurrentSchemaVersion;
        public string PackId { get; set; } = "default-meadow";
        public string DisplayName { get; set; } = "Default Meadow Pack";
        public StyleSpec Style { get; set; } = new StyleSpec();
        public int AtlasResolution { get; set; } = 2048;
        public int TargetTexelDensityPxPerMeter { get; set; } = 1024;
        public int AtlasPaddingPx { get; set; } = 8; // 4px dilation + 4px gutter
        /// <summary>Zero-cost ($0) local tangent-space normal map strength synthesized from leaf/petal tiles.</summary>
        public float NormalMapStrength { get; set; } = 1.6f;

        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(PackId))
                throw new InvalidOperationException("PackId is required.");
            if (AtlasResolution != 1024 && AtlasResolution != 2048 && AtlasResolution != 4096)
                throw new InvalidOperationException("AtlasResolution must be 1024, 2048, or 4096.");
            if (TargetTexelDensityPxPerMeter < 64 || TargetTexelDensityPxPerMeter > 2048)
                throw new InvalidOperationException("TargetTexelDensityPxPerMeter out of range [64, 2048].");
            if (AtlasPaddingPx < 4 || AtlasPaddingPx > 32)
                throw new InvalidOperationException("AtlasPaddingPx out of range [4, 32].");
            if (NormalMapStrength < 0f || NormalMapStrength > 4.0f)
                throw new InvalidOperationException("NormalMapStrength out of range [0, 4].");
        }
    }

    // --- PlantSpec with Explicit Discriminated Union (kind + payload) ---

    public enum PlantKind
    {
        Blade,
        HybridFlower,
        /// <summary>
        /// Economy ($0.10) flower mode with 0 cloud 3D calls:
        /// 2D rosette leaves + procedural 3D stem + sculpted multi-layer cupped 2D botanical blossom.
        /// </summary>
        CardFlower
    }

    public enum BladeGeometryMode
    {
        CurvedStrip,
        TightCutout
    }

    public enum PlantPartRole
    {
        Leaf,
        FlowerHead,
        Stem,
        Excluded
    }

    public sealed class NormalizedRect
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Width { get; set; }
        public float Height { get; set; }

        public NormalizedRect() { }
        public NormalizedRect(float x, float y, float width, float height)
        {
            X = x; Y = y; Width = width; Height = height;
        }

        public bool IsValid => Width > 0f && Height > 0f && X >= 0f && Y >= 0f && X + Width <= 1.001f && Y + Height <= 1.001f;
    }

    public sealed class NormalizedPoint
    {
        public float X { get; set; }
        public float Y { get; set; }

        public NormalizedPoint() { }
        public NormalizedPoint(float x, float y) { X = x; Y = y; }
    }

    public sealed class PlantPartAnnotation
    {
        public string PartId { get; set; } = string.Empty;
        [JsonConverter(typeof(StringEnumConverter))]
        public PlantPartRole Role { get; set; } = PlantPartRole.Leaf;
        public NormalizedRect CropRectNorm { get; set; } = new NormalizedRect(0, 0, 1, 1);
        public NormalizedPoint BaseAnchorNorm { get; set; } = new NormalizedPoint(0.5f, 1.0f);
        public NormalizedPoint TipAnchorNorm { get; set; } = new NormalizedPoint(0.5f, 0.0f);
    }

    public sealed class AdoptedArtifact
    {
        public string Sha256 { get; set; } = string.Empty;
        public string GenerationInputDigest { get; set; } = string.Empty;
        public DateTimeOffset AdoptedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    }

    public sealed class OptionalPhotoRef
    {
        public string Sha256 { get; set; } = string.Empty;
        public string OriginalFileName { get; set; } = string.Empty;
    }

    public sealed class PolyBudget
    {
        public int Lod0Tris { get; set; } = 360;
        public int Lod1Tris { get; set; } = 180;
        public int Lod2Tris { get; set; } = 72;
        public float RealHeightMeters { get; set; } = 0.45f;

        public void Validate()
        {
            if (Lod2Tris < 8 || Lod1Tris < Lod2Tris || Lod0Tris < Lod1Tris)
                throw new InvalidOperationException("PolyBudget must satisfy lod0 >= lod1 >= lod2 >= 8.");
            if (RealHeightMeters <= 0.02f || RealHeightMeters > 10f)
                throw new InvalidOperationException("RealHeightMeters must be in (0.02, 10].");
        }
    }

    public sealed class WindPreset
    {
        public float BendStiffness { get; set; } = 0.65f;
        public float FlutterIntensity { get; set; } = 0.35f;
        public float RootAnchorRatio { get; set; } = 0.08f;
        public float MaxWindDisplacementMeters { get; set; } = 0.25f;
    }

    public abstract class PlantPayload
    {
        [JsonIgnore]
        public abstract PlantKind Kind { get; }
    }

    public sealed class BladePayload : PlantPayload
    {
        public override PlantKind Kind => PlantKind.Blade;
        [JsonConverter(typeof(StringEnumConverter))]
        public BladeGeometryMode BladeMode { get; set; } = BladeGeometryMode.CurvedStrip;
        public int ClusterBladeCount { get; set; } = 12;
        public int SegmentsPerBlade { get; set; } = 5;
        public float BendAngleDeg { get; set; } = 42f;
        public float OutwardTiltMinDeg { get; set; } = 8f;
        public float OutwardTiltMaxDeg { get; set; } = 38f;
        public float CupCurvature { get; set; } = 0.22f;
        public float TwistDeg { get; set; } = 15f;
        public float ClusterRadiusMeters { get; set; } = 0.045f;
        public float FluffyNormalBlend { get; set; } = 0.55f;
    }

    public sealed class HybridFlowerPayload : PlantPayload
    {
        public override PlantKind Kind => PlantKind.HybridFlower;
        public BladePayload LeafConfig { get; set; } = new BladePayload
        {
            BladeMode = BladeGeometryMode.TightCutout,
            ClusterBladeCount = 6,
            SegmentsPerBlade = 4,
            BendAngleDeg = 46f,
            OutwardTiltMinDeg = 22f,
            OutwardTiltMaxDeg = 54f,
            ClusterRadiusMeters = 0.025f,
            FluffyNormalBlend = 0.50f
        };
        public string Model3DWireVersion { get; set; } = "v3.1-20260211";
        public string TextureVersion { get; set; } = "v3.5-20260815";
        public string TextureQuality { get; set; } = "standard";
        public int HeadFaceLimit { get; set; } = 850;
        public bool Delight { get; set; } = true;
        public AdoptedArtifact? Adopted3D { get; set; }

        public int StemSides { get; set; } = 4;
        public float StemHeightRatio { get; set; } = 0.72f;
        public float StemBaseRadiusMeters { get; set; } = 0.008f;
        public float StemTipRadiusMeters { get; set; } = 0.004f;
        public float StemCurveMeters { get; set; } = 0.03f;

        public float HeadScale { get; set; } = 1.0f;
        public float[] HeadAttachOffset { get; set; } = new[] { 0f, -0.003f, 0f }; // 3mm calyx overlap
        public float[] HeadAttachEulerDeg { get; set; } = new[] { 0f, 0f, 0f };
    }

    public sealed class CardFlowerPayload : PlantPayload
    {
        public override PlantKind Kind => PlantKind.CardFlower;
        public BladePayload LeafConfig { get; set; } = new BladePayload
        {
            BladeMode = BladeGeometryMode.TightCutout,
            ClusterBladeCount = 6,
            SegmentsPerBlade = 4,
            BendAngleDeg = 46f,
            OutwardTiltMinDeg = 22f,
            OutwardTiltMaxDeg = 54f,
            ClusterRadiusMeters = 0.025f,
            FluffyNormalBlend = 0.50f
        };

        public int StemSides { get; set; } = 4;
        public float StemHeightRatio { get; set; } = 0.72f;
        public float StemBaseRadiusMeters { get; set; } = 0.008f;
        public float StemTipRadiusMeters { get; set; } = 0.004f;
        public float StemCurveMeters { get; set; } = 0.03f;

        /// <summary>Scale multiplier for the sculpted 2D blossom disc.</summary>
        public float HeadScale { get; set; } = 1.05f;
        /// <summary>Parabolic corolla cup depth (positive = edges curve upward like a poppy/daisy bowl).</summary>
        public float CupDepth { get; set; } = 0.26f;
        /// <summary>Natural pitch tilt in degrees so the blossom faces both sky and low camera angles.</summary>
        public float NaturalTiltDeg { get; set; } = 20f;
        /// <summary>Adds a rotated inner corolla petal layer at LOD0/LOD1 for volumetric side silhouette.</summary>
        public bool LayeredCorolla { get; set; } = true;
        /// <summary>Subdivision grid per axis at LOD0 (e.g. 4 => 4x4 quads = 32 tris per layer).</summary>
        public int GridResolutionLod0 { get; set; } = 4;
    }

    [JsonConverter(typeof(PlantSpecJsonConverter))]
    public sealed class PlantSpec
    {
        public int SchemaVersion { get; set; } = CoreConstants.CurrentSchemaVersion;
        public string PlantId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public int SpecVersion { get; set; } = 1;
        public bool Retired { get; set; }
        public string SpeciesPromptHint { get; set; } = string.Empty;
        public OptionalPhotoRef? OptionalSourcePhoto { get; set; }
        public AdoptedArtifact? Adopted2D { get; set; }
        public List<PlantPartAnnotation> Parts { get; set; } = new List<PlantPartAnnotation>();
        public PlantKind Kind { get; set; } = PlantKind.Blade;
        public PlantPayload Payload { get; set; } = new BladePayload();
        public PolyBudget Budget { get; set; } = new PolyBudget();
        public WindPreset WindPreset { get; set; } = new WindPreset();

        [JsonIgnore]
        public bool Requires3D => Kind == PlantKind.HybridFlower;

        public AdoptedArtifact? GetAdopted3D()
        {
            return Payload is HybridFlowerPayload hf ? hf.Adopted3D : null;
        }

        public IReadOnlyList<(string Sha256, string Extension)> GetRequiredSourceAssets()
        {
            var list = new List<(string, string)>();
            if (Adopted2D != null && !string.IsNullOrWhiteSpace(Adopted2D.Sha256))
                list.Add((Adopted2D.Sha256, ".png"));
            if (Payload is HybridFlowerPayload hf && hf.Adopted3D != null && !string.IsNullOrWhiteSpace(hf.Adopted3D.Sha256))
                list.Add((hf.Adopted3D.Sha256, ".glb"));
            return list;
        }

        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(PlantId))
                throw new InvalidOperationException("PlantId is required.");
            if (Payload == null || Payload.Kind != Kind)
                throw new InvalidOperationException($"PlantSpec payload kind mismatch: expected {Kind}.");
            Budget.Validate();
            if (Payload is HybridFlowerPayload hf)
            {
                if (hf.HeadFaceLimit < 500 || hf.HeadFaceLimit > 20000)
                    throw new InvalidOperationException("HybridFlower HeadFaceLimit must be in [500, 20000] for v3.1 smart_low_poly.");
                if (hf.StemSides < 3 || hf.StemSides > 8)
                    throw new InvalidOperationException("StemSides must be in [3, 8].");
            }
            else if (Payload is CardFlowerPayload cf)
            {
                if (cf.StemSides < 3 || cf.StemSides > 8)
                    throw new InvalidOperationException("CardFlower StemSides must be in [3, 8].");
                if (cf.GridResolutionLod0 < 2 || cf.GridResolutionLod0 > 8)
                    throw new InvalidOperationException("CardFlower GridResolutionLod0 must be in [2, 8].");
                if (cf.CupDepth < -0.6f || cf.CupDepth > 0.8f)
                    throw new InvalidOperationException("CardFlower CupDepth must be in [-0.6, 0.8].");
            }
        }
    }

    public sealed class PlantSpecJsonConverter : JsonConverter<PlantSpec>
    {
        public override void WriteJson(JsonWriter writer, PlantSpec? value, JsonSerializer serializer)
        {
            if (value == null) { writer.WriteNull(); return; }
            value.Validate();
            var obj = new JObject
            {
                ["schemaVersion"] = value.SchemaVersion,
                ["plantId"] = value.PlantId,
                ["displayName"] = value.DisplayName,
                ["specVersion"] = value.SpecVersion,
                ["retired"] = value.Retired,
                ["speciesPromptHint"] = value.SpeciesPromptHint,
                ["optionalSourcePhoto"] = value.OptionalSourcePhoto != null ? JToken.FromObject(value.OptionalSourcePhoto, serializer) : JValue.CreateNull(),
                ["adopted2D"] = value.Adopted2D != null ? JToken.FromObject(value.Adopted2D, serializer) : JValue.CreateNull(),
                ["parts"] = JToken.FromObject(value.Parts, serializer),
                ["kind"] = value.Kind.ToString(),
                ["payload"] = JToken.FromObject(value.Payload, serializer),
                ["budget"] = JToken.FromObject(value.Budget, serializer),
                ["windPreset"] = JToken.FromObject(value.WindPreset, serializer)
            };
            obj.WriteTo(writer);
        }

        public override PlantSpec ReadJson(JsonReader reader, Type objectType, PlantSpec? existingValue, bool hasExistingValue, JsonSerializer serializer)
        {
            var obj = JObject.Load(reader);
            var kindStr = obj["kind"]?.Value<string>() ?? throw new JsonSerializationException("PlantSpec missing required 'kind' discriminator.");
            if (!Enum.TryParse<PlantKind>(kindStr, ignoreCase: true, out var kind))
                throw new JsonSerializationException($"Unknown PlantSpec kind: '{kindStr}'.");

            var payloadTok = obj["payload"] ?? throw new JsonSerializationException("PlantSpec missing required 'payload'.");
            PlantPayload payload = kind switch
            {
                PlantKind.Blade => payloadTok.ToObject<BladePayload>(serializer) ?? throw new JsonSerializationException("Invalid Blade payload."),
                PlantKind.HybridFlower => payloadTok.ToObject<HybridFlowerPayload>(serializer) ?? throw new JsonSerializationException("Invalid HybridFlower payload."),
                PlantKind.CardFlower => payloadTok.ToObject<CardFlowerPayload>(serializer) ?? throw new JsonSerializationException("Invalid CardFlower payload."),
                _ => throw new JsonSerializationException($"Unsupported PlantKind: {kind}")
            };

            var spec = new PlantSpec
            {
                SchemaVersion = obj["schemaVersion"]?.Value<int>() ?? CoreConstants.CurrentSchemaVersion,
                PlantId = obj["plantId"]?.Value<string>() ?? string.Empty,
                DisplayName = obj["displayName"]?.Value<string>() ?? string.Empty,
                SpecVersion = obj["specVersion"]?.Value<int>() ?? 1,
                Retired = obj["retired"]?.Value<bool>() ?? false,
                SpeciesPromptHint = obj["speciesPromptHint"]?.Value<string>() ?? string.Empty,
                OptionalSourcePhoto = obj["optionalSourcePhoto"]?.Type == JTokenType.Object ? obj["optionalSourcePhoto"]!.ToObject<OptionalPhotoRef>(serializer) : null,
                Adopted2D = obj["adopted2D"]?.Type == JTokenType.Object ? obj["adopted2D"]!.ToObject<AdoptedArtifact>(serializer) : null,
                Parts = obj["parts"]?.ToObject<List<PlantPartAnnotation>>(serializer) ?? new List<PlantPartAnnotation>(),
                Kind = kind,
                Payload = payload,
                Budget = obj["budget"]?.ToObject<PolyBudget>(serializer) ?? new PolyBudget(),
                WindPreset = obj["windPreset"]?.ToObject<WindPreset>(serializer) ?? new WindPreset()
            };
            spec.Validate();
            return spec;
        }
    }

    // --- Derived Build Manifest (Generated/.build-manifest.json) ---

    public sealed class PlantBuildManifestEntry
    {
        public string SpecInputDigest { get; set; } = string.Empty;
        public int[] ActualLodTris { get; set; } = Array.Empty<int>();
        public Dictionary<string, NormalizedRect> TileUvRects { get; set; } = new Dictionary<string, NormalizedRect>();
        public Dictionary<string, string> ExpectedAssetGuids { get; set; } = new Dictionary<string, string>();
    }

    public sealed class PackBuildManifest
    {
        public string CoreAlgoVersion { get; set; } = CoreConstants.CoreAlgoVersion;
        public string AtlasInputDigest { get; set; } = string.Empty;
        public DateTimeOffset BuiltAtUtc { get; set; } = DateTimeOffset.UtcNow;
        public Dictionary<string, PlantBuildManifestEntry> Plants { get; set; } = new Dictionary<string, PlantBuildManifestEntry>();
    }

    // --- Deterministic SHA-256 Digest Helpers ---

    public static class DigestUtility
    {
        public static readonly JsonSerializerSettings CanonicalJsonSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.None,
            NullValueHandling = NullValueHandling.Include,
            Culture = CultureInfo.InvariantCulture
        };

        public static string Sha256Bytes(byte[] data)
        {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(data);
            var sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++)
                sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        public static string Sha256String(string text)
        {
            return Sha256Bytes(Encoding.UTF8.GetBytes(text));
        }

        public static string Compute2DInputDigest(StyleSpec style, PlantKind kind, string speciesHint, string photoSha256)
        {
            var canonical = string.Join("|",
                "v1",
                "i2i",
                style.ImageModel,
                style.ImageSize,
                style.ImageQuality,
                style.PromptPrefix,
                style.NegativePrompt,
                kind.ToString(),
                speciesHint ?? string.Empty,
                photoSha256 ?? string.Empty);
            return Sha256String(canonical);
        }

        public static string? Compute3DInputDigest(PlantSpec spec)
        {
            if (!(spec.Payload is HybridFlowerPayload hf)) return null;
            if (spec.Adopted2D == null) return null;

            var headPart = spec.Parts.FirstOrDefault(p => p.Role == PlantPartRole.FlowerHead);
            var rectStr = headPart != null
                ? string.Format(CultureInfo.InvariantCulture, "{0:F4},{1:F4},{2:F4},{3:F4}",
                    headPart.CropRectNorm.X, headPart.CropRectNorm.Y, headPart.CropRectNorm.Width, headPart.CropRectNorm.Height)
                : "auto-top-center";

            var canonical = string.Join("|",
                "v1",
                "i2m",
                hf.Model3DWireVersion,
                hf.TextureVersion,
                hf.TextureQuality,
                hf.HeadFaceLimit.ToString(CultureInfo.InvariantCulture),
                hf.Delight ? "delight" : "raw",
                spec.Adopted2D.Sha256,
                rectStr);
            return Sha256String(canonical);
        }

        public static string ComputeLocalBuildSpecDigest(PlantSpec spec)
        {
            // Excludes optional local photo ref and specVersion counter so pure metadata bumps don't trigger unnecessary rebuilds
            var snapshot = new
            {
                algo = CoreConstants.CoreAlgoVersion,
                spec.PlantId,
                spec.Kind,
                adopted2D = spec.Adopted2D?.Sha256,
                parts = spec.Parts,
                payload = spec.Payload,
                budget = spec.Budget,
                wind = spec.WindPreset
            };
            return Sha256String(JsonConvert.SerializeObject(snapshot, CanonicalJsonSettings));
        }

        public static string DeterministicGuidHex(string packId, string relativePath)
        {
            // 32-hex-char Unity GUID derived deterministically from packId + relativePath
            string hash = Sha256String($"com.tripo3d.foliage:{packId}:{relativePath.Replace('\\', '/')}");
            return hash.Substring(0, 32);
        }
    }
}
