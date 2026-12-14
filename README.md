# Tripo Foliage Studio (`com.tripo3d.foliage`)

![Tripo Foliage Studio — 5 Species, 15,021 Wind-Swept Instances on 1 Shared 2048 Atlas](docs/media/meadow-hero.jpg)

Open-source (MIT) Unity 6 URP Editor plugin that turns a **single plant photo** into game-ready stylized foliage — complete with separated leaf geometry, volumetric 3D flower heads, 3-level LODs, shared Pack Texture Atlas, world-space wind shader, and a SceneView multi-species biome brush.

**Zero Blender. Zero Python. Zero LLM Agent. Just one `TRIPO_API_KEY`.**

![Pipeline Overview — Source Photo to Specimen Sheet, Shared Atlas, SceneView Brush, and Meadow](docs/media/pipeline-keyframes.jpg)

## Highlights (v0.2.0)

- **Single-Key Tripo OpenAPI v3 Pipeline**: Uses Tripo's native transparent-background 2D generation (`chat_image_2.5_flare`, 2K PNG, `$0.10`) and optional low-poly 3D (`v3.1-20260211` `smart_low_poly` + `delight`, GLB 2.0, `$0.40`).
- **Three Morphology-Aware Cost Tiers**:
  - **`Blade` (`$0.10` · 0 cloud 3D calls)**: Grass, wheat, and ferns — curved V-midrib strips (`CurvedStrip`) or tight contour cutouts (`TightCutout`) with parameterized 3-level LODs.
  - **`CardFlower` (`$0.10` · 0 cloud 3D calls — NEW in v0.2)**: Economy botanical flowers (daisies, poppies, wildflowers) built from 2D rosette leaves + procedural 3D tapered stem + **sculpted multi-layer parabolic-cupped 2D blossom** (~186 tris at LOD0) with anti-tear rigid stem-tip wind. Looks volumetric even at ground-level side angles, and upgrades to 3D GLB anytime.
  - **`HybridFlower` (`$0.50` · Hero 3D)**: Full volumetric Tripo 3D flower buds/heads (tulips, roses, hero flora) mounted onto the exact stem tip with shared stem-tip rigid wind.
- **Zero-Cost (`$0`) Shared Tangent-Space Normal Map Atlas (NEW in v0.2)**: Pure C# alpha-aware Scharr luminance + silhouette edge-bevel normal synthesis packs `Atlas_NormalMap.png` pixel-aligned with `Atlas_BaseMap.png`, paired with Lengyel orthonormal mesh tangents and `_BumpMap` in the 4-pass URP shader — crisp leaf veins and petal relief at `$0` extra API cost.
- **Shared Pack Texture Atlas**: Packs 2D leaf crops, stem swatches, and 3D GLB baseColor textures into a single shared 2048² Atlas with bounded 4px dilation + 4px gutter and deterministic UV0 remapping.
- **Zero-Engine-Dependency Core**: `Packages/com.tripo3d.foliage/Editor/Core` targets `.NET Standard 2.1` (`noEngineReferences: true`), verified headlessly via 13 xUnit Oracle tests and an offline CLI.
- **Anti-Double-Billing Ledger**: 4-dimensional orthogonal `ProviderTask` facts (`remoteState`, `billingState`, `artifactState`, `resolution`) stored outside `Library/`, with `external_task_id` reconciliation against `GET /v3/account/usage/history`.

### v0.2 Macro Close-Up: `$0` Normal Atlas + `$0.10` Sculpted `CardFlower` vs `$0.50` 3D Tulip

![Unity 6 URP Macro Close-Up — $0.10 Sculpted Daisies & Poppies (CardFlower), $0.50 3D Tulips, and $0 Auto Normal-Mapped Grass & Ferns](docs/media/v02-normal-cardflower-macro.jpg)

![Low Side-Angle View — Multi-Layer Cupped $0.10 CardFlower Blossoms with True 3D Silhouette Depth](docs/media/v02-cardflower-side.jpg)

## Real 5-Species Cost Breakdown

Every cloud call below was executed against Tripo OpenAPI v3 (`https://openapi.tripo3d.ai/v3`) using a single `TRIPO_API_KEY`. Full machine-readable audit log: [COST-LOG.csv](./COST-LOG.csv).

| Species | Morphology | 2D Sheet (`chat_image_2.5_flare`) | 3D Head (`v3.1-20260211` optional) | Normal Map Atlas | Total Cost |
| --- | --- | --- | --- | --- | --- |
| Meadow Grass | `Blade` | `$0.10` (5 separated blades, ignored dragonfly) | `$0.00` | `$0.00` (local C#) | **`$0.10`** |
| Wood Fern | `Blade` | `$0.10` (3 arching fronds) | `$0.00` | `$0.00` (local C#) | **`$0.10`** |
| Oxeye Daisy | `CardFlower` *(or `HybridFlower`)* | `$0.10` (head + 3 leaves) | `$0.00` *(opt. `$0.40`)* | `$0.00` (local C#) | **`$0.10`** *(or `$0.50`)* |
| Field Poppy | `CardFlower` *(or `HybridFlower`)* | `$0.10` (head + stem + 2 leaves) | `$0.00` *(opt. `$0.40`)* | `$0.00` (local C#) | **`$0.10`** *(or `$0.50`)* |
| Red Tulip | `HybridFlower` | `$0.10` (cupped bud + 3 leaves) | `$0.40` (900-tri delighted GLB) | `$0.00` (local C#) | **`$0.50`** |
| **5-Species Meadow Pack** | **1× 2048² BaseMap + 1× 2048² NormalMap, 1 Material, 3 LODs** | `$0.50` | `$0.00 – $1.20` | **`$0.00`** | **`$0.50 – $1.70`** |

> Local rebuilds (blade curvature, flower cup depth, Normal Map strength, LOD ratios, switching `CardFlower ↔ HybridFlower`, Atlas repacking, wind tuning, SceneView brush painting) are **100% deterministic C# and always `$0.00`**.

## Verified on Unity 6 LTS (URP)

- Tested end-to-end on **Unity `6000.3.30f1` LTS (URP, Apple Silicon)**:
  - **15,021 instances** across 5 species sharing **1× 2048×2048 BaseMap Atlas + 1× 2048×2048 NormalMap Atlas** & **1 URP Material** via `Graphics.RenderMeshInstanced` + `RenderPipelineManager.beginCameraRendering`
  - **4-Pass URP Shader** (`ForwardLit` + `ShadowCaster` + `DepthOnly` + `DepthNormals`) with tangent-space `_BumpMap`, synchronized world-space wind, diffuse wrap lighting, backlit translucency, and biome patch color variation
  - **Deterministic GUIDs** across repeated `PackBuildCoordinator` rebuilds (BaseMap, NormalMap, Material, Meshes, Prefabs)
  - **13/13 xUnit Oracle tests** (`SharpGLTF.Core` reference cross-check against real Tripo GLB, `NormalMapGenerator` slope-sign checks, `CardFlower` cup-depth & orthonormal tangent invariants, MaxRects packing, anti-double-billing state invariants)

## Install in Unity 6 (URP)

1. Open **Window → Package Manager → + → Add package from git URL…** and paste:

```text
https://github.com/TripoGrowthLab/tripo-foliage-studio.git?path=/Packages/com.tripo3d.foliage
```

2. **Try Free in 30 Seconds (Zero API Key Needed)**:
   - In Package Manager, select **Tripo Foliage Studio → Samples → Starter Meadow (5 Species · Zero API Key Needed) → Import**.
   - Open `StarterMeadowDemo.unity` — immediately inspect **2,400 wind-swept flowers & grass** across 5 species sharing 1 BaseMap + 1 Auto NormalMap Atlas, and test the SceneView biome brush right on the rolling meadow.

3. **Generate Custom Plants From Your Own Photos**:
   - Get your single `TRIPO_API_KEY` from the [Tripo API Platform](https://platform.tripo3d.ai/api-keys?utm_source=github&utm_medium=oss&utm_campaign=tripo-foliage-studio).
   - Open **Tools → Tripo Foliage Studio**, paste your key (stored strictly in `EditorPrefs` or `TRIPO_API_KEY` env var — never inside `Assets/`), drop any plant photo, review the 2D specimen sheet, click **Rebuild Shared Atlas**, and paint directly in SceneView.

## Headless Tests & Offline Pack Build

```bash
dotnet test tests/TripoFoliage.Core.Tests/TripoFoliage.Core.Tests.csproj
dotnet run --project tools/TripoFoliage.Cli/TripoFoliage.Cli.csproj -- <phase0-outputs-dir> <build-out-dir>
```

## Roadmap (Community-Driven)

Our underlying pipeline (single-key Tripo v3 2K transparent sheets + optional low-poly 3D + `$0` Normal Map Atlas + MaxRects shared Atlas + 3 LODs + GPU Instanced brush) generalizes well beyond ground flowers. **Vote with 👍 on any GitHub Issue below** to help us prioritize what ships next:

- [#1 — Ground Clutter & Scatter Packs](https://github.com/TripoGrowthLab/tripo-foliage-studio/issues/1): rocks, fallen leaves, mushrooms, twigs & debris packed into the same shared Atlas.
- [#2 — Hanging Foliage & Flexible Cloth Props](https://github.com/TripoGrowthLab/tripo-foliage-studio/issues/2): top/dual-anchored wind weights for vines, ivy, banners, flags & cobwebs.
- [#3 — Trees & Shrubs](https://github.com/TripoGrowthLab/tripo-foliage-studio/issues/3): canopy leaf cards with fluffy dome normals + volumetric bushes (`P2` quad / `v3.1` low-poly).
- [#4 — Shared-Atlas Decal & Surface Dressing Packs](https://github.com/TripoGrowthLab/tripo-foliage-studio/issues/4): `$0.10` transparent sheets + `$0` Normal Map Atlas for URP decals (moss, cracks, posters, graffiti).
- [#5 — Style-Locked Prop Packs & Standalone .NET Library / CLI](https://github.com/TripoGrowthLab/tripo-foliage-studio/issues/5): themed low-poly props sharing 1 Atlas + engine-agnostic `.NET Standard 2.1` CLI/library for Godot, Unreal, or custom pipelines.

## Inspiration & License

Inspired by `@Stefan_3D_AI`'s foliage workflow concept — rebuilt from scratch as an open-source, zero-Blender, single-key Unity 6 UPM package on Tripo OpenAPI v3.

MIT — see [LICENSE](./LICENSE).
