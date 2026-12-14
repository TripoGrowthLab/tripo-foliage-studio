using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TripoFoliage.Core.Domain;
using TripoFoliage.Core.IO;

namespace TripoFoliage.Core.Geometry
{
    /// <summary>
    /// Assembles a HybridFlower plant (3-LOD) from:
    /// 1) 2D separated leaves (excluding FlowerHead & Stem parts)
    /// 2) Procedural 3-5 sided tapered 3D stem cylinder (opaque 8x8 swatch UV)
    /// 3) Tripo 3D flower head GLB mounted onto the exact stem tip anchor with 3mm calyx overlap
    ///
    /// Wind anti-tear contract:
    /// All flower-head vertices share the stem tip's rigid wind bend weight & phase (stored in Color.R, Color.B, and UV1.x=stemTipY, UV1.y=1),
    /// while Color.G ramps flutter outward from the calyx base so strong wind NEVER splits the flower head off the stem.
    /// </summary>
    public static class HybridFlowerAssembler
    {
        public static PlantLodBuildOutput AssembleHybridFlower(
            PlantSpec spec,
            RgbaImage sheet2D,
            string sheetSha256,
            GlbReadResult flowerHeadGlb,
            string glbSha256)
        {
            if (!(spec.Payload is HybridFlowerPayload hf))
                throw new InvalidOperationException("AssembleHybridFlower requires HybridFlowerPayload.");

            // Validate UV0 range of 3D head before packing into shared atlas
            for (int i = 0; i < flowerHeadGlb.Mesh.Uv0.Count; i++)
            {
                var uv = flowerHeadGlb.Mesh.Uv0[i];
                if (uv.X < -0.02f || uv.X > 1.02f || uv.Y < -0.02f || uv.Y > 1.02f)
                    throw new InvalidOperationException($"3D flower head UV0 out of [0,1] range ({uv.X:F3}, {uv.Y:F3}); tiling UVs cannot be safely packed into shared atlas.");
            }

            var parts = spec.Parts.Count > 0
                ? spec.Parts
                : AlphaPartDetector.DetectCandidateParts(sheet2D, PlantKind.HybridFlower);

            var leafParts = parts.Where(p => p.Role == PlantPartRole.Leaf).ToList();
            var stemPart = parts.FirstOrDefault(p => p.Role == PlantPartRole.Stem) ?? leafParts.FirstOrDefault();

            var tiles = new List<AtlasTileInput>();
            float totalH = spec.Budget.RealHeightMeters;
            float stemH = totalH * hf.StemHeightRatio;
            float headH = totalH * (1f - hf.StemHeightRatio + 0.06f) * hf.HeadScale;

            // 1. Leaf tiles (lower cluster leaves ~55% of total plant height)
            var leafTiles = BladeMeshBuilder.PrepareLeafTiles(spec.PlantId, sheet2D, sheetSha256, leafParts, totalH * 0.55f);
            tiles.AddRange(leafTiles);

            // 2. Opaque 8x8 Stem color swatch sampled from stem (or leaf) opaque pixels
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

            // 3. 3D FlowerHead BaseColor tile (forced Alpha = 255 so shared AlphaClip shader never punches holes in 3D head)
            string headTileId = $"{spec.PlantId}:flower_head_3d";
            var headTex = flowerHeadGlb.BaseColorTexture != null
                ? flowerHeadGlb.BaseColorTexture.WithOpaqueAlpha()
                : RgbaImage.CreateSolid(64, 64, 210, 60, 60, 255);

            tiles.Add(new AtlasTileInput
            {
                TileId = headTileId,
                PlantId = spec.PlantId,
                SourceSha256 = $"{glbSha256}:basecolor",
                SourceImage = headTex,
                PhysicalWidthMeters = headH,
                PhysicalHeightMeters = headH,
                ForceOpaqueAlpha = true
            });

            // 4. Build stem curve + tip anchor & shared wind phase
            const float plantSharedPhase = 0.37f;
            var (stemLod0, tipPos, tipTangent, tipWindR) = BuildStemTube(
                stemTileId, hf.StemBaseRadiusMeters, hf.StemTipRadiusMeters, hf.StemCurveMeters,
                stemH, spec.WindPreset, plantSharedPhase, segments: 5, sides: hf.StemSides);
            var (stemLod1, _, _, _) = BuildStemTube(
                stemTileId, hf.StemBaseRadiusMeters, hf.StemTipRadiusMeters, hf.StemCurveMeters,
                stemH, spec.WindPreset, plantSharedPhase, segments: 3, sides: Math.Max(3, hf.StemSides - 1));
            var (stemLod2, _, _, _) = BuildStemTube(
                stemTileId, hf.StemBaseRadiusMeters, hf.StemTipRadiusMeters, hf.StemCurveMeters,
                stemH, spec.WindPreset, plantSharedPhase, segments: 2, sides: 3);

            // 5. Align & rig 3D flower head LOD0, then safely simplify for LOD1/LOD2
            var headLod0 = PrepareMountedFlowerHead(flowerHeadGlb.Mesh, headTileId, headH, tipPos, tipTangent, tipWindR, plantSharedPhase, hf);
            int headTargetLod1 = Math.Max(48, (int)(headLod0.TriangleCount * 0.5f));
            int headTargetLod2 = Math.Max(28, (int)(headLod0.TriangleCount * 0.25f));
            var headLod1 = MeshLodSimplifier.SimplifySafe(headLod0, headTargetLod1, protectBottomYRatio: 0.12f).Mesh;
            var headLod2 = MeshLodSimplifier.SimplifySafe(headLod1, headTargetLod2, protectBottomYRatio: 0.12f).Mesh;

            // 6. Combine Leaves + Stem + Mounted Flower Head per LOD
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
                        hf.LeafConfig,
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

        internal static (RawMesh Mesh, Vector3 TipPos, Vector3 TipTangent, float TipWindR) BuildStemTube(
            string tileId,
            float baseRadiusMeters,
            float tipRadiusMeters,
            float curveMeters,
            float stemHeight,
            WindPreset wind,
            float sharedPhase,
            int segments,
            int sides)
        {
            var mesh = new RawMesh { Name = tileId };
            int rings = segments + 1;

            Vector3 EvalCenter(float t) => new Vector3(0f, stemHeight * t, curveMeters * t * t);
            Vector3 EvalTangent(float t) => Vector3.Normalize(new Vector3(0f, stemHeight, 2f * curveMeters * t));

            for (int r = 0; r < rings; r++)
            {
                float t = r / (float)segments;
                var center = EvalCenter(t);
                var tangent = EvalTangent(t);
                var right = Vector3.UnitX;
                var forward = Vector3.Normalize(Vector3.Cross(right, tangent));
                float radius = baseRadiusMeters * (1f - t) + tipRadiusMeters * t;

                float bendW = SmoothStep(wind.RootAnchorRatio, 1.0f, t);
                float windR = bendW * bendW;
                float ao = 0.45f + 0.55f * SmoothStep(0f, 0.35f, t);

                for (int s = 0; s < sides; s++)
                {
                    float ang = (s / (float)sides) * MathF.PI * 2f;
                    var radialDir = right * MathF.Cos(ang) + forward * MathF.Sin(ang);
                    mesh.Positions.Add(center + radialDir * radius);
                    mesh.Normals.Add(radialDir);
                    mesh.Uv0.Add(new Vector2(0.5f, 0.5f)); // Safe center of opaque 16x16 stem swatch
                    mesh.Uv1.Add(Vector2.Zero);
                    mesh.Colors.Add(Color32Data.FromFloats(windR, 0.05f * windR, sharedPhase, ao));
                    mesh.VertexTileIds.Add(tileId);
                }
            }

            // Left-handed CW outward triangles
            for (int r = 0; r < segments; r++)
            {
                int ringA = r * sides;
                int ringB = (r + 1) * sides;
                for (int s = 0; s < sides; s++)
                {
                    int sn = (s + 1) % sides;
                    int a0 = ringA + s, a1 = ringA + sn;
                    int b0 = ringB + s, b1 = ringB + sn;

                    mesh.Indices.Add(a0);
                    mesh.Indices.Add(b0);
                    mesh.Indices.Add(b1);

                    mesh.Indices.Add(a0);
                    mesh.Indices.Add(b1);
                    mesh.Indices.Add(a1);
                }
            }

            var tipPos = EvalCenter(1f);
            var tipTan = EvalTangent(1f);
            float tipBend = SmoothStep(wind.RootAnchorRatio, 1.0f, 1.0f);
            return (mesh, tipPos, tipTan, tipBend * tipBend);
        }

        private static RawMesh PrepareMountedFlowerHead(
            RawMesh rawHead,
            string headTileId,
            float targetHeadHeight,
            Vector3 stemTipPos,
            Vector3 stemTipTangent,
            float stemTipWindR,
            float sharedPhase,
            HybridFlowerPayload hf)
        {
            var head = rawHead.Clone();
            head.RecomputeBounds();
            var bMin = head.BoundsMin;
            var bMax = head.BoundsMax;
            var bSize = bMax - bMin;

            // Auto-orient flat face-on generated flower discs (e.g. top-down poppy/daisy where X or Z is the thin stem axis)
            if (bSize.X < bSize.Y * 0.55f && bSize.X < bSize.Z * 0.55f)
            {
                // Rotate +X normal to +Y (blossom faces skyward) + gentle 18 deg natural tilt
                var fixRot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI * 0.5f) *
                             Quaternion.CreateFromAxisAngle(Vector3.UnitX, -18f * (MathF.PI / 180f));
                var fixMat = Matrix4x4.CreateFromQuaternion(fixRot);
                for (int i = 0; i < head.Positions.Count; i++)
                {
                    head.Positions[i] = Vector3.Transform(head.Positions[i], fixMat);
                    head.Normals[i] = Vector3.Normalize(Vector3.TransformNormal(head.Normals[i], fixMat));
                }
                head.RecomputeBounds();
                bMin = head.BoundsMin;
                bMax = head.BoundsMax;
                bSize = bMax - bMin;
            }
            else if (bSize.Z < bSize.X * 0.55f && bSize.Z < bSize.Y * 0.55f)
            {
                var fixRot = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI * 0.5f + 18f * (MathF.PI / 180f));
                var fixMat = Matrix4x4.CreateFromQuaternion(fixRot);
                for (int i = 0; i < head.Positions.Count; i++)
                {
                    head.Positions[i] = Vector3.Transform(head.Positions[i], fixMat);
                    head.Normals[i] = Vector3.Normalize(Vector3.TransformNormal(head.Normals[i], fixMat));
                }
                head.RecomputeBounds();
                bMin = head.BoundsMin;
                bMax = head.BoundsMax;
                bSize = bMax - bMin;
            }

            float srcMaxSpan = Math.Max(1e-4f, Math.Max(bSize.Y, Math.Max(bSize.X, bSize.Z)));
            float uniformScale = (targetHeadHeight * 1.15f) / srcMaxSpan;

            // Compute calyx bottom-pivot centroid from lowest 15% vertices
            float srcH = Math.Max(1e-4f, bSize.Y);
            float bottomBandY = bMin.Y + srcH * 0.15f;
            var pivotSum = Vector3.Zero;
            int pivotCnt = 0;
            for (int i = 0; i < head.Positions.Count; i++)
            {
                if (head.Positions[i].Y <= bottomBandY)
                {
                    pivotSum += head.Positions[i];
                    pivotCnt++;
                }
            }
            var bottomPivot = pivotCnt > 0 ? pivotSum / pivotCnt : new Vector3((bMin.X + bMax.X) * 0.5f, bMin.Y, (bMin.Z + bMax.Z) * 0.5f);

            // Build alignment rotation from +Y to stemTipTangent + user calibration Euler
            var alignRot = RotationFromTo(Vector3.UnitY, stemTipTangent);
            float ex = (hf.HeadAttachEulerDeg.Length > 0 ? hf.HeadAttachEulerDeg[0] : 0f) * (MathF.PI / 180f);
            float ey = (hf.HeadAttachEulerDeg.Length > 1 ? hf.HeadAttachEulerDeg[1] : 0f) * (MathF.PI / 180f);
            float ez = (hf.HeadAttachEulerDeg.Length > 2 ? hf.HeadAttachEulerDeg[2] : 0f) * (MathF.PI / 180f);
            var userRot = Quaternion.CreateFromYawPitchRoll(ey, ex, ez);
            var totalRot = Quaternion.Normalize(alignRot * userRot);
            var rotMat = Matrix4x4.CreateFromQuaternion(totalRot);

            var userOffset = new Vector3(
                hf.HeadAttachOffset.Length > 0 ? hf.HeadAttachOffset[0] : 0f,
                hf.HeadAttachOffset.Length > 1 ? hf.HeadAttachOffset[1] : -0.003f,
                hf.HeadAttachOffset.Length > 2 ? hf.HeadAttachOffset[2] : 0f);
            var mountPos = stemTipPos + Vector3.Transform(userOffset, rotMat);

            for (int i = 0; i < head.Positions.Count; i++)
            {
                var rel = (head.Positions[i] - bottomPivot) * uniformScale;
                float distFromCalyx = Math.Min(1f, rel.Length() / Math.Max(0.01f, targetHeadHeight));
                head.Positions[i] = Vector3.Transform(rel, rotMat) + mountPos;
                head.Normals[i] = Vector3.Normalize(Vector3.TransformNormal(head.Normals[i], rotMat));

                // Clamp minor numerical UV jitter into [0, 1]
                var uv = head.Uv0[i];
                head.Uv0[i] = new Vector2(Math.Max(0f, Math.Min(1f, uv.X)), Math.Max(0f, Math.Min(1f, uv.Y)));

                // Anti-tear wind contract:
                // UV1.x = rigid stem tip height, UV1.y = 1.0 (marks rigidly-attached flower head)
                // Color.R = stemTipWindR (exact match with stem tip!), Color.G = local petal flutter ramping from 0 at calyx
                head.Uv1[i] = new Vector2(stemTipPos.Y, 1.0f);
                head.Colors[i] = Color32Data.FromFloats(stemTipWindR, 0.35f * distFromCalyx, sharedPhase, 0.92f);
                head.VertexTileIds[i] = headTileId;
            }

            head.RecomputeBounds();
            return head;
        }

        internal static Quaternion RotationFromTo(Vector3 from, Vector3 to)
        {
            from = Vector3.Normalize(from);
            to = Vector3.Normalize(to);
            float dot = Vector3.Dot(from, to);
            if (dot > 0.9999f) return Quaternion.Identity;
            if (dot < -0.9999f) return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
            var axis = Vector3.Cross(from, to);
            return Quaternion.Normalize(new Quaternion(axis.X, axis.Y, axis.Z, 1f + dot));
        }

        private static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = Math.Max(0f, Math.Min(1f, (x - edge0) / Math.Max(1e-5f, edge1 - edge0)));
            return t * t * (3f - 2f * t);
        }
    }
}
