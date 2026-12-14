using System;
using TripoFoliage.Core.IO;
using UnityEngine;

namespace TripoFoliage.Editor.UnityAdapters
{
    /// <summary>
    /// Unity-native IImageCodec using Texture2D + ImageConversion (zero external DLL needed inside Unity Editor).
    /// Handles top-down (Core RgbaImage) <-> bottom-up (Unity Texture2D) row inversion cleanly.
    /// </summary>
    public sealed class UnityImageCodec : IImageCodec
    {
        public RgbaImage DecodeRgba(byte[] encodedBytes)
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false, linear: false);
            try
            {
                if (!tex.LoadImage(encodedBytes, markNonReadable: false))
                    throw new InvalidOperationException("Unity Texture2D.LoadImage failed to decode image bytes.");

                int w = tex.width;
                int h = tex.height;
                // GetPixels32 always normalizes RGB24 (JPEG), RGBA32 (PNG), ARGB32, etc. into standard RGBA8 Color32[]
                var pixels32 = tex.GetPixels32();
                var topDown = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                {
                    int srcRow = (h - 1 - y) * w;
                    int dstRow = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        var c = pixels32[srcRow + x];
                        int o = dstRow + x * 4;
                        topDown[o] = c.r;
                        topDown[o + 1] = c.g;
                        topDown[o + 2] = c.b;
                        topDown[o + 3] = c.a;
                    }
                }
                return new RgbaImage(w, h, topDown);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(tex);
            }
        }

        public byte[] EncodePng(RgbaImage image)
        {
            var tex = new Texture2D(image.Width, image.Height, TextureFormat.RGBA32, mipChain: false, linear: false);
            try
            {
                var bottomUp = FlipVertical(image.Pixels, image.Width, image.Height);
                tex.LoadRawTextureData(bottomUp);
                tex.Apply(updateMipmaps: false, makeNoLongerReadable: false);
                return tex.EncodeToPNG();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(tex);
            }
        }

        private static byte[] FlipVertical(byte[] src, int w, int h)
        {
            int stride = w * 4;
            var dst = new byte[src.Length];
            for (int y = 0; y < h; y++)
            {
                Buffer.BlockCopy(src, y * stride, dst, (h - 1 - y) * stride, stride);
            }
            return dst;
        }
    }
}
