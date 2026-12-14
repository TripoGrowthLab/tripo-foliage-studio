using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TripoFoliage.Core.Domain;
using TripoFoliage.Core.IO;

namespace TripoFoliage.Core.Geometry
{
    public sealed class PlantLodBuildOutput
    {
        public RawMesh[] Lods { get; set; } = new RawMesh[3];
        public List<AtlasTileInput> TileInputs { get; set; } = new List<AtlasTileInput>();
    }

    public sealed class AtlasTileInput
    {
        public string TileId { get; set; } = string.Empty;
        public string PlantId { get; set; } = string.Empty;
        public string SourceSha256 { get; set; } = string.Empty;
        public RgbaImage SourceImage { get; set; } = null!;
        public float PhysicalWidthMeters { get; set; }
        public float PhysicalHeightMeters { get; set; }
        public bool ForceOpaqueAlpha { get; set; }
        public bool IsSwatch { get; set; }
    }

    /// <summary>
    /// Builds game-ready 3-LOD curved foliage clusters from separated 2D leaf parts.
    /// - CurvedStrip: V-folded midrib curved strips that trace real opaque silhouette widths (no flat card feel).
    /// - TightCutout: tighter contour sampling for serrated/fern fronds paired with lightweight Shader AlphaClip.
    /// - Parameterized LOD0/1/2 directly (no destructive QEM on thin blades).
    /// </summary>
    public static class BladeMeshBuilder
    {
        private const float GoldenAngleRad = 2.39996323f;

        public static PlantLodBuildOutput BuildBladePlant(
            PlantSpec spec,
            RgbaImage sheet2D,
            string sheetSha256)
        {
            if (!(spec.Payload is BladePayload payload))
                throw new InvalidOperationException("BuildBladePlant requires BladePayload.");

            var leafParts = spec.Parts.Where(p => p.Role == PlantPartRole.Leaf).ToList();
            if (leafParts.Count == 0)
            {
                leafParts = AlphaPartDetector.DetectCandidateParts(sheet2D, PlantKind.Blade);
            }
            if (leafParts.Count == 0)
                throw new InvalidOperationException($"No opaque leaf components found for plant '{spec.PlantId}'.");

            var tiles = PrepareLeafTiles(spec.PlantId, sheet2D, sheetSha256, leafParts, spec.Budget.RealHeightMeters);

            var lod0 = BuildClusterLod(spec.PlantId + "_LOD0", leafParts, tiles, payload, spec.Budget.RealHeightMeters, spec.WindPreset, lodIndex: 0);
            var lod1 = BuildClusterLod(spec.PlantId + "_LOD1", leafParts, tiles, payload, spec.Budget.RealHeightMeters, spec.WindPreset, lodIndex: 1);
            var lod2 = BuildClusterLod(spec.PlantId + "_LOD2", leafParts, tiles, payload, spec.Budget.RealHeightMeters, spec.WindPreset, lodIndex: 2);

            return new PlantLodBuildOutput
            {
                Lods = new[] { lod0, lod1, lod2 },
                TileInputs = tiles
            };
        }

        public static List<AtlasTileInput> PrepareLeafTiles(
            string plantId,
            RgbaImage sheet2D,
            string sheetSha256,
            IReadOnlyList<PlantPartAnnotation> leafParts,
            float realHeightMeters)
        {
            var tiles = new List<AtlasTileInput>(leafParts.Count);
            foreach (var part in leafParts)
            {
                var cropped = sheet2D.CropNormalized(part.CropRectNorm);
                float ar = cropped.Width / (float)Math.Max(1, cropped.Height);
                tiles.Add(new AtlasTileInput
                {
                    TileId = $"{plantId}:{part.PartId}",
                    PlantId = plantId,
                    SourceSha256 = $"{sheetSha256}:{part.PartId}",
                    SourceImage = cropped,
                    PhysicalWidthMeters = realHeightMeters * ar,
                    PhysicalHeightMeters = realHeightMeters,
                    ForceOpaqueAlpha = false
                });
            }
            return tiles;
        }

        public static RawMesh BuildClusterLod(
            string meshName,
            IReadOnlyList<PlantPartAnnotation> leafParts,
            IReadOnlyList<AtlasTileInput> leafTiles,
            BladePayload payload,
            float realHeightMeters,
            WindPreset wind,
            int lodIndex,
            float heightScaleMultiplier = 1.0f)
        {
            var mesh = new RawMesh { Name = meshName };

            int bladeCount = lodIndex switch
            {
                0 => Math.Max(1, payload.ClusterBladeCount),
                1 => Math.Max(1, (int)Math.Ceiling(payload.ClusterBladeCount * 0.65f)),
                _ => Math.Max(1, (int)Math.Ceiling(payload.ClusterBladeCount * 0.4f))
            };

            int segments = lodIndex switch
            {
                0 => Math.Max(2, payload.SegmentsPerBlade),
                1 => Math.Max(2, payload.SegmentsPerBlade / 2),
                _ => 1
            };

            bool useMidrib = lodIndex < 2; // LOD0 & LOD1 have V-folded midrib (3 cols), LOD2 drops to 2 cols

            for (int b = 0; b < bladeCount; b++)
            {
                int partIdx = b % leafParts.Count;
                var part = leafParts[partIdx];
                var tile = leafTiles[partIdx];

                float tIdx = bladeCount > 1 ? b / (float)(bladeCount - 1) : 0.5f;
                float yaw = b * GoldenAngleRad + Hash01(b, 17) * 0.42f;
                float radialFrac = (float)Math.Sqrt((b + 0.35f) / bladeCount);
                float radial = payload.ClusterRadiusMeters * radialFrac;
                float bladeHeight = realHeightMeters * heightScaleMultiplier * (0.76f + 0.42f * Hash01(b, 31));
                float ar = tile.SourceImage.Width / (float)Math.Max(1, tile.SourceImage.Height);
                float bladeWidth = bladeHeight * ar;
                // Outer blades lean further outward in a natural rosette / fountain silhouette
                float outwardTiltDeg = payload.OutwardTiltMinDeg + (payload.OutwardTiltMaxDeg - payload.OutwardTiltMinDeg) * (0.35f + 0.65f * radialFrac);
                float outwardTiltRad = outwardTiltDeg * (MathF.PI / 180f);
                float bendRad = (payload.BendAngleDeg * (0.72f + 0.55f * Hash01(b, 53))) * (MathF.PI / 180f);
                float twistRad = (payload.TwistDeg * (Hash01(b, 71) * 2f - 1f)) * (MathF.PI / 180f);
                float phase01 = Hash01(b, 97);

                var single = BuildSingleBlade(
                    tile.SourceImage,
                    tile.TileId,
                    part,
                    bladeWidth,
                    bladeHeight,
                    segments,
                    useMidrib,
                    payload.BladeMode == BladeGeometryMode.TightCutout,
                    bendRad,
                    payload.CupCurvature,
                    twistRad,
                    wind,
                    phase01);

                // Lean outward (+X pitch tilts +Y toward +Z) then rotate around Y into golden-angle rosette
                var tiltRot = Matrix4x4.CreateRotationX(outwardTiltRad);
                var yawRot = Matrix4x4.CreateRotationY(yaw);
                var xform = tiltRot * yawRot;
                // Radial offset points along the blade's rotated +Z outward direction
                var outDir = Vector3.TransformNormal(Vector3.UnitZ, yawRot);
                var offset = outDir * radial;

                for (int i = 0; i < single.Positions.Count; i++)
                {
                    single.Positions[i] = Vector3.Transform(single.Positions[i], xform) + offset;
                    single.Normals[i] = Vector3.Normalize(Vector3.TransformNormal(single.Normals[i], xform));
                }

                mesh.Append(single);
            }

            mesh.RecalculateNormals();

            // Stylized fluffy normals: blend geometric face normals toward radial-upward dome normal
            // Eliminates harsh faceted lighting seams between neighboring grass blades & fern fronds
            float fluffy = Math.Max(0f, Math.Min(0.95f, payload.FluffyNormalBlend));
            if (fluffy > 0.001f)
            {
                var domeCenter = new Vector3(0f, -realHeightMeters * 0.25f, 0f);
                for (int i = 0; i < mesh.Positions.Count; i++)
                {
                    var domeN = Vector3.Normalize(mesh.Positions[i] - domeCenter + Vector3.UnitY * (realHeightMeters * 0.35f));
                    var blended = Vector3.Lerp(mesh.Normals[i], domeN, fluffy);
                    float len = blended.Length();
                    mesh.Normals[i] = len > 1e-6f ? blended / len : Vector3.UnitY;
                }
            }

            mesh.RecomputeBounds(wind.MaxWindDisplacementMeters);
            return mesh;
        }

        private static RawMesh BuildSingleBlade(
            RgbaImage cropImg,
            string tileId,
            PlantPartAnnotation part,
            float widthMeters,
            float heightMeters,
            int segments,
            bool useMidrib,
            bool tightCutout,
            float bendRad,
            float cupCurvature,
            float twistRad,
            WindPreset wind,
            float phase01)
        {
            var mesh = new RawMesh { Name = tileId };
            int rows = segments + 1;
            int cols = useMidrib ? 3 : 2;
            float baseX = Math.Max(0.15f, Math.Min(0.85f, part.BaseAnchorNorm.X));

            for (int r = 0; r < rows; r++)
            {
                float vNorm = r / (float)segments; // 0 = bottom root, 1 = top tip
                // Image Y=0 is top, so row in image is (1 - vNorm)
                float imgY = (1f - vNorm) * (cropImg.Height - 1);
                var (uLeft, uRight) = MeasureRowOpaqueSpan(cropImg, (int)Math.Round(imgY), tightCutout ? 0.025f : 0.015f);

                // Smoothly taper top tip so triangles never collapse to zero area
                if (uRight - uLeft < 0.04f)
                {
                    float mid = (uLeft + uRight) * 0.5f;
                    uLeft = Math.Max(0f, mid - 0.02f);
                    uRight = Math.Min(1f, mid + 0.02f);
                }

                float uMid = (uLeft + uRight) * 0.5f;

                // Arc curve along +Y bending toward +Z
                float arcAngle = bendRad * vNorm;
                float y = bendRad > 1e-4f
                    ? (heightMeters / bendRad) * MathF.Sin(arcAngle)
                    : heightMeters * vNorm;
                float z = bendRad > 1e-4f
                    ? (heightMeters / bendRad) * (1f - MathF.Cos(arcAngle))
                    : 0f;

                // Wind vertex color: R strictly 0 at root (vNorm <= RootAnchorRatio)
                float bendW = SmoothStep(wind.RootAnchorRatio, 1.0f, vNorm);
                float windR = bendW * bendW;
                float ao = 0.45f + 0.55f * SmoothStep(0f, 0.35f, vNorm);

                float twist = twistRad * vNorm;
                float cosT = MathF.Cos(twist);
                float sinT = MathF.Sin(twist);

                for (int c = 0; c < cols; c++)
                {
                    float u = cols == 3
                        ? (c == 0 ? uLeft : c == 1 ? uMid : uRight)
                        : (c == 0 ? uLeft : uRight);

                    float localX = (u - baseX) * widthMeters;
                    // V-shaped cup depth: edges curve slightly forward/back relative to midrib
                    float distFromMid = MathF.Abs(u - uMid) / Math.Max(0.05f, (uRight - uLeft) * 0.5f);
                    float localCupZ = cupCurvature * widthMeters * 0.25f * distFromMid * MathF.Sin(vNorm * MathF.PI);

                    // Apply twist around blade spine
                    float rx = localX * cosT - localCupZ * sinT;
                    float rz = localX * sinT + localCupZ * cosT;

                    mesh.Positions.Add(new Vector3(rx, y, z + rz));
                    mesh.Normals.Add(new Vector3(0f, 0f, -1f));
                    // Unity UV0: (0,0) bottom-left, (1,1) top-right
                    mesh.Uv0.Add(new Vector2(u, vNorm));
                    mesh.Uv1.Add(Vector2.Zero);

                    float flutterG = windR * (0.25f + 0.75f * distFromMid);
                    mesh.Colors.Add(Color32Data.FromFloats(windR, flutterG, phase01, ao));
                    mesh.VertexTileIds.Add(tileId);
                }
            }

            // Left-handed CW triangles facing -Z
            for (int r = 0; r < segments; r++)
            {
                for (int c = 0; c < cols - 1; c++)
                {
                    int bl = r * cols + c;
                    int br = bl + 1;
                    int tl = (r + 1) * cols + c;
                    int tr = tl + 1;

                    mesh.Indices.Add(bl);
                    mesh.Indices.Add(tl);
                    mesh.Indices.Add(tr);

                    mesh.Indices.Add(bl);
                    mesh.Indices.Add(tr);
                    mesh.Indices.Add(br);
                }
            }

            return mesh;
        }

        private static (float ULeft, float URight) MeasureRowOpaqueSpan(RgbaImage img, int rowY, float marginNorm)
        {
            int y0 = Math.Max(0, rowY - 2);
            int y1 = Math.Min(img.Height - 1, rowY + 2);
            int minX = img.Width, maxX = -1;

            for (int y = y0; y <= y1; y++)
            {
                int rowOff = y * img.Width * 4;
                for (int x = 0; x < img.Width; x++)
                {
                    if (img.Pixels[rowOff + x * 4 + 3] > 32)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                    }
                }
            }

            if (maxX < minX) return (0.4f, 0.6f);
            float ul = Math.Max(0f, minX / (float)img.Width - marginNorm);
            float ur = Math.Min(1f, (maxX + 1) / (float)img.Width + marginNorm);
            return (ul, ur);
        }

        private static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = Math.Max(0f, Math.Min(1f, (x - edge0) / Math.Max(1e-5f, edge1 - edge0)));
            return t * t * (3f - 2f * t);
        }

        private static float Hash01(int a, int b)
        {
            unchecked
            {
                uint h = (uint)(a * 374761393 + b * 668265263);
                h = (h ^ (h >> 13)) * 1274126177u;
                return ((h ^ (h >> 16)) & 0xFFFF) / 65535f;
            }
        }
    }
}
