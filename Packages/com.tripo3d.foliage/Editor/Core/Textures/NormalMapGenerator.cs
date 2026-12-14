using System;
using TripoFoliage.Core.IO;

namespace TripoFoliage.Core.Textures
{
    /// <summary>
    /// Zero-cost ($0) pure-C# botanical tangent-space Normal Map generator.
    /// Converts albedo leaf/petal tiles into OpenGL/Unity tangent-space normal maps (+X right, +Y up in UV space)
    /// using an alpha-aware 3x3 Scharr luminance gradient plus subtle inward silhouette edge beveling
    /// so leaf veins and petal edges catch crisp directional lighting without alpha-border artifacts.
    /// </summary>
    public static class NormalMapGenerator
    {
        public const byte NeutralR = 128;
        public const byte NeutralG = 128;
        public const byte NeutralB = 255;

        public static RgbaImage GenerateTileNormalMap(
            RgbaImage tile,
            float strength = 1.6f,
            bool isOpaqueTile = false,
            bool isSwatch = false)
        {
            int w = tile.Width;
            int h = tile.Height;
            var outPixels = new byte[w * h * 4];

            if (isSwatch || strength <= 0.001f || w < 3 || h < 3)
            {
                FillNeutral(outPixels);
                return new RgbaImage(w, h, outPixels);
            }

            // 1. Extract luminance height and validity mask
            var height = new float[w * h];
            var valid = new bool[w * h];

            for (int i = 0; i < w * h; i++)
            {
                int p = i * 4;
                bool ok = isOpaqueTile || tile.Pixels[p + 3] > 24;
                valid[i] = ok;
                if (ok)
                {
                    float r = tile.Pixels[p] / 255f;
                    float g = tile.Pixels[p + 1] / 255f;
                    float b = tile.Pixels[p + 2] / 255f;
                    // Rec.601 luminance captures leaf midribs, petal veins, and painted tonal relief cleanly
                    height[i] = 0.299f * r + 0.587f * g + 0.114f * b;
                }
            }

            // 2. Gentle 1-pass 3x3 box blur on height to suppress JPEG/PNG micro-noise while preserving botanical veins
            var smoothH = new float[w * h];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int idx = y * w + x;
                    if (!valid[idx]) continue;

                    float sum = 0f;
                    float wSum = 0f;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = Math.Max(0, Math.Min(h - 1, y + dy));
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = Math.Max(0, Math.Min(w - 1, x + dx));
                            int nidx = ny * w + nx;
                            if (!valid[nidx]) continue;
                            float wt = (dx == 0 && dy == 0) ? 4f : (dx == 0 || dy == 0) ? 2f : 1f;
                            sum += height[nidx] * wt;
                            wSum += wt;
                        }
                    }
                    smoothH[idx] = wSum > 0f ? sum / wSum : height[idx];
                }
            }

            // 3. For cutout leaves/petals, add a subtle 4px inward botanical edge cushion so rims catch sunlight smoothly
            if (!isOpaqueTile)
            {
                var dist = new byte[w * h];
                for (int i = 0; i < w * h; i++) dist[i] = valid[i] ? (byte)5 : (byte)0;

                // Two-pass Manhattan distance transform clamped to [0..5]
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int idx = y * w + x;
                    if (!valid[idx]) continue;
                    byte d = dist[idx];
                    if (x > 0 && dist[idx - 1] + 1 < d) d = (byte)(dist[idx - 1] + 1);
                    if (y > 0 && dist[idx - w] + 1 < d) d = (byte)(dist[idx - w] + 1);
                    if (x == 0 || y == 0) d = 1;
                    dist[idx] = d;
                }
                for (int y = h - 1; y >= 0; y--)
                for (int x = w - 1; x >= 0; x--)
                {
                    int idx = y * w + x;
                    if (!valid[idx]) continue;
                    byte d = dist[idx];
                    if (x + 1 < w && dist[idx + 1] + 1 < d) d = (byte)(dist[idx + 1] + 1);
                    if (y + 1 < h && dist[idx + w] + 1 < d) d = (byte)(dist[idx + w] + 1);
                    if (x == w - 1 || y == h - 1) d = 1;
                    dist[idx] = d;

                    float edgeFactor = Math.Min(1f, d / 4f);
                    // Subtle convex cushion near silhouette edges (0.0 -> 0.10)
                    smoothH[idx] += (1f - (1f - edgeFactor) * (1f - edgeFactor)) * 0.10f;
                }
            }

            // 4. Alpha-clamped 3x3 Scharr gradient -> OpenGL/Unity tangent-space normal
            // Top-down image row y increases downward (= -V), so:
            //   dH/dU = gx,  dH/dV = -gy  =>  n = normalize(-dH/dU, -dH/dV, 1) = normalize(-gx, +gy, 1)
            float scale = strength * 0.125f; // Scharr kernel weight sum per side is 16 (3+10+3), scale calibrated for crisp subtle veins
            for (int y = 0; y < h; y++)
            {
                int ym = Math.Max(0, y - 1);
                int yp = Math.Min(h - 1, y + 1);

                for (int x = 0; x < w; x++)
                {
                    int idx = y * w + x;
                    int outIdx = idx * 4;
                    if (!valid[idx])
                    {
                        outPixels[outIdx] = NeutralR;
                        outPixels[outIdx + 1] = NeutralG;
                        outPixels[outIdx + 2] = NeutralB;
                        outPixels[outIdx + 3] = 255;
                        continue;
                    }

                    int xm = Math.Max(0, x - 1);
                    int xp = Math.Min(w - 1, x + 1);
                    float hc = smoothH[idx];

                    float Sample(int sx, int sy)
                    {
                        int si = sy * w + sx;
                        return valid[si] ? smoothH[si] : hc;
                    }

                    float tl = Sample(xm, ym), tc = Sample(x, ym), tr = Sample(xp, ym);
                    float ml = Sample(xm, y),                      mr = Sample(xp, y);
                    float bl = Sample(xm, yp), bc = Sample(x, yp), br = Sample(xp, yp);

                    float gx = (3f * tr + 10f * mr + 3f * br) - (3f * tl + 10f * ml + 3f * bl);
                    float gy = (3f * bl + 10f * bc + 3f * br) - (3f * tl + 10f * tc + 3f * tr);

                    float nx = -gx * scale;
                    float ny = gy * scale;
                    float nz = 1.0f;
                    float invLen = 1.0f / MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                    nx *= invLen;
                    ny *= invLen;
                    nz *= invLen;

                    outPixels[outIdx] = ToByte(nx * 0.5f + 0.5f);
                    outPixels[outIdx + 1] = ToByte(ny * 0.5f + 0.5f);
                    outPixels[outIdx + 2] = ToByte(nz * 0.5f + 0.5f);
                    outPixels[outIdx + 3] = 255;
                }
            }

            // 5. Dilate valid leaf normals 4px outward into transparent pixels so bilinear filtering at cutout edges
            //    never blends toward flat background if the leaf has slight bevel
            if (!isOpaqueTile)
            {
                var next = new byte[outPixels.Length];
                var mask = (bool[])valid.Clone();
                var nextMask = new bool[valid.Length];
                for (int iter = 0; iter < 4; iter++)
                {
                    Buffer.BlockCopy(outPixels, 0, next, 0, outPixels.Length);
                    Array.Copy(mask, nextMask, mask.Length);
                    for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int idx = y * w + x;
                        if (mask[idx]) continue;

                        int sr = 0, sg = 0, sb = 0, cnt = 0;
                        for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = x + dx, ny = y + dy;
                            if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                            int ni = ny * w + nx;
                            if (!mask[ni]) continue;
                            int np = ni * 4;
                            sr += outPixels[np]; sg += outPixels[np + 1]; sb += outPixels[np + 2]; cnt++;
                        }
                        if (cnt > 0)
                        {
                            int p = idx * 4;
                            next[p] = (byte)(sr / cnt);
                            next[p + 1] = (byte)(sg / cnt);
                            next[p + 2] = (byte)(sb / cnt);
                            next[p + 3] = 255;
                            nextMask[idx] = true;
                        }
                    }
                    Buffer.BlockCopy(next, 0, outPixels, 0, outPixels.Length);
                    Array.Copy(nextMask, mask, mask.Length);
                }
            }

            return new RgbaImage(w, h, outPixels);
        }

        public static void FillNeutral(byte[] rgba)
        {
            for (int i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = NeutralR;
                rgba[i + 1] = NeutralG;
                rgba[i + 2] = NeutralB;
                rgba[i + 3] = 255;
            }
        }

        private static byte ToByte(float v) => (byte)Math.Max(0, Math.Min(255, (int)Math.Round(v * 255f)));
    }
}
