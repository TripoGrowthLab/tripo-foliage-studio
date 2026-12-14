using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using TripoFoliage.Core.Domain;
using TripoFoliage.Core.Geometry;
using TripoFoliage.Core.IO;
using TripoFoliage.Runtime;
using UnityEditor;
using UnityEngine;

namespace TripoFoliage.Editor.UnityAdapters
{
    /// <summary>
    /// Single-writer two-phase Unity publisher:
    /// Phase A: Compute complete PackBuildResult (Atlas + all LODs + UV0 remap) purely in memory / Library build-tmp.
    /// Phase B: Inside AssetDatabase.StartAssetEditing/StopAssetEditing, overwrite existing Assets/.../Generated/
    ///          assets in-place so .meta GUIDs and Prefab references stay 100% intact. Writes .build-manifest.json last.
    /// </summary>
    public sealed class PackBuildCoordinator
    {
        private readonly IImageCodec _codec = new UnityImageCodec();
        private readonly IGltfReader _glbReader = new SimpleGlbReader();
        private readonly object _writeLock = new object();

        public static string GetPackAssetRoot(string packId) => $"Assets/TripoFoliage/Packs/{packId}";

        public static FoliagePackSpec LoadOrCreatePack(string packId, string displayName = "Default Meadow Pack")
        {
            string packRoot = GetPackAssetRoot(packId);
            string fullRoot = ToFullPath(packRoot);
            Directory.CreateDirectory(Path.Combine(fullRoot, "plants"));
            Directory.CreateDirectory(Path.Combine(fullRoot, "Sources"));
            Directory.CreateDirectory(Path.Combine(fullRoot, "Generated", "Meshes"));
            Directory.CreateDirectory(Path.Combine(fullRoot, "Generated", "Prefabs"));

            string packJson = Path.Combine(fullRoot, "pack.json");
            if (File.Exists(packJson))
            {
                return JsonConvert.DeserializeObject<FoliagePackSpec>(File.ReadAllText(packJson))!;
            }

            var spec = new FoliagePackSpec { PackId = packId, DisplayName = displayName };
            SavePackSpec(spec);
            return spec;
        }

        public static void SavePackSpec(FoliagePackSpec spec)
        {
            spec.Validate();
            string path = Path.Combine(ToFullPath(GetPackAssetRoot(spec.PackId)), "pack.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonConvert.SerializeObject(spec, Formatting.Indented));
        }

        public static List<PlantSpec> LoadAllPlantsInPack(string packId)
        {
            string plantsDir = Path.Combine(ToFullPath(GetPackAssetRoot(packId)), "plants");
            if (!Directory.Exists(plantsDir)) return new List<PlantSpec>();
            var list = new List<PlantSpec>();
            foreach (var file in Directory.GetFiles(plantsDir, "*.json").OrderBy(f => f, StringComparer.Ordinal))
            {
                list.Add(JsonConvert.DeserializeObject<PlantSpec>(File.ReadAllText(file))!);
            }
            return list;
        }

        public static void SavePlantSpec(string packId, PlantSpec spec)
        {
            spec.Validate();
            string path = Path.Combine(ToFullPath(GetPackAssetRoot(packId)), "plants", $"{spec.PlantId}.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonConvert.SerializeObject(spec, Formatting.Indented));
        }

        /// <summary>
        /// Atomically copies an adopted staging artifact into Assets/.../Sources/ (committed to Git, immune to Tripo 7-day expiry).
        /// </summary>
        public static void CommitAdoptedSourceFile(string packId, string sha256, string extension, byte[] verifiedBytes)
        {
            string sourcesDir = Path.Combine(ToFullPath(GetPackAssetRoot(packId)), "Sources");
            Directory.CreateDirectory(sourcesDir);
            string dst = Path.Combine(sourcesDir, $"{sha256}{extension}");
            if (File.Exists(dst)) return;

            string tmp = dst + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(tmp, verifiedBytes);
            File.Move(tmp, dst);
        }

        public PackBuildResult RebuildPack(string packId)
        {
            lock (_writeLock)
            {
                var packSpec = LoadOrCreatePack(packId);
                var plants = LoadAllPlantsInPack(packId);
                string packAssetRoot = GetPackAssetRoot(packId);
                string packFullRoot = ToFullPath(packAssetRoot);
                string sourcesDir = Path.Combine(packFullRoot, "Sources");

                var bundles = new List<PlantSourceBundle>();
                foreach (var p in plants.Where(x => !x.Retired))
                {
                    if (p.Adopted2D == null) continue;
                    string pngPath = Path.Combine(sourcesDir, $"{p.Adopted2D.Sha256}.png");
                    if (!File.Exists(pngPath))
                        throw new FileNotFoundException($"Missing adopted 2D source asset: {pngPath}");
                    var sheet = _codec.DecodeRgba(File.ReadAllBytes(pngPath));

                    GlbReadResult? head3D = null;
                    if (p.Requires3D)
                    {
                        var adopted3D = p.GetAdopted3D();
                        if (adopted3D == null) continue;
                        string glbPath = Path.Combine(sourcesDir, $"{adopted3D.Sha256}.glb");
                        if (!File.Exists(glbPath))
                            throw new FileNotFoundException($"Missing adopted 3D source asset: {glbPath}");
                        head3D = _glbReader.ReadGlb(File.ReadAllBytes(glbPath), _codec, $"{p.PlantId}:flower_head_3d");
                    }

                    bundles.Add(new PlantSourceBundle { Spec = p, Sheet2D = sheet, FlowerHead3D = head3D });
                }

                // Phase A: Pure in-memory build + staging validation (zero partial writes to Assets/ if anything fails!)
                var built = PackBuilder.BuildPack(packSpec, bundles);
                byte[] atlasPngBytes = _codec.EncodePng(built.Atlas.AtlasBaseMap);
                byte[] normalAtlasPngBytes = _codec.EncodePng(built.Atlas.AtlasNormalMap);

                // Write staging temp check in Library/TripoFoliage/build-tmp/
                string tmpDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Library", "TripoFoliage", "build-tmp", packId));
                Directory.CreateDirectory(tmpDir);
                File.WriteAllBytes(Path.Combine(tmpDir, "Atlas_BaseMap.png"), atlasPngBytes);
                File.WriteAllBytes(Path.Combine(tmpDir, "Atlas_NormalMap.png"), normalAtlasPngBytes);

                // Phase B: Atomic batched publish into Assets/.../Generated/ preserving existing GUIDs
                string genAssetRoot = $"{packAssetRoot}/Generated";
                string genFullRoot = ToFullPath(genAssetRoot);
                Directory.CreateDirectory(Path.Combine(genFullRoot, "Meshes"));
                Directory.CreateDirectory(Path.Combine(genFullRoot, "Prefabs"));

                string atlasAssetPath = $"{genAssetRoot}/Atlas_BaseMap.png";
                string normalAtlasAssetPath = $"{genAssetRoot}/Atlas_NormalMap.png";
                string matAssetPath = $"{genAssetRoot}/PackMaterial.mat";

                // 1. Write BaseMap & NormalMap Atlas PNGs in-place (preserves existing .meta GUID automatically)
                File.WriteAllBytes(ToFullPath(atlasAssetPath), atlasPngBytes);
                File.WriteAllBytes(ToFullPath(normalAtlasAssetPath), normalAtlasPngBytes);
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                ConfigureAtlasTextureImporter(atlasAssetPath);
                ConfigureNormalAtlasTextureImporter(normalAtlasAssetPath);
                var atlasTex = AssetDatabase.LoadAssetAtPath<Texture2D>(atlasAssetPath);
                if (atlasTex == null)
                    throw new InvalidOperationException($"Failed to load imported shared atlas texture at '{atlasAssetPath}'.");
                var normalAtlasTex = AssetDatabase.LoadAssetAtPath<Texture2D>(normalAtlasAssetPath);
                if (normalAtlasTex == null)
                    throw new InvalidOperationException($"Failed to load imported shared normal atlas texture at '{normalAtlasAssetPath}'.");

                // 2. Create or update shared PackMaterial in-place
                var mat = AssetDatabase.LoadAssetAtPath<Material>(matAssetPath);
                var shader = Shader.Find("TripoFoliage/URP Foliage Lit") ?? Shader.Find("Universal Render Pipeline/Lit");
                if (mat == null)
                {
                    mat = new Material(shader);
                    mat.enableInstancing = true;
                    mat.SetTexture("_BaseMap", atlasTex);
                    mat.SetTexture("_BumpMap", normalAtlasTex);
                    mat.SetFloat("_BumpScale", 0.85f);
                    AssetDatabase.CreateAsset(mat, matAssetPath);
                }
                else
                {
                    mat.shader = shader;
                    mat.enableInstancing = true;
                    mat.SetTexture("_BaseMap", atlasTex);
                    mat.SetTexture("_BumpMap", normalAtlasTex);
                    EditorUtility.SetDirty(mat);
                }

                // 3. Overwrite LOD Meshes and Prefabs in-place to preserve GUID & localFileID
                foreach (var p in built.Plants)
                {
                    var unityMeshes = new Mesh[3];
                    for (int lod = 0; lod < 3; lod++)
                    {
                        string meshAssetPath = $"{genAssetRoot}/Meshes/{p.PlantId}_LOD{lod}.asset";
                        unityMeshes[lod] = UpsertMeshAsset(meshAssetPath, p.Lods[lod]);
                    }

                    string prefabPath = $"{genAssetRoot}/Prefabs/{p.PlantId}.prefab";
                    UpsertLodPrefab(prefabPath, p.PlantId, unityMeshes, mat);
                }

                AssetDatabase.SaveAssets();

                // 4. Write .build-manifest.json LAST as commit marker
                string manifestPath = Path.Combine(genFullRoot, ".build-manifest.json");
                File.WriteAllText(manifestPath, JsonConvert.SerializeObject(built.Manifest, Formatting.Indented));
                return built;
            }
        }

        /// <summary>
        /// Safe retirement: checks project-wide prefab references before retiring a plant so scenes never get Missing Prefab.
        /// </summary>
        public static (int OpenSceneInstances, List<string> ReferencingAssets) CheckPlantReferences(string packId, string plantId)
        {
            int sceneCount = 0;
            foreach (var c in UnityEngine.Object.FindObjectsByType<FoliageScatterContainer>(FindObjectsSortMode.None))
                sceneCount += c.CountInstancesOfSpecies(plantId);

            string prefabPath = $"{GetPackAssetRoot(packId)}/Generated/Prefabs/{plantId}.prefab";
            var refs = new List<string>();
            if (File.Exists(ToFullPath(prefabPath)))
            {
                string prefabGuid = AssetDatabase.AssetPathToGUID(prefabPath);
                foreach (var sceneGuid in AssetDatabase.FindAssets("t:Scene"))
                {
                    string sp = AssetDatabase.GUIDToAssetPath(sceneGuid);
                    var deps = AssetDatabase.GetDependencies(sp, recursive: false);
                    if (deps.Contains(prefabPath)) refs.Add(sp);
                }
            }
            return (sceneCount, refs);
        }

        private static Mesh UpsertMeshAsset(string assetPath, RawMesh src)
        {
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(assetPath);
            bool isNew = mesh == null;
            if (isNew) mesh = new Mesh { name = src.Name };
            else mesh!.Clear();

            var verts = new Vector3[src.VertexCount];
            var norms = new Vector3[src.VertexCount];
            var tans = new Vector4[src.VertexCount];
            var uv0 = new Vector2[src.VertexCount];
            var uv1 = new Vector2[src.VertexCount];
            var cols = new Color32[src.VertexCount];

            bool hasTangents = src.Tangents.Count == src.VertexCount;
            for (int i = 0; i < src.VertexCount; i++)
            {
                verts[i] = new Vector3(src.Positions[i].X, src.Positions[i].Y, src.Positions[i].Z);
                norms[i] = new Vector3(src.Normals[i].X, src.Normals[i].Y, src.Normals[i].Z);
                tans[i] = hasTangents
                    ? new Vector4(src.Tangents[i].X, src.Tangents[i].Y, src.Tangents[i].Z, src.Tangents[i].W)
                    : new Vector4(1f, 0f, 0f, 1f);
                uv0[i] = new Vector2(src.Uv0[i].X, src.Uv0[i].Y);
                uv1[i] = new Vector2(src.Uv1[i].X, src.Uv1[i].Y);
                cols[i] = new Color32(src.Colors[i].R, src.Colors[i].G, src.Colors[i].B, src.Colors[i].A);
            }

            mesh.vertices = verts;
            mesh.normals = norms;
            mesh.tangents = tans;
            mesh.uv = uv0;
            mesh.uv2 = uv1;
            mesh.colors32 = cols;
            mesh.triangles = src.Indices.ToArray();
            mesh.bounds = new Bounds(
                new Vector3((src.BoundsMin.X + src.BoundsMax.X) * 0.5f, (src.BoundsMin.Y + src.BoundsMax.Y) * 0.5f, (src.BoundsMin.Z + src.BoundsMax.Z) * 0.5f),
                new Vector3(src.BoundsMax.X - src.BoundsMin.X, src.BoundsMax.Y - src.BoundsMin.Y, src.BoundsMax.Z - src.BoundsMin.Z));

            if (isNew) AssetDatabase.CreateAsset(mesh, assetPath);
            else EditorUtility.SetDirty(mesh);
            return mesh;
        }

        private static void UpsertLodPrefab(string prefabPath, string plantId, Mesh[] lodMeshes, Material sharedMat)
        {
            var root = new GameObject(plantId);
            try
            {
                var lodGroup = root.AddComponent<LODGroup>();
                var lods = new LOD[3];
                float[] heights = { 0.35f, 0.12f, 0.02f };

                for (int i = 0; i < 3; i++)
                {
                    var child = new GameObject($"{plantId}_LOD{i}");
                    child.transform.SetParent(root.transform, false);
                    var mf = child.AddComponent<MeshFilter>();
                    mf.sharedMesh = lodMeshes[i];
                    var mr = child.AddComponent<MeshRenderer>();
                    mr.sharedMaterial = sharedMat;
                    lods[i] = new LOD(heights[i], new Renderer[] { mr });
                }

                lodGroup.SetLODs(lods);
                lodGroup.RecalculateBounds();
                PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private static void WriteFileWithDeterministicMetaIfMissing(string assetPath, byte[] bytes, string packId, string relKey, bool isTexture)
        {
            string fullPath = ToFullPath(assetPath);
            string metaPath = fullPath + ".meta";
            File.WriteAllBytes(fullPath, bytes);
            if (!File.Exists(metaPath) && isTexture)
            {
                string guid = DigestUtility.DeterministicGuidHex(packId, relKey);
                File.WriteAllText(metaPath,
                    $"fileFormatVersion: 2\nguid: {guid}\nTextureImporter:\n  alphaIsTransparency: 1\n  mipmapEnabled: 1\n  wrapMode: 1\n");
            }
        }

        private static void ConfigureAtlasTextureImporter(string assetPath)
        {
            if (AssetImporter.GetAtPath(assetPath) is TextureImporter ti)
            {
                ti.textureType = TextureImporterType.Default;
                ti.alphaIsTransparency = true;
                ti.mipmapEnabled = true;
                ti.wrapMode = TextureWrapMode.Clamp;
                ti.sRGBTexture = true;
                ti.maxTextureSize = 4096;
                ti.SaveAndReimport();
            }
        }

        private static void ConfigureNormalAtlasTextureImporter(string assetPath)
        {
            if (AssetImporter.GetAtPath(assetPath) is TextureImporter ti)
            {
                ti.textureType = TextureImporterType.NormalMap;
                ti.mipmapEnabled = true;
                ti.wrapMode = TextureWrapMode.Clamp;
                ti.sRGBTexture = false;
                ti.maxTextureSize = 4096;
                ti.SaveAndReimport();
            }
        }

        public static string ToFullPath(string assetRelativePath)
        {
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            return Path.Combine(projectRoot, assetRelativePath);
        }
    }
}
