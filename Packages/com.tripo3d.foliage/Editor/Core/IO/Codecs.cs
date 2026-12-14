using System;
using System.Collections.Generic;
using System.Numerics;
using TripoFoliage.Core.Domain;

namespace TripoFoliage.Core.IO
{
    public sealed class RgbaImage
    {
        public int Width { get; }
        public int Height { get; }
        /// <summary>Top-down row-major RGBA8 bytes (length = Width * Height * 4).</summary>
        public byte[] Pixels { get; }

        public RgbaImage(int width, int height, byte[] pixels)
        {
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (pixels == null || pixels.Length != width * height * 4)
                throw new ArgumentException($"Expected {width * height * 4} RGBA bytes.", nameof(pixels));
            Width = width;
            Height = height;
            Pixels = pixels;
        }

        public RgbaImage Crop(int x, int y, int w, int h)
        {
            x = Math.Max(0, Math.Min(Width - 1, x));
            y = Math.Max(0, Math.Min(Height - 1, y));
            w = Math.Max(1, Math.Min(Width - x, w));
            h = Math.Max(1, Math.Min(Height - y, h));

            var dst = new byte[w * h * 4];
            for (int row = 0; row < h; row++)
            {
                Buffer.BlockCopy(Pixels, ((y + row) * Width + x) * 4, dst, row * w * 4, w * 4);
            }
            return new RgbaImage(w, h, dst);
        }

        public RgbaImage CropNormalized(NormalizedRect rect)
        {
            int x = (int)Math.Floor(rect.X * Width);
            int y = (int)Math.Floor(rect.Y * Height);
            int w = (int)Math.Ceiling(rect.Width * Width);
            int h = (int)Math.Ceiling(rect.Height * Height);
            return Crop(x, y, w, h);
        }

        public RgbaImage ResizeBilinear(int targetW, int targetH)
        {
            targetW = Math.Max(1, targetW);
            targetH = Math.Max(1, targetH);
            if (targetW == Width && targetH == Height)
                return new RgbaImage(Width, Height, (byte[])Pixels.Clone());

            var dst = new byte[targetW * targetH * 4];
            float scaleX = (float)Width / targetW;
            float scaleY = (float)Height / targetH;

            for (int y = 0; y < targetH; y++)
            {
                float sy = (y + 0.5f) * scaleY - 0.5f;
                int y0 = Math.Max(0, Math.Min(Height - 1, (int)Math.Floor(sy)));
                int y1 = Math.Max(0, Math.Min(Height - 1, y0 + 1));
                float fy = Math.Max(0f, Math.Min(1f, sy - y0));

                for (int x = 0; x < targetW; x++)
                {
                    float sx = (x + 0.5f) * scaleX - 0.5f;
                    int x0 = Math.Max(0, Math.Min(Width - 1, (int)Math.Floor(sx)));
                    int x1 = Math.Max(0, Math.Min(Width - 1, x0 + 1));
                    float fx = Math.Max(0f, Math.Min(1f, sx - x0));

                    int i00 = (y0 * Width + x0) * 4;
                    int i10 = (y0 * Width + x1) * 4;
                    int i01 = (y1 * Width + x0) * 4;
                    int i11 = (y1 * Width + x1) * 4;
                    int o = (y * targetW + x) * 4;

                    for (int c = 0; c < 4; c++)
                    {
                        float top = Pixels[i00 + c] * (1f - fx) + Pixels[i10 + c] * fx;
                        float bot = Pixels[i01 + c] * (1f - fx) + Pixels[i11 + c] * fx;
                        dst[o + c] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(top * (1f - fy) + bot * fy)));
                    }
                }
            }
            return new RgbaImage(targetW, targetH, dst);
        }

        public RgbaImage WithOpaqueAlpha()
        {
            var copy = (byte[])Pixels.Clone();
            for (int i = 3; i < copy.Length; i += 4) copy[i] = 255;
            return new RgbaImage(Width, Height, copy);
        }

        public (byte R, byte G, byte B) SampleAverageOpaqueRgb()
        {
            long sr = 0, sg = 0, sb = 0, cnt = 0;
            for (int i = 0; i < Pixels.Length; i += 4)
            {
                if (Pixels[i + 3] > 180)
                {
                    sr += Pixels[i];
                    sg += Pixels[i + 1];
                    sb += Pixels[i + 2];
                    cnt++;
                }
            }
            if (cnt == 0) return (88, 134, 52); // Healthy botanical green fallback
            return ((byte)(sr / cnt), (byte)(sg / cnt), (byte)(sb / cnt));
        }

        public static RgbaImage CreateSolid(int width, int height, byte r, byte g, byte b, byte a = 255)
        {
            var px = new byte[width * height * 4];
            for (int i = 0; i < px.Length; i += 4)
            {
                px[i] = r; px[i + 1] = g; px[i + 2] = b; px[i + 3] = a;
            }
            return new RgbaImage(width, height, px);
        }
    }

    public struct Color32Data
    {
        public byte R;
        public byte G;
        public byte B;
        public byte A;

        public Color32Data(byte r, byte g, byte b, byte a) { R = r; G = g; B = b; A = a; }

        public static Color32Data FromFloats(float r, float g, float b, float a)
        {
            return new Color32Data(
                (byte)Math.Max(0, Math.Min(255, (int)Math.Round(r * 255f))),
                (byte)Math.Max(0, Math.Min(255, (int)Math.Round(g * 255f))),
                (byte)Math.Max(0, Math.Min(255, (int)Math.Round(b * 255f))),
                (byte)Math.Max(0, Math.Min(255, (int)Math.Round(a * 255f))));
        }
    }

    /// <summary>
    /// Engine-agnostic mesh in Unity left-handed coordinates (+Y up, +Z forward, CW front-face winding).
    /// Uv0: Texture UV in bottom-left Unity convention [0..1].
    /// Uv1: Wind rigging channel (x = rigid anchor height for attached flower head, y = 1 if attached head else 0).
    /// Colors: R = primary wind bend weight (0 at root), G = flutter weight, B = phase offset, A = ground AO.
    /// </summary>
    public sealed class RawMesh
    {
        public string Name { get; set; } = string.Empty;
        public List<Vector3> Positions { get; } = new List<Vector3>();
        public List<Vector3> Normals { get; } = new List<Vector3>();
        public List<Vector4> Tangents { get; } = new List<Vector4>();
        public List<Vector2> Uv0 { get; } = new List<Vector2>();
        public List<Vector2> Uv1 { get; } = new List<Vector2>();
        public List<Color32Data> Colors { get; } = new List<Color32Data>();
        public List<int> Indices { get; } = new List<int>();
        /// <summary>Per-vertex Atlas TileId index so Pack Atlas packer can remap UV0 precisely.</summary>
        public List<string> VertexTileIds { get; } = new List<string>();

        public Vector3 BoundsMin { get; set; }
        public Vector3 BoundsMax { get; set; }

        public int VertexCount => Positions.Count;
        public int TriangleCount => Indices.Count / 3;

        public void RecomputeBounds(float windMarginMeters = 0f)
        {
            if (Positions.Count == 0)
            {
                BoundsMin = BoundsMax = Vector3.Zero;
                return;
            }
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            for (int i = 0; i < Positions.Count; i++)
            {
                min = Vector3.Min(min, Positions[i]);
                max = Vector3.Max(max, Positions[i]);
            }
            var pad = new Vector3(windMarginMeters, windMarginMeters * 0.5f, windMarginMeters);
            BoundsMin = min - pad;
            BoundsMax = max + pad;
        }

        public void RecalculateNormals()
        {
            Normals.Clear();
            for (int i = 0; i < Positions.Count; i++) Normals.Add(Vector3.Zero);

            for (int i = 0; i + 2 < Indices.Count; i += 3)
            {
                int i0 = Indices[i], i1 = Indices[i + 1], i2 = Indices[i + 2];
                // Left-handed CW winding: cross(p1 - p0, p2 - p0) points outward
                var n = Vector3.Cross(Positions[i1] - Positions[i0], Positions[i2] - Positions[i0]);
                Normals[i0] += n;
                Normals[i1] += n;
                Normals[i2] += n;
            }

            for (int i = 0; i < Normals.Count; i++)
            {
                float len = Normals[i].Length();
                Normals[i] = len > 1e-8f ? Normals[i] / len : Vector3.UnitY;
            }
        }

        /// <summary>
        /// Computes Lengyel per-vertex tangent vectors (tx, ty, tz, handedness) aligned with final UV0 space
        /// for Unity URP normal mapping. Guarantees finite orthonormal fallback even on degenerate UV swatches.
        /// </summary>
        public void RecalculateTangents()
        {
            int vCount = Positions.Count;
            Tangents.Clear();
            if (vCount == 0) return;

            var tan1 = new Vector3[vCount];
            var tan2 = new Vector3[vCount];

            for (int i = 0; i + 2 < Indices.Count; i += 3)
            {
                int i0 = Indices[i], i1 = Indices[i + 1], i2 = Indices[i + 2];
                var p0 = Positions[i0];
                var p1 = Positions[i1];
                var p2 = Positions[i2];
                var w0 = Uv0[i0];
                var w1 = Uv0[i1];
                var w2 = Uv0[i2];

                float x1 = p1.X - p0.X, x2 = p2.X - p0.X;
                float y1 = p1.Y - p0.Y, y2 = p2.Y - p0.Y;
                float z1 = p1.Z - p0.Z, z2 = p2.Z - p0.Z;

                float s1 = w1.X - w0.X, s2 = w2.X - w0.X;
                float t1 = w1.Y - w0.Y, t2 = w2.Y - w0.Y;

                float denom = s1 * t2 - s2 * t1;
                if (MathF.Abs(denom) < 1e-8f) continue;

                float r = 1.0f / denom;
                var sdir = new Vector3((t2 * x1 - t1 * x2) * r, (t2 * y1 - t1 * y2) * r, (t2 * z1 - t1 * z2) * r);
                var tdir = new Vector3((s1 * x2 - s2 * x1) * r, (s1 * y2 - s2 * y1) * r, (s1 * z2 - s2 * z1) * r);

                tan1[i0] += sdir; tan1[i1] += sdir; tan1[i2] += sdir;
                tan2[i0] += tdir; tan2[i1] += tdir; tan2[i2] += tdir;
            }

            for (int i = 0; i < vCount; i++)
            {
                var n = i < Normals.Count && Normals[i].LengthSquared() > 1e-8f
                    ? Vector3.Normalize(Normals[i])
                    : Vector3.UnitY;
                var t = tan1[i];
                // Gram-Schmidt orthogonalize
                var ortho = t - n * Vector3.Dot(n, t);
                float len = ortho.Length();
                if (len < 1e-6f)
                {
                    // Orthonormal fallback perpendicular to N (e.g. solid swatch stem)
                    var refAxis = MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
                    ortho = Vector3.Normalize(Vector3.Cross(refAxis, n));
                    Tangents.Add(new Vector4(ortho.X, ortho.Y, ortho.Z, 1f));
                }
                else
                {
                    ortho /= len;
                    float handedness = Vector3.Dot(Vector3.Cross(n, ortho), tan2[i]) < 0f ? -1f : 1f;
                    Tangents.Add(new Vector4(ortho.X, ortho.Y, ortho.Z, handedness));
                }
            }
        }

        public void Append(RawMesh other)
        {
            int baseIdx = Positions.Count;
            Positions.AddRange(other.Positions);
            Normals.AddRange(other.Normals);
            if (other.Tangents.Count == other.Positions.Count)
                Tangents.AddRange(other.Tangents);
            else
                for (int i = 0; i < other.Positions.Count; i++) Tangents.Add(new Vector4(1f, 0f, 0f, 1f));
            Uv0.AddRange(other.Uv0);
            Uv1.AddRange(other.Uv1);
            Colors.AddRange(other.Colors);
            VertexTileIds.AddRange(other.VertexTileIds);
            for (int i = 0; i < other.Indices.Count; i++)
                Indices.Add(baseIdx + other.Indices[i]);
        }

        public RawMesh Clone()
        {
            var copy = new RawMesh { Name = Name, BoundsMin = BoundsMin, BoundsMax = BoundsMax };
            copy.Positions.AddRange(Positions);
            copy.Normals.AddRange(Normals);
            copy.Tangents.AddRange(Tangents);
            copy.Uv0.AddRange(Uv0);
            copy.Uv1.AddRange(Uv1);
            copy.Colors.AddRange(Colors);
            copy.Indices.AddRange(Indices);
            copy.VertexTileIds.AddRange(VertexTileIds);
            return copy;
        }
    }

    public sealed class GlbReadResult
    {
        public RawMesh Mesh { get; set; } = new RawMesh();
        public RgbaImage? BaseColorTexture { get; set; }
        public List<string> ExtensionsUsed { get; set; } = new List<string>();
    }

    public sealed class UnsupportedGltfExtensionException : Exception
    {
        public string ExtensionName { get; }
        public UnsupportedGltfExtensionException(string ext) : base($"Unsupported required glTF extension: '{ext}'.")
        {
            ExtensionName = ext;
        }
    }

    public interface IImageCodec
    {
        RgbaImage DecodeRgba(byte[] encodedBytes);
        byte[] EncodePng(RgbaImage image);
    }

    public interface IGltfReader
    {
        GlbReadResult ReadGlb(byte[] glbBytes, IImageCodec imageCodec, string tileId);
    }
}
