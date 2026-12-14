using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace TripoFoliage.Runtime
{
    [Serializable]
    public struct FoliageInstanceRecord
    {
        public int SpeciesIndex;
        public Vector3 Position;
        public Quaternion Rotation;
        public Vector3 Scale;

        public Matrix4x4 ToMatrix() => Matrix4x4.TRS(Position, Rotation, Scale);
    }

    [Serializable]
    public sealed class FoliageSpeciesSlot
    {
        public string PlantId = string.Empty;
        public Mesh? Lod0Mesh;
        public Mesh? Lod1Mesh;
        public Mesh? Lod2Mesh;
    }

    /// <summary>
    /// Chunked GPU-instanced multi-LOD foliage renderer supporting arbitrary Mesh & Terrain surfaces.
    /// Respects Graphics.RenderMeshInstanced 1023-instance batch limit and renders all species via one shared PackMaterial.
    /// </summary>
    [ExecuteAlways]
    public sealed class FoliageScatterContainer : MonoBehaviour
    {
        private const int MaxInstancesPerBatch = 1023;

        [Header("Shared Pack Material & Species")]
        public Material? SharedPackMaterial;
        public List<FoliageSpeciesSlot> Species = new List<FoliageSpeciesSlot>();

        [Header("LOD & Culling")]
        public float ChunkSizeMeters = 16f;
        public float Lod1DistanceMeters = 18f;
        public float Lod2DistanceMeters = 42f;
        public float MaxDrawDistanceMeters = 90f;
        public ShadowCastingMode ShadowMode = ShadowCastingMode.On;

        [HideInInspector]
        public List<FoliageInstanceRecord> Instances = new List<FoliageInstanceRecord>();

        private sealed class SpatialChunk
        {
            public Bounds Bounds;
            public Dictionary<int, List<Matrix4x4>> MatricesBySpecies = new Dictionary<int, List<Matrix4x4>>();
        }

        private readonly Dictionary<Vector2Int, SpatialChunk> _chunks = new Dictionary<Vector2Int, SpatialChunk>();
        private readonly Plane[] _frustumPlanes = new Plane[6];
        private readonly Matrix4x4[] _batchBuffer = new Matrix4x4[MaxInstancesPerBatch];
        private bool _chunksDirty = true;

        public void MarkDirty() => _chunksDirty = true;

        public int GetOrAddSpecies(string plantId, Mesh? lod0, Mesh? lod1, Mesh? lod2)
        {
            for (int i = 0; i < Species.Count; i++)
            {
                if (string.Equals(Species[i].PlantId, plantId, StringComparison.Ordinal))
                {
                    Species[i].Lod0Mesh = lod0;
                    Species[i].Lod1Mesh = lod1;
                    Species[i].Lod2Mesh = lod2;
                    return i;
                }
            }
            Species.Add(new FoliageSpeciesSlot { PlantId = plantId, Lod0Mesh = lod0, Lod1Mesh = lod1, Lod2Mesh = lod2 });
            return Species.Count - 1;
        }

        public int CountInstancesOfSpecies(string plantId)
        {
            int idx = Species.FindIndex(s => string.Equals(s.PlantId, plantId, StringComparison.Ordinal));
            if (idx < 0) return 0;
            int cnt = 0;
            for (int i = 0; i < Instances.Count; i++)
                if (Instances[i].SpeciesIndex == idx) cnt++;
            return cnt;
        }

        public void RebuildChunks()
        {
            _chunks.Clear();
            float invChunk = 1f / Mathf.Max(2f, ChunkSizeMeters);

            for (int i = 0; i < Instances.Count; i++)
            {
                var inst = Instances[i];
                if (inst.SpeciesIndex < 0 || inst.SpeciesIndex >= Species.Count) continue;

                var key = new Vector2Int(Mathf.FloorToInt(inst.Position.x * invChunk), Mathf.FloorToInt(inst.Position.z * invChunk));
                if (!_chunks.TryGetValue(key, out var chunk))
                {
                    chunk = new SpatialChunk { Bounds = new Bounds(inst.Position, Vector3.one * 1.5f) };
                    _chunks[key] = chunk;
                }
                else
                {
                    chunk.Bounds.Encapsulate(inst.Position + Vector3.up * 1.2f);
                    chunk.Bounds.Encapsulate(inst.Position - Vector3.up * 0.2f);
                }

                if (!chunk.MatricesBySpecies.TryGetValue(inst.SpeciesIndex, out var list))
                {
                    list = new List<Matrix4x4>(64);
                    chunk.MatricesBySpecies[inst.SpeciesIndex] = list;
                }
                list.Add(inst.ToMatrix());
            }

            _chunksDirty = false;
        }

        private void OnEnable()
        {
            _chunksDirty = true;
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
        }

        private void OnBeginCameraRendering(ScriptableRenderContext context, Camera cam)
        {
            SubmitForCamera(cam);
        }

        public void SubmitForCamera(Camera cam)
        {
            if (cam == null || SharedPackMaterial == null || Species.Count == 0 || Instances.Count == 0) return;
            if (_chunksDirty) RebuildChunks();

            GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
            Vector3 camPos = cam.transform.position;
            float maxDistSq = MaxDrawDistanceMeters * MaxDrawDistanceMeters;

            var rp = new RenderParams(SharedPackMaterial)
            {
                shadowCastingMode = ShadowMode,
                receiveShadows = true,
                lightProbeUsage = LightProbeUsage.BlendProbes,
                layer = gameObject.layer,
                camera = cam
            };

            foreach (var chunk in _chunks.Values)
            {
                float distSq = chunk.Bounds.SqrDistance(camPos);
                if (distSq > maxDistSq) continue;
                if (!GeometryUtility.TestPlanesAABB(_frustumPlanes, chunk.Bounds)) continue;

                float dist = Mathf.Sqrt(distSq);
                int lodIdx = dist < Lod1DistanceMeters ? 0 : (dist < Lod2DistanceMeters ? 1 : 2);

                foreach (var kv in chunk.MatricesBySpecies)
                {
                    var slot = Species[kv.Key];
                    Mesh? mesh = lodIdx == 0 ? slot.Lod0Mesh : (lodIdx == 1 ? (slot.Lod1Mesh ?? slot.Lod0Mesh) : (slot.Lod2Mesh ?? slot.Lod1Mesh ?? slot.Lod0Mesh));
                    if (mesh == null) continue;

                    var matrices = kv.Value;
                    int count = matrices.Count;
                    int offset = 0;
                    while (offset < count)
                    {
                        int batchCount = Mathf.Min(MaxInstancesPerBatch, count - offset);
                        matrices.CopyTo(offset, _batchBuffer, 0, batchCount);
                        Graphics.RenderMeshInstanced(rp, mesh, 0, _batchBuffer, batchCount);
                        offset += batchCount;
                    }
                }
            }
        }
    }
}
