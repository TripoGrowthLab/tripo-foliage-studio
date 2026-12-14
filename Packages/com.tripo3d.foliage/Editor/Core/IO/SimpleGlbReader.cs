using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Newtonsoft.Json.Linq;

namespace TripoFoliage.Core.IO
{
    /// <summary>
    /// Zero-transitive-dependency pure C# glTF 2.0 binary (.glb) reader for Unity UPM & Headless Core.
    /// Verified subset:
    /// - Uncompressed triangle primitives (mode 4 or omitted)
    /// - Rejects unsupported extensionsRequired (Draco, Meshopt, KTX2, etc.)
    /// - Recursively bakes node transforms (matrix or TRS), handles negative determinant winding + inverse-transpose normals
    /// - Converts glTF right-handed (+Y up, +Z toward viewer) -> Unity left-handed (x = -x, nx = -nx, flip winding)
    /// - Flips TEXCOORD_0 V axis (v = 1 - v) for Unity bottom-left textures
    /// - Extracts embedded primary baseColorTexture via IImageCodec
    /// Cross-checked against SharpGLTF.Core oracle in xUnit tests.
    /// </summary>
    public sealed class SimpleGlbReader : IGltfReader
    {
        private const uint GlbMagic = 0x46546C67; // "glTF"
        private const uint ChunkJson = 0x4E4F534A; // "JSON"
        private const uint ChunkBin = 0x004E4942;  // "BIN\0"

        public GlbReadResult ReadGlb(byte[] glbBytes, IImageCodec imageCodec, string tileId)
        {
            if (glbBytes == null || glbBytes.Length < 20)
                throw new InvalidDataException("Invalid GLB file: too short.");
            if (imageCodec == null) throw new ArgumentNullException(nameof(imageCodec));

            using var ms = new MemoryStream(glbBytes);
            using var br = new BinaryReader(ms);

            uint magic = br.ReadUInt32();
            uint version = br.ReadUInt32();
            uint totalLength = br.ReadUInt32();
            if (magic != GlbMagic || version != 2 || totalLength > glbBytes.Length)
                throw new InvalidDataException($"Invalid GLB header (magic=0x{magic:X8}, version={version}).");

            string? jsonText = null;
            byte[]? binChunk = null;

            while (ms.Position + 8 <= totalLength)
            {
                uint chunkLen = br.ReadUInt32();
                uint chunkType = br.ReadUInt32();
                if (ms.Position + chunkLen > totalLength)
                    throw new InvalidDataException("GLB chunk exceeds file length.");

                byte[] chunkData = br.ReadBytes((int)chunkLen);
                if (chunkType == ChunkJson)
                    jsonText = Encoding.UTF8.GetString(chunkData).TrimEnd('\0', ' ');
                else if (chunkType == ChunkBin)
                    binChunk = chunkData;
            }

            if (string.IsNullOrEmpty(jsonText))
                throw new InvalidDataException("GLB missing JSON chunk.");

            var root = JObject.Parse(jsonText!);
            var reqExts = root["extensionsRequired"]?.ToObject<List<string>>() ?? new List<string>();
            foreach (var ext in reqExts)
            {
                throw new UnsupportedGltfExtensionException(ext);
            }

            var usedExts = root["extensionsUsed"]?.ToObject<List<string>>() ?? new List<string>();
            var bufferViews = (root["bufferViews"] as JArray) ?? new JArray();
            var accessors = (root["accessors"] as JArray) ?? new JArray();
            var meshes = (root["meshes"] as JArray) ?? new JArray();
            var nodes = (root["nodes"] as JArray) ?? new JArray();
            var scenes = (root["scenes"] as JArray) ?? new JArray();

            var outMesh = new RawMesh { Name = tileId };

            // Determine root nodes to traverse
            var rootNodeIndices = new List<int>();
            int defaultScene = root["scene"]?.Value<int>() ?? 0;
            if (scenes.Count > defaultScene && scenes[defaultScene]["nodes"] is JArray sceneNodes)
            {
                foreach (var n in sceneNodes) rootNodeIndices.Add(n.Value<int>());
            }
            else
            {
                for (int i = 0; i < nodes.Count; i++) rootNodeIndices.Add(i);
            }

            void VisitNode(int nodeIdx, Matrix4x4 parentWorld)
            {
                var nodeObj = (JObject)nodes[nodeIdx];
                var local = ReadNodeMatrix(nodeObj);
                // System.Numerics uses row-vector convention: local * parentWorld
                var world = local * parentWorld;

                if (nodeObj["mesh"] != null)
                {
                    int meshIdx = nodeObj["mesh"]!.Value<int>();
                    AppendMeshPrimitives((JObject)meshes[meshIdx], world, accessors, bufferViews, binChunk, outMesh, tileId);
                }

                if (nodeObj["children"] is JArray children)
                {
                    foreach (var ch in children) VisitNode(ch.Value<int>(), world);
                }
            }

            foreach (int rIdx in rootNodeIndices)
                VisitNode(rIdx, Matrix4x4.Identity);

            if (outMesh.Normals.Count != outMesh.Positions.Count)
                outMesh.RecalculateNormals();
            outMesh.RecomputeBounds();

            RgbaImage? baseColor = ExtractPrimaryBaseColor(root, bufferViews, binChunk, imageCodec);

            return new GlbReadResult
            {
                Mesh = outMesh,
                BaseColorTexture = baseColor,
                ExtensionsUsed = usedExts
            };
        }

        private static Matrix4x4 ReadNodeMatrix(JObject node)
        {
            if (node["matrix"] is JArray m && m.Count == 16)
            {
                // glTF stores column-major 4x4; transpose into System.Numerics row-major Matrix4x4
                return new Matrix4x4(
                    m[0].Value<float>(), m[1].Value<float>(), m[2].Value<float>(), m[3].Value<float>(),
                    m[4].Value<float>(), m[5].Value<float>(), m[6].Value<float>(), m[7].Value<float>(),
                    m[8].Value<float>(), m[9].Value<float>(), m[10].Value<float>(), m[11].Value<float>(),
                    m[12].Value<float>(), m[13].Value<float>(), m[14].Value<float>(), m[15].Value<float>());
            }

            var s = Vector3.One;
            var r = Quaternion.Identity;
            var t = Vector3.Zero;

            if (node["scale"] is JArray sa && sa.Count == 3)
                s = new Vector3(sa[0].Value<float>(), sa[1].Value<float>(), sa[2].Value<float>());
            if (node["rotation"] is JArray ra && ra.Count == 4)
                r = new Quaternion(ra[0].Value<float>(), ra[1].Value<float>(), ra[2].Value<float>(), ra[3].Value<float>());
            if (node["translation"] is JArray ta && ta.Count == 3)
                t = new Vector3(ta[0].Value<float>(), ta[1].Value<float>(), ta[2].Value<float>());

            return Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(r) * Matrix4x4.CreateTranslation(t);
        }

        private static void AppendMeshPrimitives(
            JObject meshObj,
            Matrix4x4 world,
            JArray accessors,
            JArray bufferViews,
            byte[]? bin,
            RawMesh dst,
            string tileId)
        {
            if (bin == null) throw new InvalidDataException("GLB missing BIN chunk.");
            var primitives = meshObj["primitives"] as JArray;
            if (primitives == null) return;

            bool negativeScale = world.GetDeterminant() < 0f;
            Matrix4x4.Invert(world, out var invWorld);
            var normalMat = Matrix4x4.Transpose(invWorld);

            foreach (JObject prim in primitives)
            {
                int mode = prim["mode"]?.Value<int>() ?? 4;
                if (mode != 4)
                    throw new InvalidDataException($"Unsupported glTF primitive mode {mode} (only TRIANGLES=4 supported).");

                var attrs = prim["attributes"] as JObject;
                if (attrs == null || attrs["POSITION"] == null) continue;

                var pos = ReadVec3Accessor(accessors, bufferViews, bin, attrs["POSITION"]!.Value<int>());
                Vector3[]? norm = attrs["NORMAL"] != null ? ReadVec3Accessor(accessors, bufferViews, bin, attrs["NORMAL"]!.Value<int>()) : null;
                Vector2[]? uv0 = attrs["TEXCOORD_0"] != null ? ReadVec2Accessor(accessors, bufferViews, bin, attrs["TEXCOORD_0"]!.Value<int>()) : null;

                int baseVert = dst.Positions.Count;
                for (int i = 0; i < pos.Length; i++)
                {
                    var wp = Vector3.Transform(pos[i], world);
                    // glTF RH -> Unity LH: negate X
                    dst.Positions.Add(new Vector3(-wp.X, wp.Y, wp.Z));

                    if (norm != null)
                    {
                        var wn = Vector3.TransformNormal(norm[i], normalMat);
                        var ln = new Vector3(-wn.X, wn.Y, wn.Z);
                        float len = ln.Length();
                        dst.Normals.Add(len > 1e-8f ? ln / len : Vector3.UnitY);
                    }
                    else
                    {
                        dst.Normals.Add(Vector3.UnitY);
                    }

                    if (uv0 != null)
                        dst.Uv0.Add(new Vector2(uv0[i].X, 1f - uv0[i].Y)); // V-flip
                    else
                        dst.Uv0.Add(Vector2.Zero);

                    dst.Uv1.Add(Vector2.Zero);
                    dst.Colors.Add(new Color32Data(255, 0, 0, 255));
                    dst.VertexTileIds.Add(tileId);
                }

                int[] indices;
                if (prim["indices"] != null)
                {
                    indices = ReadIndexAccessor(accessors, bufferViews, bin, prim["indices"]!.Value<int>());
                }
                else
                {
                    indices = Enumerable.Range(0, pos.Length).ToArray();
                }

                // RH -> LH flips winding once; negativeScale flips winding again (XOR!)
                bool flipWinding = !negativeScale;
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    int a = baseVert + indices[i];
                    int b = baseVert + indices[i + 1];
                    int c = baseVert + indices[i + 2];
                    if (flipWinding)
                    {
                        dst.Indices.Add(a);
                        dst.Indices.Add(c);
                        dst.Indices.Add(b);
                    }
                    else
                    {
                        dst.Indices.Add(a);
                        dst.Indices.Add(b);
                        dst.Indices.Add(c);
                    }
                }
            }
        }

        private static (int Offset, int Stride, int Count, int ComponentType) GetAccessorLayout(JArray accessors, JArray bufferViews, int accIdx, int defaultElementBytes)
        {
            var acc = (JObject)accessors[accIdx];
            int bvIdx = acc["bufferView"]!.Value<int>();
            var bv = (JObject)bufferViews[bvIdx];
            int bvOffset = bv["byteOffset"]?.Value<int>() ?? 0;
            int accOffset = acc["byteOffset"]?.Value<int>() ?? 0;
            int stride = bv["byteStride"]?.Value<int>() ?? defaultElementBytes;
            int count = acc["count"]!.Value<int>();
            int compType = acc["componentType"]!.Value<int>();
            return (bvOffset + accOffset, stride, count, compType);
        }

        private static Vector3[] ReadVec3Accessor(JArray accessors, JArray bufferViews, byte[] bin, int accIdx)
        {
            var (offset, stride, count, compType) = GetAccessorLayout(accessors, bufferViews, accIdx, 12);
            if (compType != 5126) throw new InvalidDataException($"Expected FLOAT (5126) for VEC3 accessor, got {compType}.");
            var arr = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                int o = offset + i * stride;
                arr[i] = new Vector3(
                    BitConverter.ToSingle(bin, o),
                    BitConverter.ToSingle(bin, o + 4),
                    BitConverter.ToSingle(bin, o + 8));
            }
            return arr;
        }

        private static Vector2[] ReadVec2Accessor(JArray accessors, JArray bufferViews, byte[] bin, int accIdx)
        {
            var (offset, stride, count, compType) = GetAccessorLayout(accessors, bufferViews, accIdx, 8);
            if (compType != 5126) throw new InvalidDataException($"Expected FLOAT (5126) for VEC2 accessor, got {compType}.");
            var arr = new Vector2[count];
            for (int i = 0; i < count; i++)
            {
                int o = offset + i * stride;
                arr[i] = new Vector2(
                    BitConverter.ToSingle(bin, o),
                    BitConverter.ToSingle(bin, o + 4));
            }
            return arr;
        }

        private static int[] ReadIndexAccessor(JArray accessors, JArray bufferViews, byte[] bin, int accIdx)
        {
            var acc = (JObject)accessors[accIdx];
            int compType = acc["componentType"]!.Value<int>();
            int elemSize = compType == 5121 ? 1 : compType == 5123 ? 2 : compType == 5125 ? 4 : throw new InvalidDataException($"Unsupported index componentType {compType}.");
            var (offset, stride, count, _) = GetAccessorLayout(accessors, bufferViews, accIdx, elemSize);

            var arr = new int[count];
            for (int i = 0; i < count; i++)
            {
                int o = offset + i * stride;
                arr[i] = compType switch
                {
                    5121 => bin[o],
                    5123 => BitConverter.ToUInt16(bin, o),
                    5125 => (int)BitConverter.ToUInt32(bin, o),
                    _ => 0
                };
            }
            return arr;
        }

        private static RgbaImage? ExtractPrimaryBaseColor(JObject root, JArray bufferViews, byte[]? bin, IImageCodec codec)
        {
            var images = root["images"] as JArray;
            if (images == null || images.Count == 0 || bin == null) return null;

            int imageIndex = 0;
            if (root["materials"] is JArray mats && mats.Count > 0 &&
                mats[0]["pbrMetallicRoughness"]?["baseColorTexture"]?["index"] != null &&
                root["textures"] is JArray textures)
            {
                int texIdx = mats[0]["pbrMetallicRoughness"]!["baseColorTexture"]!["index"]!.Value<int>();
                if (texIdx >= 0 && texIdx < textures.Count && textures[texIdx]["source"] != null)
                    imageIndex = textures[texIdx]["source"]!.Value<int>();
            }

            if (imageIndex < 0 || imageIndex >= images.Count) return null;
            var imgObj = (JObject)images[imageIndex];
            if (imgObj["bufferView"] == null) return null;

            int bvIdx = imgObj["bufferView"]!.Value<int>();
            var bv = (JObject)bufferViews[bvIdx];
            int offset = bv["byteOffset"]?.Value<int>() ?? 0;
            int length = bv["byteLength"]!.Value<int>();
            var raw = new byte[length];
            Buffer.BlockCopy(bin, offset, raw, 0, length);
            return codec.DecodeRgba(raw);
        }
    }
}
