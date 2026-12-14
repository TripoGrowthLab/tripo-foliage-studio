# Tripo Foliage Studio (`com.tripo3d.foliage`)

![Tripo Foliage Studio — 5 Species, 15,021 Wind-Swept Instances on 1 Shared 2048 Atlas](docs/media/meadow-hero.jpg)

Open-source (MIT) Unity 6 URP Editor plugin that turns a **single plant photo** into game-ready stylized foliage — complete with separated leaf geometry, volumetric 3D flower heads, 3-level LODs, shared Pack Texture Atlas, world-space wind shader, and a SceneView multi-species biome brush.

**Zero Blender. Zero Python. Zero LLM Agent. Just one `TRIPO_API_KEY`.**

![Pipeline Overview — Source Photo to Specimen Sheet, Shared Atlas, SceneView Brush, and Meadow](docs/media/pipeline-keyframes.jpg)

## Highlights

- **Single-Key Tripo OpenAPI v3 Pipeline**: Uses Tripo's native transparent-background 2D generation (`chat_image_2.5_flare`, 2K PNG, `$0.10`) and low-poly 3D (`v3.1-20260211` `smart_low_poly` + `delight`, GLB 2.0, `$0.40`).
- **Morphology-Aware Routing**:
  - `Blade` (grass, wheat, ferns): **0 cloud 3D calls** (`$0.10` / species). Curved V-midrib strips (`CurvedStrip`) or tight contour meshes (`TightCutout`) with parameterized 3-level LODs.
  - `HybridFlower` (poppy, tulip, daisy): 2D separated leaves + procedural 3–5 sided 3D tapered stem + Tripo 3D flower head mounted onto the exact stem tip with **shared stem-tip rigid world-space wind** (zero tearing in heavy wind).
- **Shared Pack Texture Atlas**: Packs 2D leaf crops, stem color swatches, and 3D GLB baseColor textures into a single shared Atlas with bounded 4px dilation + 4px gutter and deterministic UV0 remapping.
- **Zero-Engine-Dependency Core**: `Packages/com.tripo3d.foliage/Editor/Core` targets `.NET Standard 2.1` (`noEngineReferences: true`), verified headlessly via xUnit Oracle tests and an offline CLI.
- **Anti-Double-Billing Ledger**: 4-dimensional orthogonal `ProviderTask` facts (`remoteState`, `billingState`, `artifactState`, `resolution`) stored outside `Library/`, with `external_task_id` reconciliation against `GET /v3/account/usage/history`.

## Real 5-Species Cost Breakdown

Every cloud call below was executed against Tripo OpenAPI v3 (`https://openapi.tripo3d.ai/v3`) using a single `TRIPO_API_KEY`. Full machine-readable audit log: [COST-LOG.csv](./COST-LOG.csv).

| Species | Morphology | 2D Sheet (`chat_image_2.5_flare`) | 3D Head (`v3.1-20260211` `smart_low_poly` + `delight`) | Total Cost |
| --- | --- | --- | --- | --- |
| Meadow Grass | `Blade` | `$0.10` (5 separated blades, ignored dragonfly) | `$0.00` (0 cloud 3D calls) | **`$0.10`** |
| Wood Fern | `Blade` | `$0.10` (3 arching fronds) | `$0.00` (0 cloud 3D calls) | **`$0.10`** |
| Field Poppy | `HybridFlower` | `$0.10` (head + stem + 2 leaves) | `$0.40` (900-tri delighted GLB) | **`$0.50`** |
| Red Tulip | `HybridFlower` | `$0.10` (cupped bud + 3 leaves) | `$0.40` (900-tri delighted GLB) | **`$0.50`** |
| Oxeye Daisy | `HybridFlower` | `$0.10` (daisy head + 3 leaves) | `$0.40` (900-tri delighted GLB) | **`$0.50`** |
| **5-Species Meadow Pack** | **22 Atlas Tiles → 1× 2048² Atlas, 1 Material, 3 LODs** | `$0.50` | `$1.20` | **`$1.70`** |

> Local rebuilds (blade curvature, LOD ratios, clump density, Atlas repacking, wind tuning, SceneView brush painting) are **100% deterministic C# and always `$0.00`**.

## Verified on Unity 6 LTS (URP)

- Tested end-to-end on **Unity `6000.3.30f1` LTS (URP, Apple Silicon)**:
  - **15,021 instances** across 5 species sharing **1× 2048×2048 Atlas** & **1 URP Material** via `Graphics.RenderMeshInstanced` + `RenderPipelineManager.beginCameraRendering`
  - **4-Pass URP Shader** (`ForwardLit` + `ShadowCaster` + `DepthOnly` + `DepthNormals`) with synchronized world-space wind, diffuse wrap lighting, backlit translucency, and biome patch color variation
  - **Deterministic GUIDs** across repeated `PackBuildCoordinator` rebuilds
  - **11/11 xUnit Oracle tests** (`SharpGLTF.Core` reference cross-check against real Tripo GLB, MaxRects packing, anti-double-billing state invariants)

## Install in Unity 6 (URP)

Open **Window → Package Manager → + → Add package from git URL…** and point to:

```text
https://github.com/TripoGrowthLab/tripo-foliage-studio.git?path=/Packages/com.tripo3d.foliage
```

Then open **Tools → Tripo Foliage Studio**, paste your `TRIPO_API_KEY` (stored strictly in `EditorPrefs` or `TRIPO_API_KEY` env var — never inside `Assets/`), drop a plant photo, review the 2D sheet, rebuild the shared Atlas, and paint in SceneView.

## Headless Tests & Offline Pack Build

```bash
dotnet test tests/TripoFoliage.Core.Tests/TripoFoliage.Core.Tests.csproj
dotnet run --project tools/TripoFoliage.Cli/TripoFoliage.Cli.csproj -- <phase0-outputs-dir> <build-out-dir>
```

## Inspiration & License

Inspired by `@Stefan_3D_AI`'s foliage workflow concept — rebuilt from scratch as an open-source, zero-Blender, single-key Unity 6 UPM package on Tripo OpenAPI v3.

MIT — see [LICENSE](./LICENSE).
