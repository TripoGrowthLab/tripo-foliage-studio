using System;
using System.Collections.Generic;
using System.Linq;
using TripoFoliage.Core.Domain;
using TripoFoliage.Core.IO;
using TripoFoliage.Core.Textures;

namespace TripoFoliage.Core.Geometry
{
    public sealed class PlantSourceBundle
    {
        public PlantSpec Spec { get; set; } = null!;
        public RgbaImage Sheet2D { get; set; } = null!;
        public GlbReadResult? FlowerHead3D { get; set; }
    }

    public sealed class BuiltPlantResult
    {
        public string PlantId { get; set; } = string.Empty;
        public string SpecInputDigest { get; set; } = string.Empty;
        public RawMesh[] Lods { get; set; } = new RawMesh[3];
        public Dictionary<string, NormalizedRect> TileUvRects { get; set; } = new Dictionary<string, NormalizedRect>();
    }

    public sealed class PackBuildResult
    {
        public AtlasPackResult Atlas { get; set; } = null!;
        public List<BuiltPlantResult> Plants { get; set; } = new List<BuiltPlantResult>();
        public PackBuildManifest Manifest { get; set; } = new PackBuildManifest();
    }

    /// <summary>
    /// Single deterministic pure build entrypoint shared by Unity PackBuildCoordinator, CLI, and xUnit tests.
    /// </summary>
    public static class PackBuilder
    {
        public static PackBuildResult BuildPack(FoliagePackSpec packSpec, IReadOnlyList<PlantSourceBundle> bundles)
        {
            packSpec.Validate();
            if (bundles == null || bundles.Count == 0)
                throw new InvalidOperationException("Pack has no plants to build.");

            // Deterministic ordering by PlantId (matches directory ownership contract)
            var ordered = bundles
                .Where(b => !b.Spec.Retired)
                .OrderBy(b => b.Spec.PlantId, StringComparer.Ordinal)
                .ToList();

            var allTiles = new List<AtlasTileInput>();
            var rawOutputs = new List<(PlantSpec Spec, PlantLodBuildOutput Output)>();

            foreach (var b in ordered)
            {
                b.Spec.Validate();
                if (b.Spec.Adopted2D == null)
                    throw new InvalidOperationException($"Plant '{b.Spec.PlantId}' has no Adopted2D artifact.");

                PlantLodBuildOutput lodOut;
                if (b.Spec.Kind == PlantKind.Blade)
                {
                    lodOut = BladeMeshBuilder.BuildBladePlant(b.Spec, b.Sheet2D, b.Spec.Adopted2D.Sha256);
                }
                else if (b.Spec.Kind == PlantKind.CardFlower)
                {
                    lodOut = CardFlowerAssembler.AssembleCardFlower(b.Spec, b.Sheet2D, b.Spec.Adopted2D.Sha256);
                }
                else
                {
                    var adopted3D = b.Spec.GetAdopted3D()
                        ?? throw new InvalidOperationException($"HybridFlower '{b.Spec.PlantId}' has no Adopted3D artifact.");
                    if (b.FlowerHead3D == null)
                        throw new InvalidOperationException($"HybridFlower '{b.Spec.PlantId}' missing loaded FlowerHead3D GLB.");

                    lodOut = HybridFlowerAssembler.AssembleHybridFlower(
                        b.Spec, b.Sheet2D, b.Spec.Adopted2D.Sha256, b.FlowerHead3D, adopted3D.Sha256);
                }

                allTiles.AddRange(lodOut.TileInputs);
                rawOutputs.Add((b.Spec, lodOut));
            }

            // Pack all 2D & 3D tiles into one shared atlas
            var atlas = MaxRectsAtlasPacker.Pack(packSpec, allTiles);

            var builtPlants = new List<BuiltPlantResult>(rawOutputs.Count);
            var manifest = new PackBuildManifest
            {
                CoreAlgoVersion = CoreConstants.CoreAlgoVersion,
                AtlasInputDigest = atlas.AtlasInputDigest,
                BuiltAtUtc = DateTimeOffset.UtcNow
            };

            foreach (var (spec, lodOut) in rawOutputs)
            {
                for (int i = 0; i < lodOut.Lods.Length; i++)
                {
                    MaxRectsAtlasPacker.RemapMeshUv0(lodOut.Lods[i], atlas.TileUvRects);
                    lodOut.Lods[i].RecalculateTangents();
                }

                var plantTileRects = lodOut.TileInputs.ToDictionary(
                    t => t.TileId,
                    t => atlas.TileUvRects[t.TileId],
                    StringComparer.Ordinal);

                var specDigest = DigestUtility.ComputeLocalBuildSpecDigest(spec);
                var built = new BuiltPlantResult
                {
                    PlantId = spec.PlantId,
                    SpecInputDigest = specDigest,
                    Lods = lodOut.Lods,
                    TileUvRects = plantTileRects
                };
                builtPlants.Add(built);

                manifest.Plants[spec.PlantId] = new PlantBuildManifestEntry
                {
                    SpecInputDigest = specDigest,
                    ActualLodTris = lodOut.Lods.Select(l => l.TriangleCount).ToArray(),
                    TileUvRects = plantTileRects,
                    ExpectedAssetGuids = new Dictionary<string, string>
                    {
                        [$"Meshes/{spec.PlantId}_LOD0.asset"] = DigestUtility.DeterministicGuidHex(packSpec.PackId, $"Generated/Meshes/{spec.PlantId}_LOD0.asset"),
                        [$"Meshes/{spec.PlantId}_LOD1.asset"] = DigestUtility.DeterministicGuidHex(packSpec.PackId, $"Generated/Meshes/{spec.PlantId}_LOD1.asset"),
                        [$"Meshes/{spec.PlantId}_LOD2.asset"] = DigestUtility.DeterministicGuidHex(packSpec.PackId, $"Generated/Meshes/{spec.PlantId}_LOD2.asset"),
                        [$"Prefabs/{spec.PlantId}.prefab"] = DigestUtility.DeterministicGuidHex(packSpec.PackId, $"Generated/Prefabs/{spec.PlantId}.prefab")
                    }
                };
            }

            return new PackBuildResult
            {
                Atlas = atlas,
                Plants = builtPlants,
                Manifest = manifest
            };
        }
    }
}
