using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TripoFoliage.Core.IO;

namespace TripoFoliage.Core.Geometry
{
    public sealed class SimplifyResult
    {
        public RawMesh Mesh { get; set; } = new RawMesh();
        public int TargetTriangles { get; set; }
        public int ActualTriangles { get; set; }
        public bool StoppedEarlyForSafety { get; set; }
    }

    /// <summary>
    /// Uniformly-normalized edge-collapse simplifier exclusively for Tripo 3D volumetric meshes (e.g. flower heads).
    /// Guards:
    /// - Uniform scale normalization (no aspect distortion)
    /// - Preserves UV seams, open boundaries, and bottom calyx attachment zone
    /// - Rejects any collapse that flips adjacent triangle normals (dot <= 0.15) or creates zero-area triangles
    /// - Allows safe early stop rather than destroying silhouette/topology
    /// </summary>
    public static class MeshLodSimplifier
    {
        public static SimplifyResult SimplifySafe(RawMesh source, int targetTriangles, float protectBottomYRatio = 0.08f)
        {
            if (source.TriangleCount <= targetTriangles || targetTriangles < 16)
            {
                return new SimplifyResult
                {
                    Mesh = source.Clone(),
                    TargetTriangles = targetTriangles,
                    ActualTriangles = source.TriangleCount,
                    StoppedEarlyForSafety = false
                };
            }

            // Compute uniform bounding scale
            source.RecomputeBounds();
            var bMin = source.BoundsMin;
            var size = source.BoundsMax - bMin;
            float maxExtent = Math.Max(1e-5f, Math.Max(size.X, Math.Max(size.Y, size.Z)));
            float invExtent = 1f / maxExtent;

            int vCount = source.VertexCount;
            var pos = new Vector3[vCount];
            for (int i = 0; i < vCount; i++)
                pos[i] = (source.Positions[i] - bMin) * invExtent;

            var uvs = source.Uv0.ToArray();
            var uv1s = source.Uv1.ToArray();
            var colors = source.Colors.ToArray();
            var tileIds = source.VertexTileIds.ToArray();

            var tris = new List<(int A, int B, int C, bool Alive)>(source.TriangleCount);
            for (int i = 0; i + 2 < source.Indices.Count; i += 3)
                tris.Add((source.Indices[i], source.Indices[i + 1], source.Indices[i + 2], true));

            // Identify boundary / UV seam / bottom anchor vertices
            var edgeCounts = new Dictionary<(int, int), int>();
            foreach (var t in tris)
            {
                AddEdge(edgeCounts, t.A, t.B);
                AddEdge(edgeCounts, t.B, t.C);
                AddEdge(edgeCounts, t.C, t.A);
            }

            var locked = new bool[vCount];
            foreach (var kv in edgeCounts)
            {
                if (kv.Value == 1)
                {
                    locked[kv.Key.Item1] = true;
                    locked[kv.Key.Item2] = true;
                }
            }

            // Protect bottom attachment band
            float minYNorm = pos.Min(p => p.Y);
            float maxYNorm = pos.Max(p => p.Y);
            float protectY = minYNorm + (maxYNorm - minYNorm) * protectBottomYRatio;
            for (int i = 0; i < vCount; i++)
            {
                if (pos[i].Y <= protectY) locked[i] = true;
            }

            // Build vertex -> incident triangles map
            var incident = new List<int>[vCount];
            for (int i = 0; i < vCount; i++) incident[i] = new List<int>(8);
            for (int ti = 0; ti < tris.Count; ti++)
            {
                incident[tris[ti].A].Add(ti);
                incident[tris[ti].B].Add(ti);
                incident[tris[ti].C].Add(ti);
            }

            // Sort candidate edges by shortest length (simple, stable, UV-aware)
            var edges = edgeCounts.Keys
                .Where(e => !locked[e.Item1] && !locked[e.Item2] &&
                            Vector2.DistanceSquared(uvs[e.Item1], uvs[e.Item2]) < 0.04f &&
                            string.Equals(tileIds[e.Item1], tileIds[e.Item2], StringComparison.Ordinal))
                .OrderBy(e => Vector3.DistanceSquared(pos[e.Item1], pos[e.Item2]))
                .ToList();

            var remap = new int[vCount];
            for (int i = 0; i < vCount; i++) remap[i] = i;

            int Find(int v)
            {
                while (remap[v] != v) { remap[v] = remap[remap[v]]; v = remap[v]; }
                return v;
            }

            int aliveTris = tris.Count;

            foreach (var (rawU, rawV) in edges)
            {
                if (aliveTris <= targetTriangles) break;
                int u = Find(rawU);
                int v = Find(rawV);
                if (u == v || locked[u] || locked[v]) continue;
                if (Vector2.DistanceSquared(uvs[u], uvs[v]) >= 0.04f) continue;

                var newPos = (pos[u] + pos[v]) * 0.5f;
                var newUv = (uvs[u] + uvs[v]) * 0.5f;

                // Validate normal preservation and non-degeneracy on all incident triangles of u and v
                bool safe = true;
                var affected = new HashSet<int>(incident[u]);
                affected.UnionWith(incident[v]);

                foreach (int ti in affected)
                {
                    var t = tris[ti];
                    if (!t.Alive) continue;
                    int a = Find(t.A), b = Find(t.B), c = Find(t.C);
                    if (a == b || b == c || c == a) continue;
                    bool hasU = a == u || b == u || c == u;
                    bool hasV = a == v || b == v || c == v;
                    if (hasU && hasV) continue; // Degenerates cleanly as collapsed triangle

                    var oldN = Vector3.Cross(pos[b] - pos[a], pos[c] - pos[a]);
                    float oldLen = oldN.Length();
                    if (oldLen < 1e-8f) continue;
                    oldN /= oldLen;

                    var pa = (a == u || a == v) ? newPos : pos[a];
                    var pb = (b == u || b == v) ? newPos : pos[b];
                    var pc = (c == u || c == v) ? newPos : pos[c];

                    var newN = Vector3.Cross(pb - pa, pc - pa);
                    float newLen = newN.Length();
                    if (newLen < 1e-7f || Vector3.Dot(oldN, newN / newLen) < 0.15f)
                    {
                        safe = false;
                        break;
                    }
                }

                if (!safe) continue;

                // Perform collapse v -> u
                pos[u] = newPos;
                uvs[u] = newUv;
                remap[v] = u;
                incident[u].AddRange(incident[v]);
                incident[v].Clear();

                foreach (int ti in affected)
                {
                    var t = tris[ti];
                    if (!t.Alive) continue;
                    int a = Find(t.A), b = Find(t.B), c = Find(t.C);
                    if (a == b || b == c || c == a)
                    {
                        tris[ti] = (a, b, c, false);
                        aliveTris--;
                    }
                    else
                    {
                        tris[ti] = (a, b, c, true);
                    }
                }
            }

            // Compact surviving vertices & triangles back to original world scale
            var outMesh = new RawMesh { Name = source.Name };
            var newIndex = new Dictionary<int, int>();

            foreach (var t in tris)
            {
                if (!t.Alive) continue;
                int a = Find(t.A), b = Find(t.B), c = Find(t.C);
                if (a == b || b == c || c == a) continue;

                var pa = pos[a] * maxExtent + bMin;
                var pb = pos[b] * maxExtent + bMin;
                var pc = pos[c] * maxExtent + bMin;
                if (Vector3.Cross(pb - pa, pc - pa).Length() < 1e-8f) continue;

                outMesh.Indices.Add(EmitVertex(a));
                outMesh.Indices.Add(EmitVertex(b));
                outMesh.Indices.Add(EmitVertex(c));
            }

            int EmitVertex(int oldIdx)
            {
                if (newIndex.TryGetValue(oldIdx, out int idx)) return idx;
                idx = outMesh.Positions.Count;
                newIndex[oldIdx] = idx;
                outMesh.Positions.Add(pos[oldIdx] * maxExtent + bMin);
                outMesh.Normals.Add(Vector3.UnitY);
                outMesh.Uv0.Add(uvs[oldIdx]);
                outMesh.Uv1.Add(uv1s[oldIdx]);
                outMesh.Colors.Add(colors[oldIdx]);
                outMesh.VertexTileIds.Add(tileIds[oldIdx]);
                return idx;
            }

            outMesh.RecalculateNormals();
            outMesh.RecomputeBounds();

            return new SimplifyResult
            {
                Mesh = outMesh,
                TargetTriangles = targetTriangles,
                ActualTriangles = outMesh.TriangleCount,
                StoppedEarlyForSafety = outMesh.TriangleCount > targetTriangles
            };
        }

        private static void AddEdge(Dictionary<(int, int), int> counts, int a, int b)
        {
            var key = a < b ? (a, b) : (b, a);
            counts[key] = counts.TryGetValue(key, out int c) ? c + 1 : 1;
        }
    }
}
