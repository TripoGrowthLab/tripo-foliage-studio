using System;
using System.Collections.Generic;
using UnityEngine;

namespace TripoFoliage.Editor.Brush
{
    [Serializable]
    public sealed class BrushSpeciesWeight
    {
        public string PlantId = string.Empty;
        [Range(0f, 100f)] public float Weight = 50f;
        public float MinScale = 0.8f;
        public float MaxScale = 1.25f;
        [Range(0f, 35f)] public float MaxTiltDeg = 12f;
    }

    /// <summary>
    /// Editor-only SceneView brush preset (intentionally outside TripoFoliage.Core).
    /// </summary>
    public sealed class FoliageBrushPreset : ScriptableObject
    {
        public string PackId = "default-meadow";
        [Range(0.5f, 25f)] public float BrushRadiusMeters = 4.0f;
        [Range(0.2f, 25f)] public float DensityPerSqMeter = 4.0f;
        [Range(0f, 90f)] public float MinSlopeDeg = 0f;
        [Range(0f, 90f)] public float MaxSlopeDeg = 42f;
        public float MinHeight = -1000f;
        public float MaxHeight = 1000f;
        [Range(0f, 1f)] public float AlignToNormalWeight = 0.45f;
        public List<BrushSpeciesWeight> Species = new List<BrushSpeciesWeight>();
    }
}
