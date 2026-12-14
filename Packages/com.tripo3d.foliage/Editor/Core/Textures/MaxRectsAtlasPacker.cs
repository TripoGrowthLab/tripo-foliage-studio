using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using TripoFoliage.Core.Domain;
using TripoFoliage.Core.Geometry;
using TripoFoliage.Core.IO;

namespace TripoFoliage.Core.Textures
{
    public sealed class AtlasCapacityExceededException : Exception
    {
        public int AtlasResolution { get; }
        public int TileCount { get; }
        public AtlasCapacityExceededException(int resolution, int tileCount, string detail)
            : base($"Atlas ({resolution}x{resolution}) cannot fit {tileCount} tiles: {detail}")
        {
            AtlasResolution = resolution;
            TileCount = tileCount;
        }
    }

    public sealed class AtlasPackResult
    {
        public RgbaImage AtlasBaseMap { get; set; } = null!;
        public RgbaImage AtlasNormalMap { get; set; } = null!;
        public string AtlasInputDigest { get; set; } = string.Empty;
        /// <summary>Unity bottom-left normalized UV rect per TileId.</summary>
        public Dictionary<string, NormalizedRect> TileUvRects { get; set; } = new Dictionary<string, NormalizedRect>();
    }

    /// <summary>
    /// Unified MaxRects atlas packer for both 2D leaf crops and 3D GLB baseColor textures.
    /// - Dynamically scales tiles by physical size * targetTexelDensityPxPerMeter (clamped to [64..512] so 10+ tiles fit comfortably in 2048/4096)
    /// - Enforces strict capacity preflight before packing
    /// - Applies exact 4px Alpha Color Dilation bounded inside padding + 4px clean gutter (zero mipmap bleed)
    /// - Computes deterministic AtlasInputDigest over all tile IDs, hashes, sizes, and layout parameters
    /// </summary>
    public static class MaxRectsAtlasPacker
    {
        public static AtlasPackResult Pack(
            FoliagePackSpec packSpec,
            IReadOnlyList<AtlasTileInput> rawTiles)
        {
            packSpec.Validate();
            if (rawTiles == null || rawTiles.Count == 0)
                throw new InvalidOperationException("Cannot pack an empty tile list.");

            int atlasRes = packSpec.AtlasResolution;
            int totalPad = packSpec.AtlasPaddingPx; // per-side total padding (e.g. 8 = 4px dilation + 4px gutter)
            int dilationPx = Math.Min(4, totalPad / 2);

            // Deterministically sort by TileId before sizing, then pack largest-side first while recording stable digest
            var ordered = rawTiles.OrderBy(t => t.TileId, StringComparer.Ordinal).ToList();
            var sized = new List<(AtlasTileInput Input, RgbaImage Resized, int W, int H)>(ordered.Count);

            long totalAreaNeeded = 0;
            var digestParts = new List<string>
            {
                CoreConstants.CoreAlgoVersion,
                atlasRes.ToString(CultureInfo.InvariantCulture),
                packSpec.TargetTexelDensityPxPerMeter.ToString(CultureInfo.InvariantCulture),
                totalPad.ToString(CultureInfo.InvariantCulture),
                packSpec.NormalMapStrength.ToString("F2", CultureInfo.InvariantCulture)
            };

            foreach (var t in ordered)
            {
                int targetW, targetH;
                if (t.IsSwatch)
                {
                    targetW = 16;
                    targetH = 16;
                }
                else
                {
                    int desiredW = (int)Math.Round(t.PhysicalWidthMeters * packSpec.TargetTexelDensityPxPerMeter);
                    int desiredH = (int)Math.Round(t.PhysicalHeightMeters * packSpec.TargetTexelDensityPxPerMeter);
                    int minEdge = t.ForceOpaqueAlpha ? 256 : 128;
                    int maxEdge = Math.Max(minEdge, Math.Min(512, Math.Max(desiredW, desiredH)));
                    float srcMax = Math.Max(1, Math.Max(t.SourceImage.Width, t.SourceImage.Height));
                    float scale = maxEdge / srcMax;
                    targetW = Math.Max(32, (int)Math.Round(t.SourceImage.Width * scale));
                    targetH = Math.Max(32, (int)Math.Round(t.SourceImage.Height * scale));
                }

                var img = t.SourceImage.ResizeBilinear(targetW, targetH);
                if (t.ForceOpaqueAlpha) img = img.WithOpaqueAlpha();

                sized.Add((t, img, targetW, targetH));
                totalAreaNeeded += (long)(targetW + totalPad * 2) * (targetH + totalPad * 2);

                digestParts.Add($"{t.TileId}|{t.SourceSha256}|{targetW}x{targetH}|{(t.ForceOpaqueAlpha ? 1 : 0)}");
            }

            if (totalAreaNeeded > (long)atlasRes * atlasRes)
            {
                throw new AtlasCapacityExceededException(atlasRes, ordered.Count,
                    $"Required area {totalAreaNeeded} px^2 exceeds {atlasRes}x{atlasRes}. Increase AtlasResolution to 4096 or split pack.");
            }

            // Pack largest first (deterministic tie-break by TileId)
            var packOrder = sized
                .OrderByDescending(x => Math.Max(x.W, x.H))
                .ThenByDescending(x => x.W * x.H)
                .ThenBy(x => x.Input.TileId, StringComparer.Ordinal)
                .ToList();

            var freeRects = new List<(int X, int Y, int W, int H)> { (0, 0, atlasRes, atlasRes) };
            var atlasPixels = new byte[atlasRes * atlasRes * 4];
            var normalAtlasPixels = new byte[atlasRes * atlasRes * 4];
            NormalMapGenerator.FillNeutral(normalAtlasPixels);
            var uvRects = new Dictionary<string, NormalizedRect>(StringComparer.Ordinal);

            foreach (var item in packOrder)
            {
                int boxW = item.W + totalPad * 2;
                int boxH = item.H + totalPad * 2;

                int bestIdx = -1;
                int bestShortSide = int.MaxValue;
                int bestLongSide = int.MaxValue;

                for (int i = 0; i < freeRects.Count; i++)
                {
                    var fr = freeRects[i];
                    if (fr.W >= boxW && fr.H >= boxH)
                    {
                        int leftX = fr.W - boxW;
                        int leftY = fr.H - boxH;
                        int shortSide = Math.Min(leftX, leftY);
                        int longSide = Math.Max(leftX, leftY);
                        if (shortSide < bestShortSide || (shortSide == bestShortSide && longSide < bestLongSide))
                        {
                            bestShortSide = shortSide;
                            bestLongSide = longSide;
                            bestIdx = i;
                        }
                    }
                }

                if (bestIdx < 0)
                {
                    throw new AtlasCapacityExceededException(atlasRes, ordered.Count,
                        $"Failed to place tile '{item.Input.TileId}' ({boxW}x{boxH}). Increase AtlasResolution or split pack.");
                }

                var placed = freeRects[bestIdx];
                int px = placed.X + totalPad;
                int py = placed.Y + totalPad;

                // Split overlapping free rects (MaxRects)
                SplitFreeRects(freeRects, placed.X, placed.Y, boxW, boxH);

                // Blit albedo image into atlas at (px, py)
                BlitWithBoundedDilation(atlasPixels, atlasRes, item.Resized, px, py, dilationPx, item.Input.ForceOpaqueAlpha);

                // Synthesize pixel-aligned tangent-space normal tile ($0 cost) and blit into normal atlas at exact same (px, py)
                var normalTile = NormalMapGenerator.GenerateTileNormalMap(
                    item.Resized,
                    packSpec.NormalMapStrength,
                    isOpaqueTile: item.Input.ForceOpaqueAlpha,
                    isSwatch: item.Input.IsSwatch);
                BlitWithBoundedDilation(normalAtlasPixels, atlasRes, normalTile, px, py, dilationPx, opaqueTile: true);

                // Convert top-down pixel rect (px, py, W, H) to Unity bottom-left normalized UV rect
                float u0 = px / (float)atlasRes;
                float uW = item.W / (float)atlasRes;
                float vBottom = 1f - (py + item.H) / (float)atlasRes;
                float vH = item.H / (float)atlasRes;
                uvRects[item.Input.TileId] = new NormalizedRect(u0, vBottom, uW, vH);
            }

            return new AtlasPackResult
            {
                AtlasBaseMap = new RgbaImage(atlasRes, atlasRes, atlasPixels),
                AtlasNormalMap = new RgbaImage(atlasRes, atlasRes, normalAtlasPixels),
                AtlasInputDigest = DigestUtility.Sha256String(string.Join("\n", digestParts)),
                TileUvRects = uvRects
            };
        }

        public static void RemapMeshUv0(RawMesh mesh, IReadOnlyDictionary<string, NormalizedRect> tileUvRects)
        {
            for (int i = 0; i < mesh.Uv0.Count; i++)
            {
                string tileId = mesh.VertexTileIds[i];
                if (!tileUvRects.TryGetValue(tileId, out var rect))
                    throw new KeyNotFoundException($"Atlas missing UV rect for tile '{tileId}'.");

                var uv = mesh.Uv0[i];
                float cu = Math.Max(0f, Math.Min(1f, uv.X));
                float cv = Math.Max(0f, Math.Min(1f, uv.Y));
                mesh.Uv0[i] = new Vector2(rect.X + cu * rect.Width, rect.Y + cv * rect.Height);
            }
        }

        private static void SplitFreeRects(List<(int X, int Y, int W, int H)> free, int x, int y, int w, int h)
        {
            int x2 = x + w, y2 = y + h;
            for (int i = free.Count - 1; i >= 0; i--)
            {
                var r = free[i];
                int rx2 = r.X + r.W, ry2 = r.Y + r.H;
                if (x >= rx2 || x2 <= r.X || y >= ry2 || y2 <= r.Y) continue;

                free.RemoveAt(i);
                if (y > r.Y) free.Add((r.X, r.Y, r.W, y - r.Y));
                if (y2 < ry2) free.Add((r.X, y2, r.W, ry2 - y2));
                if (x > r.X) free.Add((r.X, r.Y, x - r.X, r.H));
                if (x2 < rx2) free.Add((x2, r.Y, rx2 - x2, r.H));
            }

            // Prune contained rects
            for (int i = free.Count - 1; i >= 0; i--)
            {
                var a = free[i];
                for (int j = 0; j < free.Count; j++)
                {
                    if (i == j) continue;
                    var b = free[j];
                    if (a.X >= b.X && a.Y >= b.Y && a.X + a.W <= b.X + b.W && a.Y + a.H <= b.Y + b.H)
                    {
                        free.RemoveAt(i);
                        break;
                    }
                }
            }
        }

        private static void BlitWithBoundedDilation(byte[] atlas, int atlasRes, RgbaImage src, int dstX, int dstY, int dilationPx, bool opaqueTile)
        {
            int padW = src.Width + dilationPx * 2;
            int padH = src.Height + dilationPx * 2;
            var buf = new byte[padW * padH * 4];

            // Copy center pixels
            for (int y = 0; y < src.Height; y++)
            {
                Buffer.BlockCopy(src.Pixels, y * src.Width * 4, buf, ((y + dilationPx) * padW + dilationPx) * 4, src.Width * 4);
            }

            // Edge extrusion for opaque tiles (prevents mipmap dark seam at 3D UV borders)
            if (opaqueTile)
            {
                for (int y = 0; y < padH; y++)
                {
                    int sy = Math.Max(0, Math.Min(src.Height - 1, y - dilationPx));
                    for (int x = 0; x < padW; x++)
                    {
                        int sx = Math.Max(0, Math.Min(src.Width - 1, x - dilationPx));
                        int si = (sy * src.Width + sx) * 4;
                        int di = (y * padW + x) * 4;
                        buf[di] = src.Pixels[si];
                        buf[di + 1] = src.Pixels[si + 1];
                        buf[di + 2] = src.Pixels[si + 2];
                        buf[di + 3] = 255;
                    }
                }
            }
            else
            {
                // Color bleeding (RGB dilation only, keep Alpha=0 outside silhouette) for transparent cutouts
                var next = new byte[buf.Length];
                for (int iter = 0; iter < dilationPx; iter++)
                {
                    Buffer.BlockCopy(buf, 0, next, 0, buf.Length);
                    for (int y = 0; y < padH; y++)
                    for (int x = 0; x < padW; x++)
                    {
                        int idx = (y * padW + x) * 4;
                        if (buf[idx + 3] > 10) continue;

                        int sr = 0, sg = 0, sb = 0, cnt = 0;
                        for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = x + dx, ny = y + dy;
                            if (nx < 0 || ny < 0 || nx >= padW || ny >= padH) continue;
                            int nidx = (ny * padW + nx) * 4;
                            if (buf[nidx + 3] > 10 || (buf[nidx] | buf[nidx + 1] | buf[nidx + 2]) != 0)
                            {
                                sr += buf[nidx]; sg += buf[nidx + 1]; sb += buf[nidx + 2]; cnt++;
                            }
                        }
                        if (cnt > 0)
                        {
                            next[idx] = (byte)(sr / cnt);
                            next[idx + 1] = (byte)(sg / cnt);
                            next[idx + 2] = (byte)(sb / cnt);
                            // Keep Alpha = 0 so cutout stays crisp while bilinear filtering reads clean leaf RGB
                            next[idx + 3] = 0;
                        }
                    }
                    Buffer.BlockCopy(next, 0, buf, 0, buf.Length);
                }
            }

            // Blit bounded padded buffer into atlas (strictly never writes into outer 4px gutter)
            int startX = dstX - dilationPx;
            int startY = dstY - dilationPx;
            for (int y = 0; y < padH; y++)
            {
                Buffer.BlockCopy(buf, y * padW * 4, atlas, ((startY + y) * atlasRes + startX) * 4, padW * 4);
            }
        }
    }
}
