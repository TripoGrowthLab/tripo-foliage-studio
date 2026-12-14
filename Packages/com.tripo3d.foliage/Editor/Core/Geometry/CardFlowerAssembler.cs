using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TripoFoliage.Core.Domain;
using TripoFoliage.Core.IO;

namespace TripoFoliage.Core.Geometry
{
    /// <summary>
    /// Economy ($0.10) flower builder requiring ZERO cloud 3D calls:
    /// 1) 2D separated rosette leaves
    /// 2) Procedural tapered 3D stem (shared with HybridFlowerAssembler)
    /// 3) Sculpted parabolic-cupped 2D botanical blossom disc (plus optional rotated inner corolla layer at LOD0/LOD1)
    ///    mounted rigidly to the stem tip with the exact same anti-tear world-space wind encoding.
    /// </summary>
    public static class CardFlowerAssembler
    {
        public static PlantLodBuildOutput AssembleCardFlower(
            PlantSpec spec,
            RgbaImage sheet2D,
            string sheetSha256)
        {
            if (!(spec.Payload is CardFlowerPayload cf))
                throw new InvalidOperationException("AssembleCardFlower requires CardFlowerPayload.");

            var parts = spec.Parts.Count > 0
                ? spec.Parts
                : AlphaPartDetector.DetectCandidateParts(sheet2D, PlantKind.CardFlower);

            var headPart = parts.FirstOrDefault(p => p.Role == PlantPartRole.FlowerHead) ?? parts.FirstOrDefault()
                ?? throw new InvalidOperationException($"CardFlower '{spec.PlantId}' has no detected flower head part.");
            var leafParts = parts.Where(p => p.Role == PlantPartRole.Leaf).ToList();
            var stemPart = parts.FirstOrDefault(p => p.Role == PlantPartRole.Stem) ?? leafParts.FirstOrDefault();

            var tiles = new List<AtlasTileInput>();
            float totalH = spec.Budget.RealHeightMeters;
            float stemH = totalH * cf.StemHeightRatio;
            float headSize = totalH * (1f - cf.StemHeightRatio + 0.08f) * cf.HeadScale;

            // 1. Leaf tiles
            var leafTiles = BladeMeshBuilder.PrepareLeafTiles(spec.PlantId, sheet2D, sheetSha256, leafParts, totalH * 0.55f);
            tiles.AddRange(leafTiles);

            // 2. Opaque 16x16 stem color swatch
            var stemSampleImg = stemPart != null ? sheet2D.CropNormalized(stemPart.CropRectNorm) : sheet2D;
            var (sr, sg, sb) = stemSampleImg.SampleAverageOpaqueRgb();
            string stemTileId = $"{spec.PlantId}:stem_swatch";
            tiles.Add(new AtlasTileInput
            {
                TileId = stemTileId,
                PlantId = spec.PlantId,
                SourceSha256 = $"{sheetSha256}:stem_swatch",
                SourceImage = RgbaImage.CreateSolid(16, 16, sr, sg, sb, 255),
                PhysicalWidthMeters = 0.02f,
                PhysicalHeightMeters = 0.02f,
                ForceOpaqueAlpha = true,
                IsSwatch = true
            });

            // 3. 2D FlowerHead transparent cutout tile (reuses the exact same $0.10 Botanical Sheet — 0 cloud 3D calls!)
            var headCrop = sheet2D.CropNormalized(headPart.CropRectNorm);
            float headAr = headCrop.Width / (float)Math.Max(1, headCrop.Height);
            string headTileId = $"{spec.PlantId}:flower_head_2d";
            tiles.Add(new AtlasTileInput
            {
                TileId = headTileId,
                PlantId = spec.PlantId,
                SourceSha256 = $"{sheetSha256}:{headPart.PartId}",
                SourceImage = headCrop,
                PhysicalWidthMeters = headSize * headAr,
                PhysicalHeightMeters = headSize,
                ForceOpaqueAlpha = false
            });

            // 4. Build stem curve + tip anchor
            const float plantSharedPhase = 0.37f;
            var (stemLod0, tipPos, tipTangent, tipWindR) = HybridFlowerAssembler.BuildStemTube(
                stemTileId, cf.StemBaseRadiusMeters, cf.StemTipRadiusMeters, cf.StemCurveMeters,
                stemH, spec.WindPreset, plantSharedPhase, segments: 5, sides: cf.StemSides);
            var (stemLod1, _, _, _) = HybridFlowerAssembler.BuildStemTube(
                stemTileId, cf.StemBaseRadiusMeters, cf.StemTipRadiusMeters, cf.StemCurveMeters,
                stemH, spec.WindPreset, plantSharedPhase, segments: 3, sides: Math.Max(3, cf.StemSides - 1));
            var (stemLod2, _, _, _) = HybridFlowerAssembler.BuildStemTube(
                stemTileId, cf.StemBaseRadiusMeters, cf.StemTipRadiusMeters, cf.StemCurveMeters,
                stemH, spec.WindPreset, plantSharedPhase, segments: 2, sides: 3);

            // 5. Build sculpted cupped 2D blossom heads across 3 LODs (0 QEM needed — parameterized grids)
            int res0 = Math.Max(2, cf.GridResolutionLod0);
            int res1 = Math.Max(2, res0 - 1);
            int res2 = 2;

            var headLod0 = BuildSculptedBlossomHead(headTileId, headSize, headAr, tipPos, tipTangent, tipWindR, plantSharedPhase, cf, res0, includeInnerCorolla: cf.LayeredCorolla);
            var headLod1 = BuildSculptedBlossomHead(headTileId, headSize, headAr, tipPos, tipTangent, tipWindR, plantSharedPhase, cf, res1, includeInnerCorolla: cf.LayeredCorolla);
            var headLod2 = BuildSculptedBlossomHead(headTileId, headSize, headAr, tipPos, tipTangent, tipWindR, plantSharedPhase, cf, res2, includeInnerCorolla: false);

            var lods = new RawMesh[3];
            RawMesh[] stems = { stemLod0, stemLod1, stemLod2 };
            RawMesh[] heads = { headLod0, headLod1, headLod2 };

            for (int lodIdx = 0; lodIdx < 3; lodIdx++)
            {
                var combined = new RawMesh { Name = $"{spec.PlantId}_LOD{lodIdx}" };
                if (leafParts.Count > 0)
                {
                    var leaves = BladeMeshBuilder.BuildClusterLod(
                        $"{spec.PlantId}_leaves_LOD{lodIdx}",
                        leafParts,
                        leafTiles,
                        cf.LeafConfig,
                        totalH,
                        spec.WindPreset,
                        lodIdx,
                        heightScaleMultiplier: 0.55f);
                    combined.Append(leaves);
                }

                combined.Append(stems[lodIdx]);
                combined.Append(heads[lodIdx]);
                combined.RecomputeBounds(spec.WindPreset.MaxWindDisplacementMeters);
                lods[lodIdx] = combined;
            }

            return new PlantLodBuildOutput
            {
                Lods = lods,
                TileInputs = tiles
            };
        }

        private static RawMesh BuildSculptedBlossomHead(
            string headTileId,
            float headHeight,
            float aspectRatio,
            Vector3 stemTipPos,
            Vector3 stemTipTangent,
            float stemTipWindR,
            float sharedPhase,
            CardFlowerPayload cf,
            int gridRes,
            bool includeInnerCorolla)
        {
            var alignRot = HybridFlowerAssembler.RotationFromTo(Vector3.UnitY, stemTipTangent);
            var tiltRot = Quaternion.CreateFromAxisAngle(Vector3.UnitX, cf.NaturalTiltDeg * (MathF.PI / 180f));
            var baseRot = Quaternion.Normalize(alignRot * tiltRot);

            float width = headHeight * Math.Max(0.65f, Math.Min(1.45f, aspectRatio));
            float depth = headHeight;

            var outer = BuildCuppedCorollaLayer(
                headTileId, width, depth, cf.CupDepth, gridRes,
                layerScale: 1.0f, layerYawRad: 0f, layerLiftMeters: -0.002f,
                baseRot, stemTipPos, stemTipWindR, sharedPhase);

            if (!includeInnerCorolla) return outer;

            // Secondary rotated & deeper-cupped inner corolla layer gives genuine volumetric silhouette from low grazing angles
            var inner = BuildCuppedCorollaLayer(
                headTileId, width, depth, cf.CupDepth * 1.38f, Math.Max(2, gridRes - 1),
                layerScale: 0.78f, layerYawRad: 36f * (MathF.PI / 180f), layerLiftMeters: 0.007f,
                baseRot, stemTipPos, stemTipWindR, sharedPhase);

            outer.Append(inner);
            outer.RecomputeBounds();
            return outer;
        }

        private static RawMesh BuildCuppedCorollaLayer(
            string headTileId,
            float width,
            float depth,
            float cupDepth,
            int gridRes,
            float layerScale,
            float layerYawRad,
            float layerLiftMeters,
            Quaternion baseRot,
            Vector3 stemTipPos,
            float stemTipWindR,
            float sharedPhase)
        {
            var mesh = new RawMesh { Name = headTileId };
            int vertsPerSide = gridRes + 1;
            float halfW = width * 0.5f * layerScale;
            float halfD = depth * 0.5f * layerScale;
            float maxR = MathF.Sqrt(halfW * halfW + halfD * halfD);

            var yawRot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, layerYawRad);
            var totalRot = Quaternion.Normalize(baseRot * yawRot);
            var rotMat = Matrix4x4.CreateFromQuaternion(totalRot);
            var liftVec = Vector3.Transform(new Vector3(0f, layerLiftMeters, 0f), Matrix4x4.CreateFromQuaternion(baseRot));
            var mountPos = stemTipPos + liftVec;

            for (int r = 0; r < vertsPerSide; r++)
            {
                float v = r / (float)gridRes; // 0 bottom -> 1 top in Unity UV space
                float lz = (v - 0.5f) * 2f * halfD;

                for (int c = 0; c < vertsPerSide; c++)
                {
                    float u = c / (float)gridRes;
                    float lx = (u - 0.5f) * 2f * halfW;

                    // Parabolic cup curvature: center at calyx (0,0,0), outer petals sweep smoothly upward + subtle wave ripple
                    float rn = MathF.Sqrt((u - 0.5f) * (u - 0.5f) + (v - 0.5f) * (v - 0.5f)) * 2f;
                    float rClamped = Math.Min(1.25f, rn);
                    float angle = MathF.Atan2(v - 0.5f, u - 0.5f);
                    float petalRipple = MathF.Cos(angle * 5f) * 0.035f * rClamped;
                    float ly = (cupDepth * rClamped * rClamped + petalRipple) * maxR;

                    var localPos = new Vector3(lx, ly, lz);
                    var worldPos = Vector3.Transform(localPos, rotMat) + mountPos;

                    // Soft botanical upward-cupped normal
                    var localNorm = Vector3.Normalize(new Vector3(-lx * cupDepth * 1.4f, maxR, -lz * cupDepth * 1.4f));
                    var worldNorm = Vector3.Normalize(Vector3.TransformNormal(localNorm, rotMat));

                    mesh.Positions.Add(worldPos);
                    mesh.Normals.Add(worldNorm);
                    mesh.Uv0.Add(new Vector2(u, v));
                    // Exact same anti-tear stem-tip rigid wind contract as 3D GLB flower heads
                    mesh.Uv1.Add(new Vector2(stemTipPos.Y, 1.0f));
                    float dist01 = Math.Min(1f, rClamped);
                    float ao = 0.84f + 0.14f * dist01;
                    mesh.Colors.Add(Color32Data.FromFloats(stemTipWindR, 0.36f * dist01, sharedPhase, ao));
                    mesh.VertexTileIds.Add(headTileId);
                }
            }

            // Left-handed CW winding facing +Y (skyward blossom face)
            for (int r = 0; r < gridRes; r++)
            {
                for (int c = 0; c < gridRes; c++)
                {
                    int bl = r * vertsPerSide + c;
                    int br = bl + 1;
                    int tl = (r + 1) * vertsPerSide + c;
                    int tr = tl + 1;

                    mesh.Indices.Add(bl);
                    mesh.Indices.Add(tl);
                    mesh.Indices.Add(tr);

                    mesh.Indices.Add(bl);
                    mesh.Indices.Add(tr);
                    mesh.Indices.Add(br);
                }
            }

            mesh.RecomputeBounds();
            return mesh;
        }
    }
}
