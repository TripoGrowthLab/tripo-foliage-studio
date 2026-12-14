using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using SharpGLTF.Schema2;
using StbImageSharp;
using StbImageWriteSharp;
using TripoFoliage.Core.Domain;
using TripoFoliage.Core.Geometry;
using TripoFoliage.Core.IO;
using TripoFoliage.Core.Textures;
using Xunit;

namespace TripoFoliage.Core.Tests
{
    internal sealed class TestStbCodec : IImageCodec
    {
        public RgbaImage DecodeRgba(byte[] encodedBytes)
        {
            var img = ImageResult.FromMemory(encodedBytes, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
            return new RgbaImage(img.Width, img.Height, img.Data);
        }

        public byte[] EncodePng(RgbaImage image)
        {
            using var ms = new MemoryStream();
            new ImageWriter().WritePng(image.Pixels, image.Width, image.Height, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, ms);
            return ms.ToArray();
        }
    }

    public sealed class GeometryAndGlbOracleTests
    {
        [Fact]
        public void SimpleGlbReader_MatchesSharpGltfOracle_OnRealPhase0TripoGlb()
        {
            string realGlb = "/Volumes/Data/tripo-foliage/phase0-spike/outputs/poppy_head_standard_model_url.glb";
            if (!File.Exists(realGlb))
                return; // Skips gracefully on machines without Phase 0 fixture

            var codec = new TestStbCodec();
            byte[] bytes = File.ReadAllBytes(realGlb);

            // Our zero-transitive-dep SimpleGlbReader
            var ours = new SimpleGlbReader().ReadGlb(bytes, codec, "poppy:head");

            // Independent Oracle: SharpGLTF.Core
            var oracleModel = ModelRoot.Load(realGlb);
            int oracleVerts = 0, oracleTris = 0;
            foreach (var n in oracleModel.LogicalNodes.Where(x => x.Mesh != null))
            foreach (var p in n.Mesh.Primitives)
            {
                oracleVerts += p.GetVertexAccessor("POSITION")!.Count;
                oracleTris += p.GetTriangleIndices().Count();
            }

            Assert.Equal(oracleVerts, ours.Mesh.VertexCount);
            Assert.Equal(oracleTris, ours.Mesh.TriangleCount);
            Assert.NotNull(ours.BaseColorTexture);
            Assert.Equal(2048, ours.BaseColorTexture!.Width);
            Assert.Equal(2048, ours.BaseColorTexture.Height);

            AssertGeometryInvariants(ours.Mesh, checkRootWind: false);
        }

        [Fact]
        public void BladeAndHybridFlower_PackBuilder_SatisfiesAllGeometryWindAndAtlasInvariants()
        {
            // Create synthetic crisp 2D botanical sheet (flower head top-center + 2 leaves bottom)
            var sheet = BuildSyntheticFlowerSheet(512, 512);
            var parts = AlphaPartDetector.DetectCandidateParts(sheet, PlantKind.HybridFlower);
            Assert.True(parts.Count >= 3);
            Assert.Contains(parts, p => p.Role == PlantPartRole.FlowerHead);
            Assert.Contains(parts, p => p.Role == PlantPartRole.Leaf);

            // Synthetic 3D flower head mesh (cube-cup with valid UVs)
            var headGlb = new GlbReadResult
            {
                Mesh = BuildSyntheticCupMesh("poppy:flower_head_3d"),
                BaseColorTexture = RgbaImage.CreateSolid(256, 256, 220, 40, 40, 255)
            };

            var packSpec = new FoliagePackSpec
            {
                PackId = "test-pack",
                AtlasResolution = 1024,
                TargetTexelDensityPxPerMeter = 512,
                AtlasPaddingPx = 8
            };

            var bladeSheet = BuildSyntheticGrassSheet(512, 512);
            var grassSpec = new PlantSpec
            {
                PlantId = "grass_01",
                DisplayName = "Grass",
                Kind = PlantKind.Blade,
                Adopted2D = new AdoptedArtifact { Sha256 = "sha_grass", GenerationInputDigest = "d_grass" },
                Parts = AlphaPartDetector.DetectCandidateParts(bladeSheet, PlantKind.Blade),
                Payload = new BladePayload { BladeMode = BladeGeometryMode.CurvedStrip, ClusterBladeCount = 6, SegmentsPerBlade = 4 },
                Budget = new PolyBudget { Lod0Tris = 300, Lod1Tris = 150, Lod2Tris = 60, RealHeightMeters = 0.4f }
            };

            var flowerSpec = new PlantSpec
            {
                PlantId = "poppy_01",
                DisplayName = "Poppy",
                Kind = PlantKind.HybridFlower,
                Adopted2D = new AdoptedArtifact { Sha256 = "sha_poppy", GenerationInputDigest = "d_poppy" },
                Parts = parts,
                Payload = new HybridFlowerPayload
                {
                    Adopted3D = new AdoptedArtifact { Sha256 = "sha_head", GenerationInputDigest = "d_head" },
                    StemSides = 4
                },
                Budget = new PolyBudget { Lod0Tris = 500, Lod1Tris = 250, Lod2Tris = 100, RealHeightMeters = 0.5f }
            };

            var built = PackBuilder.BuildPack(packSpec, new[]
            {
                new PlantSourceBundle { Spec = grassSpec, Sheet2D = bladeSheet },
                new PlantSourceBundle { Spec = flowerSpec, Sheet2D = sheet, FlowerHead3D = headGlb }
            });

            Assert.Equal(2, built.Plants.Count);

            // Check no overlapping UV rects in shared atlas
            var rects = built.Atlas.TileUvRects.Values.ToList();
            for (int i = 0; i < rects.Count; i++)
            for (int j = i + 1; j < rects.Count; j++)
            {
                bool overlap = rects[i].X < rects[j].X + rects[j].Width - 1e-5f &&
                               rects[i].X + rects[i].Width > rects[j].X + 1e-5f &&
                               rects[i].Y < rects[j].Y + rects[j].Height - 1e-5f &&
                               rects[i].Y + rects[i].Height > rects[j].Y + 1e-5f;
                Assert.False(overlap, $"Atlas UV rects {i} and {j} overlap!");
            }

            foreach (var p in built.Plants)
            {
                Assert.True(p.Lods[0].TriangleCount >= p.Lods[1].TriangleCount);
                Assert.True(p.Lods[1].TriangleCount >= p.Lods[2].TriangleCount);
                foreach (var lod in p.Lods)
                    AssertGeometryInvariants(lod, checkRootWind: true);
            }

            // Anti-tear wind invariant on HybridFlower: attached flower head vertices have UV1.y == 1 and uniform Color.R
            var poppyLod0 = built.Plants.First(p => p.PlantId == "poppy_01").Lods[0];
            var headIndices = Enumerable.Range(0, poppyLod0.VertexCount)
                .Where(i => poppyLod0.Uv1[i].Y > 0.5f)
                .ToList();
            Assert.NotEmpty(headIndices);
            byte firstWindR = poppyLod0.Colors[headIndices[0]].R;
            Assert.All(headIndices, idx => Assert.Equal(firstWindR, poppyLod0.Colors[idx].R));
        }

        [Fact]
        public void MaxRectsAtlasPacker_RejectsCapacityOverflowDeterministically()
        {
            var packSpec = new FoliagePackSpec { PackId = "tiny", AtlasResolution = 1024, TargetTexelDensityPxPerMeter = 512, AtlasPaddingPx = 8 };
            var tiles = Enumerable.Range(0, 12).Select(i => new AtlasTileInput
            {
                TileId = $"p{i}:tile",
                PlantId = $"p{i}",
                SourceSha256 = $"sha_{i}",
                SourceImage = RgbaImage.CreateSolid(512, 512, 200, 100, 50, 255),
                PhysicalWidthMeters = 1.0f,
                PhysicalHeightMeters = 1.0f,
                ForceOpaqueAlpha = true
            }).ToList();

            Assert.Throws<AtlasCapacityExceededException>(() => MaxRectsAtlasPacker.Pack(packSpec, tiles));
        }

        private static void AssertGeometryInvariants(RawMesh mesh, bool checkRootWind)
        {
            Assert.True(mesh.VertexCount > 0);
            Assert.True(mesh.TriangleCount > 0);
            for (int i = 0; i < mesh.VertexCount; i++)
            {
                var p = mesh.Positions[i];
                Assert.False(float.IsNaN(p.X) || float.IsNaN(p.Y) || float.IsNaN(p.Z));
                var uv = mesh.Uv0[i];
                Assert.InRange(uv.X, -0.001f, 1.001f);
                Assert.InRange(uv.Y, -0.001f, 1.001f);
                if (checkRootWind && p.Y <= 0.002f && mesh.Uv1[i].Y < 0.5f)
                    Assert.Equal(0, mesh.Colors[i].R);
            }
            for (int i = 0; i + 2 < mesh.Indices.Count; i += 3)
            {
                var p0 = mesh.Positions[mesh.Indices[i]];
                var p1 = mesh.Positions[mesh.Indices[i + 1]];
                var p2 = mesh.Positions[mesh.Indices[i + 2]];
                Assert.True(Vector3.Cross(p1 - p0, p2 - p0).Length() > 1e-8f, "Zero-area triangle detected.");
            }
        }

        private static RgbaImage BuildSyntheticGrassSheet(int w, int h)
        {
            var px = new byte[w * h * 4];
            for (int b = 0; b < 3; b++)
            {
                int cx = 90 + b * 165;
                for (int y = 40; y < h - 20; y++)
                for (int x = cx - 22; x <= cx + 22; x++)
                {
                    int o = (y * w + x) * 4;
                    px[o] = 70; px[o + 1] = 160; px[o + 2] = 50; px[o + 3] = 255;
                }
            }
            return new RgbaImage(w, h, px);
        }

        private static RgbaImage BuildSyntheticFlowerSheet(int w, int h)
        {
            var px = new byte[w * h * 4];
            // Top-center circle flower head
            for (int y = 30; y < 210; y++)
            for (int x = 166; x < 346; x++)
            {
                float dx = x - 256, dy = y - 120;
                if (dx * dx + dy * dy <= 85 * 85)
                {
                    int o = (y * w + x) * 4;
                    px[o] = 220; px[o + 1] = 40; px[o + 2] = 40; px[o + 3] = 255;
                }
            }
            // Two bottom leaves
            foreach (int cx in new[] { 130, 382 })
            {
                for (int y = 260; y < 480; y++)
                for (int x = cx - 45; x <= cx + 45; x++)
                {
                    int o = (y * w + x) * 4;
                    px[o] = 65; px[o + 1] = 145; px[o + 2] = 48; px[o + 3] = 255;
                }
            }
            return new RgbaImage(w, h, px);
        }

        private static RawMesh BuildSyntheticCupMesh(string tileId)
        {
            var mesh = new RawMesh { Name = tileId };
            int rings = 4, segs = 12;
            for (int r = 0; r <= rings; r++)
            {
                float t = r / (float)rings;
                float rad = 0.08f + 0.35f * MathF.Sin(t * MathF.PI * 0.65f);
                float y = t * 0.5f;
                for (int s = 0; s <= segs; s++)
                {
                    float ang = (s / (float)segs) * MathF.PI * 2f;
                    mesh.Positions.Add(new Vector3(MathF.Cos(ang) * rad, y, MathF.Sin(ang) * rad));
                    mesh.Normals.Add(Vector3.Normalize(new Vector3(MathF.Cos(ang), 0.3f, MathF.Sin(ang))));
                    mesh.Uv0.Add(new Vector2(s / (float)segs, t));
                    mesh.Uv1.Add(Vector2.Zero);
                    mesh.Colors.Add(new Color32Data(255, 0, 0, 255));
                    mesh.VertexTileIds.Add(tileId);
                }
            }
            int stride = segs + 1;
            for (int r = 0; r < rings; r++)
            for (int s = 0; s < segs; s++)
            {
                int a = r * stride + s, b = a + 1, c = (r + 1) * stride + s, d = c + 1;
                mesh.Indices.Add(a); mesh.Indices.Add(c); mesh.Indices.Add(d);
                mesh.Indices.Add(a); mesh.Indices.Add(d); mesh.Indices.Add(b);
            }
            mesh.RecomputeBounds();
            return mesh;
        }
    }
}
