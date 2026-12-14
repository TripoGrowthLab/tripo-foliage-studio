using TripoFoliage.Core.Domain;

namespace TripoFoliage.Core.Api
{
    /// <summary>
    /// Builds high-success-rate Botanical Specimen Sheet prompts verified in Phase 0 Spike (5/5 first-pass clean separation).
    /// Incorporates Phase 0 visual finding: prefer 3/4 side-view cupped flower head with calyx for HybridFlower 3D generation.
    /// </summary>
    public static class BotanicalPromptBuilder
    {
        public static string Build2DSheetPrompt(StyleSpec style, PlantSpec spec)
        {
            string speciesDesc = string.IsNullOrWhiteSpace(spec.SpeciesPromptHint)
                ? spec.DisplayName
                : spec.SpeciesPromptHint;

            if (spec.Kind == PlantKind.Blade)
            {
                var blade = (BladePayload)spec.Payload;
                int count = blade.BladeMode == BladeGeometryMode.TightCutout ? 3 : 5;
                string unit = blade.BladeMode == BladeGeometryMode.TightCutout ? "upright individual fronds/leaves" : "vertical individual grass blades of slightly varied heights";
                return $"{style.PromptPrefix} Based on the {speciesDesc} in the reference photo, ignore any background scenery or insects. " +
                       $"Arrange {count} completely separated non-overlapping {unit} side by side with generous empty transparent space between every piece.";
            }

            if (spec.Kind == PlantKind.CardFlower)
            {
                return $"{style.PromptPrefix} Based on the {speciesDesc} in the reference photo, ignore background scenery. " +
                       "Arrange 4 completely separated non-overlapping parts with generous empty transparent space between them: " +
                       "top-center one open front-facing blossom flower head showing rich symmetrical petals and detailed center clearly, " +
                       "and at the bottom row three completely separate upright parts: two individual green leaves and one straight green stem.";
            }

            // HybridFlower: 3/4 side-view flower head with visible green calyx on top-center, plus separated stem & leaves below
            return $"{style.PromptPrefix} Based on the {speciesDesc} in the reference photo, ignore background scenery. " +
                   "Arrange 4 completely separated non-overlapping parts with generous empty transparent space between them: " +
                   "top-center one 3/4 side-view volumetric flower head showing its petals and green base calyx clearly (ideal for 3D reconstruction), " +
                   "and at the bottom row three completely separate upright parts: two individual green leaves and one straight green stem.";
        }
    }
}
