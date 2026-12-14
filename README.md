# Tripo Foliage Studio (`com.tripo3d.foliage`)

Open-source (MIT) Unity 6 URP Editor plugin that turns a **single plant photo** into game-ready stylized foliage — complete with separated leaf geometry, volumetric 3D flower heads, 3-level LODs, shared Pack Texture Atlas, world-space wind shader, and a SceneView multi-species biome brush.

**Zero Blender. Zero Python. Zero LLM Agent. Just one `TRIPO_API_KEY`.**

## Highlights

- **Single-Key Tripo OpenAPI v3 Pipeline**: Uses Tripo's native transparent-background 2D generation (`chat_image_2.5_flare`, 2K PNG, `$0.10`) and low-poly 3D (`v3.1-20260211` `smart_low_poly` + `delight`, GLB 2.0, `$0.40`).
- **Morphology-Aware Routing**:
  - `Blade` (grass, wheat, ferns): **0 cloud 3D calls** (`$0.10` / species). Curved V-midrib strips (`CurvedStrip`) or tight contour meshes (`TightCutout`) with parameterized 3-level LODs.
  - `HybridFlower` (poppy, tulip, daisy): 2D separated leaves + procedural 3–5 sided 3D tapered stem + Tripo 3D flower head mounted onto the exact stem tip with **shared stem-tip rigid world-space wind** (zero tearing in heavy wind).
- **Shared Pack Texture Atlas**: Packs 2D leaf crops, stem color swatches, and 3D GLB baseColor textures into a single shared Atlas with bounded 4px dilation + 4px gutter and deterministic UV0 remapping.
- **Zero-Engine-Dependency Core**: `Packages/com.tripo3d.foliage/Editor/Core` targets `.NET Standard 2.1` (`noEngineReferences: true`), verified headlessly via xUnit Oracle tests and an offline CLI.
- **Anti-Double-Billing Ledger**: 4-dimensional orthogonal `ProviderTask` facts (`remoteState`, `billingState`, `artifactState`, `resolution`) stored outside `Library/`, with `external_task_id` reconciliation against `GET /v3/account/usage/history`.

## Install in Unity 6 (URP)

Open **Window → Package Manager → + → Add package from git URL…** and point to:

```text
<repo-url>?path=/Packages/com.tripo3d.foliage
```

Then open **Tools → Tripo Foliage Studio**, paste your `TRIPO_API_KEY` (stored strictly in `EditorPrefs` or `TRIPO_API_KEY` env var — never inside `Assets/`), drop a plant photo, review the 2D sheet, rebuild the shared Atlas, and paint in SceneView.

## Headless Tests & Offline Pack Build

```bash
dotnet test tests/TripoFoliage.Core.Tests/TripoFoliage.Core.Tests.csproj
dotnet run --project tools/TripoFoliage.Cli/TripoFoliage.Cli.csproj -- <phase0-outputs-dir> <build-out-dir>
```

## License

MIT — see [LICENSE](./LICENSE).
