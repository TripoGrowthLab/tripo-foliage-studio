using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using StbImageSharp;
using StbImageWriteSharp;
using TripoFoliage.Core.Domain;
using TripoFoliage.Core.Geometry;
using TripoFoliage.Core.IO;

namespace TripoFoliage.Cli
{
    internal sealed class StbImageCodec : IImageCodec
    {
        public RgbaImage DecodeRgba(byte[] encodedBytes)
        {
            var img = ImageResult.FromMemory(encodedBytes, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
            return new RgbaImage(img.Width, img.Height, img.Data);
        }

        public byte[] EncodePng(RgbaImage image)
        {
            using var ms = new MemoryStream();
            var writer = new ImageWriter();
            writer.WritePng(image.Pixels, image.Width, image.Height, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, ms);
            return ms.ToArray();
        }
    }

    internal static class Program
    {
        public static int Main(string[] args)
        {
            // Offline pack build smoke driver: takes Phase 0 real 2K PNGs + real Tripo GLB -> builds shared Atlas + 3-LOD OBJs
            string inputDir = args.Length > 0 ? args[0] : "/Volumes/Data/tripo-foliage/phase0-spike/outputs";
            string outDir = args.Length > 1 ? args[1] : "/Volumes/Data/tripo-foliage/phase1-cli-out";
            Directory.CreateDirectory(outDir);

            var codec = new StbImageCodec();
            var glbReader = new SimpleGlbReader();

            var packSpec = new FoliagePackSpec
            {
                PackId = "meadow-demo-v1",
                DisplayName = "Meadow Demo Pack",
                AtlasResolution = 2048,
                TargetTexelDensityPxPerMeter = 512,
                AtlasPaddingPx = 8
            };

            var bundles = new List<PlantSourceBundle>();

            void AddBlade(string id, string display, string pngFile, BladeGeometryMode mode, float heightM, int blades)
            {
                string path = Path.Combine(inputDir, pngFile);
                if (!File.Exists(path)) return;
                byte[] raw = File.ReadAllBytes(path);
                string sha = DigestUtility.Sha256Bytes(raw);
                var img = codec.DecodeRgba(raw);
                var parts = AlphaPartDetector.DetectCandidateParts(img, PlantKind.Blade);
                var spec = new PlantSpec
                {
                    PlantId = id,
                    DisplayName = display,
                    Kind = PlantKind.Blade,
                    Adopted2D = new AdoptedArtifact { Sha256 = sha, GenerationInputDigest = "cli-offline" },
                    Parts = parts,
                    Payload = new BladePayload { BladeMode = mode, ClusterBladeCount = blades, SegmentsPerBlade = 4 },
                    Budget = new PolyBudget { Lod0Tris = 320, Lod1Tris = 160, Lod2Tris = 64, RealHeightMeters = heightM }
                };
                bundles.Add(new PlantSourceBundle { Spec = spec, Sheet2D = img });
            }

            AddBlade("meadow_grass", "Meadow Grass", "grass_2d.png", BladeGeometryMode.CurvedStrip, 0.35f, 7);
            AddBlade("wood_fern", "Wood Fern", "fern_2d.png", BladeGeometryMode.TightCutout, 0.55f, 5);

            string poppyPng = Path.Combine(inputDir, "poppy_2d.png");
            string poppyGlb = Path.Combine(inputDir, "poppy_head_standard_model_url.glb");
            if (File.Exists(poppyPng) && File.Exists(poppyGlb))
            {
                byte[] pngBytes = File.ReadAllBytes(poppyPng);
                byte[] glbBytes = File.ReadAllBytes(poppyGlb);
                string pngSha = DigestUtility.Sha256Bytes(pngBytes);
                string glbSha = DigestUtility.Sha256Bytes(glbBytes);
                var sheet = codec.DecodeRgba(pngBytes);
                var glb = glbReader.ReadGlb(glbBytes, codec, "field_poppy:flower_head_3d");
                var parts = AlphaPartDetector.DetectCandidateParts(sheet, PlantKind.HybridFlower);

                var poppySpec = new PlantSpec
                {
                    PlantId = "field_poppy",
                    DisplayName = "Field Poppy",
                    Kind = PlantKind.HybridFlower,
                    Adopted2D = new AdoptedArtifact { Sha256 = pngSha, GenerationInputDigest = "cli-offline-2d" },
                    Parts = parts,
                    Payload = new HybridFlowerPayload
                    {
                        Adopted3D = new AdoptedArtifact { Sha256 = glbSha, GenerationInputDigest = "cli-offline-3d" },
                        StemSides = 4,
                        StemHeightRatio = 0.72f
                    },
                    Budget = new PolyBudget { Lod0Tris = 800, Lod1Tris = 400, Lod2Tris = 180, RealHeightMeters = 0.48f }
                };
                bundles.Add(new PlantSourceBundle { Spec = poppySpec, Sheet2D = sheet, FlowerHead3D = glb });
            }

            string daisyPng = Path.Combine(inputDir, "daisy_2d.png");
            if (File.Exists(daisyPng))
            {
                byte[] pngBytes = File.ReadAllBytes(daisyPng);
                string pngSha = DigestUtility.Sha256Bytes(pngBytes);
                var sheet = codec.DecodeRgba(pngBytes);
                var parts = AlphaPartDetector.DetectCandidateParts(sheet, PlantKind.CardFlower);
                var daisySpec = new PlantSpec
                {
                    PlantId = "oxeye_daisy_2d",
                    DisplayName = "Oxeye Daisy ($0.10 CardFlower)",
                    Kind = PlantKind.CardFlower,
                    Adopted2D = new AdoptedArtifact { Sha256 = pngSha, GenerationInputDigest = "cli-offline-2d" },
                    Parts = parts,
                    Payload = new CardFlowerPayload(),
                    Budget = new PolyBudget { Lod0Tris = 320, Lod1Tris = 180, Lod2Tris = 72, RealHeightMeters = 0.44f }
                };
                bundles.Add(new PlantSourceBundle { Spec = daisySpec, Sheet2D = sheet });
            }

            var result = PackBuilder.BuildPack(packSpec, bundles);

            string atlasPath = Path.Combine(outDir, "Atlas_BaseMap.png");
            string normalAtlasPath = Path.Combine(outDir, "Atlas_NormalMap.png");
            File.WriteAllBytes(atlasPath, codec.EncodePng(result.Atlas.AtlasBaseMap));
            File.WriteAllBytes(normalAtlasPath, codec.EncodePng(result.Atlas.AtlasNormalMap));
            File.WriteAllText(Path.Combine(outDir, "build-manifest.json"), JsonConvert.SerializeObject(result.Manifest, Formatting.Indented));

            foreach (var p in result.Plants)
            {
                for (int lod = 0; lod < p.Lods.Length; lod++)
                {
                    string objPath = Path.Combine(outDir, $"{p.PlantId}_LOD{lod}.obj");
                    WriteObj(p.Lods[lod], objPath);
                }
                Console.WriteLine($"Built {p.PlantId}: LOD0={p.Lods[0].TriangleCount} tris, LOD1={p.Lods[1].TriangleCount} tris, LOD2={p.Lods[2].TriangleCount} tris (tiles={p.TileUvRects.Count})");
            }

            Console.WriteLine($"Shared Atlas written to {atlasPath} & {normalAtlasPath} ({result.Atlas.AtlasBaseMap.Width}x{result.Atlas.AtlasBaseMap.Height}, totalTiles={result.Atlas.TileUvRects.Count})");
            return 0;
        }

        private static void WriteObj(RawMesh mesh, string path)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# {mesh.Name} verts={mesh.VertexCount} tris={mesh.TriangleCount}");
            foreach (var p in mesh.Positions)
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "v {0:F6} {1:F6} {2:F6}", p.X, p.Y, p.Z));
            foreach (var uv in mesh.Uv0)
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "vt {0:F6} {1:F6}", uv.X, uv.Y));
            foreach (var n in mesh.Normals)
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "vn {0:F6} {1:F6} {2:F6}", n.X, n.Y, n.Z));
            for (int i = 0; i + 2 < mesh.Indices.Count; i += 3)
            {
                int a = mesh.Indices[i] + 1, b = mesh.Indices[i + 1] + 1, c = mesh.Indices[i + 2] + 1;
                sb.AppendLine($"f {a}/{a}/{a} {b}/{b}/{b} {c}/{c}/{c}");
            }
            File.WriteAllText(path, sb.ToString());
        }
    }
}
