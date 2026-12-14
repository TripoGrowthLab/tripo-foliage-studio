using System;
using System.Linq;
using TripoFoliage.Editor.UnityAdapters;
using TripoFoliage.Runtime;
using UnityEditor;
using UnityEngine;

namespace TripoFoliage.Editor.Brush
{
    /// <summary>
    /// SceneView multi-species weighted biome brush painting onto any Mesh Collider or Unity Terrain.
    /// Hold Left-Click to paint weighted mix; Hold Shift + Left-Click to erase. Full Undo/Redo support.
    /// </summary>
    public static class FoliageBrushTool
    {
        public static bool IsActive { get; private set; }
        public static FoliageBrushPreset? ActivePreset { get; set; }
        public static FoliageScatterContainer? TargetContainer { get; set; }

        private static double _lastStrokeTime;

        public static void Enable(FoliageBrushPreset preset, FoliageScatterContainer container)
        {
            ActivePreset = preset;
            TargetContainer = container;
            if (!IsActive)
            {
                IsActive = true;
                SceneView.duringSceneGui += OnSceneGUI;
            }
            SceneView.RepaintAll();
        }

        public static void Disable()
        {
            if (IsActive)
            {
                IsActive = false;
                SceneView.duringSceneGui -= OnSceneGUI;
                SceneView.RepaintAll();
            }
        }

        public static FoliageScatterContainer FindOrCreateContainerForPack(string packId)
        {
            string packRoot = PackBuildCoordinator.GetPackAssetRoot(packId);
            var mat = AssetDatabase.LoadAssetAtPath<Material>($"{packRoot}/Generated/PackMaterial.mat");

            var existing = UnityEngine.Object.FindObjectsByType<FoliageScatterContainer>(FindObjectsSortMode.None)
                .FirstOrDefault(c => c.SharedPackMaterial == mat && mat != null);
            if (existing != null)
            {
                SyncContainerSpecies(existing, packId);
                return existing;
            }

            var go = new GameObject($"TripoFoliage_{packId}");
            Undo.RegisterCreatedObjectUndo(go, "Create Tripo Foliage Scatter Container");
            var container = go.AddComponent<FoliageScatterContainer>();
            container.SharedPackMaterial = mat;
            SyncContainerSpecies(container, packId);
            return container;
        }

        public static void SyncContainerSpecies(FoliageScatterContainer container, string packId)
        {
            string genRoot = $"{PackBuildCoordinator.GetPackAssetRoot(packId)}/Generated";
            container.SharedPackMaterial = AssetDatabase.LoadAssetAtPath<Material>($"{genRoot}/PackMaterial.mat");
            var plants = PackBuildCoordinator.LoadAllPlantsInPack(packId);
            foreach (var p in plants.Where(x => !x.Retired))
            {
                var lod0 = AssetDatabase.LoadAssetAtPath<Mesh>($"{genRoot}/Meshes/{p.PlantId}_LOD0.asset");
                var lod1 = AssetDatabase.LoadAssetAtPath<Mesh>($"{genRoot}/Meshes/{p.PlantId}_LOD1.asset");
                var lod2 = AssetDatabase.LoadAssetAtPath<Mesh>($"{genRoot}/Meshes/{p.PlantId}_LOD2.asset");
                if (lod0 != null)
                    container.GetOrAddSpecies(p.PlantId, lod0, lod1, lod2);
            }
            container.MarkDirty();
        }

        private static void OnSceneGUI(SceneView sceneView)
        {
            if (!IsActive || ActivePreset == null || TargetContainer == null) return;

            Event e = Event.current;
            int controlId = GUIUtility.GetControlID(FocusType.Passive);
            HandleUtility.AddDefaultControl(controlId);

            Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);
            if (!Physics.Raycast(ray, out RaycastHit hit, 500f)) return;

            bool eraseMode = e.shift;
            Handles.color = eraseMode ? new Color(1f, 0.25f, 0.25f, 0.9f) : new Color(0.2f, 0.9f, 0.35f, 0.9f);
            Handles.DrawWireDisc(hit.point, hit.normal, ActivePreset.BrushRadiusMeters);
            Handles.color = eraseMode ? new Color(1f, 0.25f, 0.25f, 0.12f) : new Color(0.2f, 0.9f, 0.35f, 0.12f);
            Handles.DrawSolidDisc(hit.point, hit.normal, ActivePreset.BrushRadiusMeters);

            if ((e.type == EventType.MouseDown || e.type == EventType.MouseDrag) && e.button == 0 && !e.alt)
            {
                double now = EditorApplication.timeSinceStartup;
                if (e.type == EventType.MouseDown || now - _lastStrokeTime > 0.06)
                {
                    _lastStrokeTime = now;
                    if (eraseMode) EraseAt(hit.point, ActivePreset.BrushRadiusMeters);
                    else PaintAt(hit.point, ActivePreset);
                }
                e.Use();
            }

            sceneView.Repaint();
        }

        private static void EraseAt(Vector3 center, float radius)
        {
            if (TargetContainer == null) return;
            Undo.RecordObject(TargetContainer, "Erase Tripo Foliage");
            float r2 = radius * radius;
            int removed = TargetContainer.Instances.RemoveAll(inst => (inst.Position - center).sqrMagnitude <= r2);
            if (removed > 0)
            {
                TargetContainer.MarkDirty();
                EditorUtility.SetDirty(TargetContainer);
            }
        }

        private static void PaintAt(Vector3 center, FoliageBrushPreset preset)
        {
            if (TargetContainer == null) return;
            var validWeights = preset.Species.Where(s => s.Weight > 0f && !string.IsNullOrEmpty(s.PlantId)).ToList();
            if (validWeights.Count == 0) return;
            float totalWeight = validWeights.Sum(s => s.Weight);

            float area = Mathf.PI * preset.BrushRadiusMeters * preset.BrushRadiusMeters;
            int samples = Mathf.Clamp(Mathf.RoundToInt(area * preset.DensityPerSqMeter * 0.22f), 1, 64);
            float minSpacingSq = Mathf.Max(0.02f, (1f / Mathf.Max(0.2f, preset.DensityPerSqMeter)) * 0.35f);

            Undo.RecordObject(TargetContainer, "Paint Tripo Foliage");
            bool changed = false;

            for (int i = 0; i < samples; i++)
            {
                Vector2 rnd = UnityEngine.Random.insideUnitCircle * preset.BrushRadiusMeters;
                Vector3 origin = center + new Vector3(rnd.x, 12f, rnd.y);
                if (!Physics.Raycast(origin, Vector3.down, out RaycastHit hit, 30f)) continue;

                // Height & slope filters
                if (hit.point.y < preset.MinHeight || hit.point.y > preset.MaxHeight) continue;
                float slopeDeg = Vector3.Angle(Vector3.up, hit.normal);
                if (slopeDeg < preset.MinSlopeDeg || slopeDeg > preset.MaxSlopeDeg) continue;

                // Minimum spacing check against nearby instances
                bool tooClose = false;
                for (int j = TargetContainer.Instances.Count - 1; j >= Math.Max(0, TargetContainer.Instances.Count - 200); j--)
                {
                    if ((TargetContainer.Instances[j].Position - hit.point).sqrMagnitude < minSpacingSq)
                    {
                        tooClose = true;
                        break;
                    }
                }
                if (tooClose) continue;

                // Weighted species pick
                float pick = UnityEngine.Random.value * totalWeight;
                BrushSpeciesWeight chosen = validWeights[validWeights.Count - 1];
                float acc = 0f;
                foreach (var w in validWeights)
                {
                    acc += w.Weight;
                    if (pick <= acc) { chosen = w; break; }
                }

                int speciesIdx = TargetContainer.Species.FindIndex(s => string.Equals(s.PlantId, chosen.PlantId, StringComparison.Ordinal));
                if (speciesIdx < 0) continue;

                Vector3 upDir = Vector3.Slerp(Vector3.up, hit.normal, preset.AlignToNormalWeight).normalized;
                Quaternion alignRot = Quaternion.FromToRotation(Vector3.up, upDir);
                Quaternion yawRot = Quaternion.AngleAxis(UnityEngine.Random.Range(0f, 360f), upDir);
                Quaternion tiltRot = Quaternion.Euler(
                    UnityEngine.Random.Range(-chosen.MaxTiltDeg, chosen.MaxTiltDeg),
                    0f,
                    UnityEngine.Random.Range(-chosen.MaxTiltDeg, chosen.MaxTiltDeg));

                float s = UnityEngine.Random.Range(chosen.MinScale, chosen.MaxScale);
                TargetContainer.Instances.Add(new FoliageInstanceRecord
                {
                    SpeciesIndex = speciesIdx,
                    Position = hit.point,
                    Rotation = yawRot * alignRot * tiltRot,
                    Scale = new Vector3(s, s, s)
                });
                changed = true;
            }

            if (changed)
            {
                TargetContainer.MarkDirty();
                EditorUtility.SetDirty(TargetContainer);
            }
        }
    }
}
