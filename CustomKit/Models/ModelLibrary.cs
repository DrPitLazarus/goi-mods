using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace CustomKit.Models;

/// <summary>
/// Discovers local models, tracks server catalog models, and caches loaded Unity template prefabs
/// (from both Unity 5.5.4 AssetBundles and runtime-parsed Wavefront OBJ models).
/// </summary>
public class ModelLibrary : MonoBehaviour
{
    public class LoadedModelTemplate
    {
        public CustomModelDescriptor Descriptor;
        public GameObject TemplatePrefab;
        public AssetBundle BackingBundle; // Non-null only for AssetBundle-backed models
    }

    private static readonly string[] AssetBundleExtensions = { ".assetbundle", ".unity3d", ".bundle" };
    private static readonly string[] PackageExtensions = { ".ckobj", ".zip" };

    private const int MaxCachedTemplates = 12;

    private readonly Dictionary<string, CustomModelDescriptor> _descriptorsById = new Dictionary<string, CustomModelDescriptor>(StringComparer.OrdinalIgnoreCase);
    private readonly List<CustomModelDescriptor> _localModels = new List<CustomModelDescriptor>();
    private readonly List<CustomModelDescriptor> _catalogModels = new List<CustomModelDescriptor>();
    private readonly Dictionary<string, LoadedModelTemplate> _loadedTemplates = new Dictionary<string, LoadedModelTemplate>(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _templateLru = new List<string>();
    private readonly Dictionary<string, List<Action<LoadedModelTemplate>>> _inFlightLoads = new Dictionary<string, List<Action<LoadedModelTemplate>>>(StringComparer.OrdinalIgnoreCase);

    private Transform _templateContainer;

    public event Action OnLibraryChanged;

    private void Awake()
    {
        var holder = new GameObject("CustomKit_ModelTemplates");
        holder.SetActive(false);
        DontDestroyOnLoad(holder);
        _templateContainer = holder.transform;
    }

    public IList<CustomModelDescriptor> GetLocalModels() => _localModels;
    public IList<CustomModelDescriptor> GetCatalogModels() => _catalogModels;

    public List<CustomModelDescriptor> GetAllSelectableModels()
    {
        var result = new List<CustomModelDescriptor>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var local in _localModels)
        {
            if (seen.Add(local.ModelId))
            {
                result.Add(local);
            }
        }

        foreach (var cat in _catalogModels)
        {
            if (seen.Add(cat.ModelId))
            {
                result.Add(cat);
            }
        }

        return result;
    }

    public CustomModelDescriptor GetDescriptor(string modelId)
    {
        if (CustomKit.IsNullOrWhiteSpace(modelId)) return null;
        CustomModelDescriptor desc;
        return _descriptorsById.TryGetValue(modelId, out desc) ? desc : null;
    }

    public CustomModelDescriptor FindByNameOrId(string query)
    {
        if (CustomKit.IsNullOrWhiteSpace(query)) return null;
        var q = query.Trim();

        CustomModelDescriptor exact;
        if (_descriptorsById.TryGetValue(q, out exact)) return exact;

        foreach (var desc in GetAllSelectableModels())
        {
            if (string.Equals(desc.DisplayName, q, StringComparison.OrdinalIgnoreCase))
            {
                return desc;
            }
        }

        foreach (var desc in GetAllSelectableModels())
        {
            if (desc.DisplayName != null && desc.DisplayName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return desc;
            }
        }

        return null;
    }

    public void RegisterOrUpdateDescriptor(CustomModelDescriptor descriptor)
    {
        if (descriptor == null || CustomKit.IsNullOrWhiteSpace(descriptor.ModelId)) return;
        _descriptorsById[descriptor.ModelId] = descriptor;
    }

    public void SetCatalogModels(List<CustomModelDescriptor> catalog)
    {
        _catalogModels.Clear();
        if (catalog != null)
        {
            foreach (var item in catalog)
            {
                if (item == null || CustomKit.IsNullOrWhiteSpace(item.ModelId)) continue;

                // If we already have it cached on disk, attach LocalPath
                var cached = FindCachedFileForModel(item.Sha256 ?? item.ModelId, item.Format);
                if (cached != null)
                {
                    item.LocalPath = cached;
                }

                _catalogModels.Add(item);

                // Do not overwrite an existing local model descriptor with a remote catalog stub
                CustomModelDescriptor existing;
                if (!_descriptorsById.TryGetValue(item.ModelId, out existing) || existing.Source != CustomModelSource.Local)
                {
                    _descriptorsById[item.ModelId] = item;
                }
            }
            _catalogModels.Sort((a, b) =>
                string.Compare(a?.DisplayName ?? a?.ModelId ?? string.Empty,
                               b?.DisplayName ?? b?.ModelId ?? string.Empty,
                               StringComparison.OrdinalIgnoreCase));
        }

        OnLibraryChanged?.Invoke();
    }

    private struct LocalModelSnapshot
    {
        public string LocalPath;
        public string ConfigJson;
        public CustomModelFormat Format;
    }

    private static string SerializeTransformConfig(ModelTransformConfig config)
    {
        try
        {
            return (config ?? ModelTransformConfig.Default()).ToJsonData().ToJson();
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Scans BepInEx/plugins/CustomKit/Models/ for:
    /// - Unity 5.5.4 AssetBundles (.assetbundle, .unity3d, .bundle)
    /// - Binary glTF 2.0 (.glb / .glb.gz)
    /// - Standalone Wavefront .obj files
    /// - Packaged OBJ archives (.ckobj, .zip)
    /// - Subdirectories containing at least one .glb or .obj file (with optional .mtl, textures, model.json)
    /// </summary>
    public void ScanLocalModels()
    {
        var previousLocal = new Dictionary<string, LocalModelSnapshot>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _localModels.Count; i++)
        {
            var prev = _localModels[i];
            if (prev == null || CustomKit.IsNullOrWhiteSpace(prev.ModelId)) continue;
            previousLocal[prev.ModelId] = new LocalModelSnapshot
            {
                LocalPath = prev.LocalPath ?? string.Empty,
                ConfigJson = SerializeTransformConfig(prev.TransformConfig),
                Format = prev.Format
            };
        }

        _localModels.Clear();

        if (!Directory.Exists(CustomKit.ModelsDirectory))
        {
            Directory.CreateDirectory(CustomKit.ModelsDirectory);
        }
        else
        {
            try
            {
                // 1. Top-level files
                var files = Directory.GetFiles(CustomKit.ModelsDirectory);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);

                foreach (var file in files)
                {
                    CustomModelFormat format = DetectFormatFromPath(file);
                    if (format == CustomModelFormat.Unknown) continue;

                    var meta = ModelPackageUtil.TryLoadSidecarMetadata(file);
                    var displayName = !CustomKit.IsNullOrWhiteSpace(meta.DisplayName)
                        ? meta.DisplayName
                        : ModelPackageUtil.GetModelBaseName(file);

                    var sha = ModelPackageUtil.ComputeFileSha256Hex(file);
                    var fileInfo = new FileInfo(file);

                    var desc = new CustomModelDescriptor
                    {
                        ModelId = sha,
                        Sha256 = sha,
                        DisplayName = displayName,
                        Format = format,
                        Source = CustomModelSource.Local,
                        LocalPath = file,
                        FileSizeBytes = fileInfo.Length,
                        TransformConfig = meta
                    };

                    _localModels.Add(desc);
                    _descriptorsById[desc.ModelId] = desc;
                }

                // 2. Subdirectories containing a .glb or .obj model (and optional textures/MTL/model.json)
                var dirs = Directory.GetDirectories(CustomKit.ModelsDirectory);
                Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);

                foreach (var dir in dirs)
                {
                    var meta = ModelPackageUtil.TryLoadSidecarMetadata(dir);
                    var folderName = Path.GetFileName(dir);
                    var displayName = !CustomKit.IsNullOrWhiteSpace(meta.DisplayName)
                        ? meta.DisplayName
                        : folderName;

                    var glbCandidates = new List<string>();
                    glbCandidates.AddRange(Directory.GetFiles(dir, "*.glb", SearchOption.AllDirectories));
                    glbCandidates.AddRange(Directory.GetFiles(dir, "*.glb.gz", SearchOption.AllDirectories));
                    if (glbCandidates.Count > 0)
                    {
                        glbCandidates.Sort(StringComparer.OrdinalIgnoreCase);
                        var glbPath = glbCandidates[0];
                        var sha = ModelPackageUtil.ComputeFileSha256Hex(glbPath);
                        var fileInfo = new FileInfo(glbPath);

                        var glbDesc = new CustomModelDescriptor
                        {
                            ModelId = sha,
                            Sha256 = sha,
                            DisplayName = displayName,
                            Format = CustomModelFormat.Glb,
                            Source = CustomModelSource.Local,
                            LocalPath = glbPath,
                            FileSizeBytes = fileInfo.Length,
                            TransformConfig = meta
                        };

                        _localModels.Add(glbDesc);
                        _descriptorsById[glbDesc.ModelId] = glbDesc;
                        continue;
                    }

                    var objFiles = Directory.GetFiles(dir, "*.obj", SearchOption.AllDirectories);
                    if (objFiles.Length == 0) continue;

                    var zipBytes = ModelPackageUtil.PackDirectoryToZipBytes(dir);
                    var objSha = ModelPackageUtil.ComputeSha256Hex(zipBytes);

                    var desc = new CustomModelDescriptor
                    {
                        ModelId = objSha,
                        Sha256 = objSha,
                        DisplayName = displayName,
                        Format = CustomModelFormat.ObjPackage,
                        Source = CustomModelSource.Local,
                        LocalPath = dir,
                        FileSizeBytes = zipBytes.Length,
                        TransformConfig = meta
                    };

                    _localModels.Add(desc);
                    _descriptorsById[desc.ModelId] = desc;
                }

                CustomKit.Log($"Scanned local models: found {_localModels.Count} model(s) in {CustomKit.ModelsDirectory}.");
            }
            catch (Exception ex)
            {
                CustomKit.LogError($"Error scanning local models: {ex.Message}");
            }
        }

        // Only unload previously cached templates if the file was removed, changed hash/path,
        // changed sidecar metadata, or is a loose .obj whose external .mtl/textures may have changed.
        // Keeping unchanged models cached avoids destroying shared meshes on active avatars/turntables!
        var newLocalById = new Dictionary<string, CustomModelDescriptor>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _localModels.Count; i++)
        {
            var cur = _localModels[i];
            if (cur != null && !CustomKit.IsNullOrWhiteSpace(cur.ModelId))
            {
                newLocalById[cur.ModelId] = cur;
            }
        }

        var unloadedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in previousLocal)
        {
            var prevId = kv.Key;
            var prevSnap = kv.Value;

            CustomModelDescriptor cur;
            bool stillPresent = newLocalById.TryGetValue(prevId, out cur);
            bool unchanged = stillPresent &&
                             cur.Format != CustomModelFormat.Obj &&
                             string.Equals(cur.LocalPath ?? string.Empty, prevSnap.LocalPath, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(SerializeTransformConfig(cur.TransformConfig), prevSnap.ConfigJson, StringComparison.Ordinal);

            if (!unchanged)
            {
                UnloadTemplate(prevId);
                unloadedIds.Add(prevId);

                if (!stillPresent)
                {
                    CustomModelDescriptor catalogFallback = null;
                    for (int c = 0; c < _catalogModels.Count; c++)
                    {
                        if (string.Equals(_catalogModels[c].ModelId, prevId, StringComparison.OrdinalIgnoreCase))
                        {
                            catalogFallback = _catalogModels[c];
                            break;
                        }
                    }

                    if (catalogFallback != null)
                    {
                        _descriptorsById[prevId] = catalogFallback;
                    }
                    else
                    {
                        _descriptorsById.Remove(prevId);
                    }
                }
            }
        }

        if (unloadedIds.Count > 0)
        {
            CustomModelController.ReloadActiveModelsForUnloadedTemplates(this, unloadedIds);
        }

        _localModels.Sort((a, b) =>
            string.Compare(a?.DisplayName ?? a?.ModelId ?? string.Empty,
                           b?.DisplayName ?? b?.ModelId ?? string.Empty,
                           StringComparison.OrdinalIgnoreCase));

        OnLibraryChanged?.Invoke();
    }

    public string GetCacheFilePath(string sha256, CustomModelFormat format, bool isGzipped = false)
    {
        var safeId = ModelPackageUtil.SanitizeFileName(sha256);
        string ext;
        switch (format)
        {
            case CustomModelFormat.AssetBundle: ext = ".assetbundle"; break;
            case CustomModelFormat.Obj: ext = ".obj"; break;
            case CustomModelFormat.ObjPackage: ext = ".ckobj"; break;
            case CustomModelFormat.Glb: ext = isGzipped ? ".glb.gz" : ".glb"; break;
            default: ext = ".bin"; break;
        }
        return Path.Combine(CustomKit.CacheDirectory, safeId + ext);
    }

    public string FindCachedFileForModel(string sha256, CustomModelFormat format)
    {
        if (CustomKit.IsNullOrWhiteSpace(sha256) || !Directory.Exists(CustomKit.CacheDirectory))
        {
            return null;
        }

        if (format == CustomModelFormat.Glb)
        {
            var gzExact = GetCacheFilePath(sha256, format, isGzipped: true);
            if (File.Exists(gzExact)) return gzExact;
            var rawExact = GetCacheFilePath(sha256, format, isGzipped: false);
            if (File.Exists(rawExact)) return rawExact;
        }
        else if (format != CustomModelFormat.Unknown)
        {
            var exact = GetCacheFilePath(sha256, format);
            if (File.Exists(exact)) return exact;
        }

        string[] exts = { ".glb.gz", ".glb", ".assetbundle", ".ckobj", ".obj" };
        var safeId = ModelPackageUtil.SanitizeFileName(sha256);
        for (int i = 0; i < exts.Length; i++)
        {
            var candidate = Path.Combine(CustomKit.CacheDirectory, safeId + exts[i]);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    public LoadedModelTemplate TryGetCachedTemplate(string modelId)
    {
        if (CustomKit.IsNullOrWhiteSpace(modelId)) return null;
        LoadedModelTemplate existing;
        if (_loadedTemplates.TryGetValue(modelId, out existing) && existing.TemplatePrefab != null)
        {
            TouchTemplateLru(modelId);
            return existing;
        }
        return null;
    }

    /// <summary>
    /// Asynchronously loads (or returns immediately from LRU memory cache) a model template without freezing the main thread.
    /// Deduplicates concurrent requests for the same modelId.
    /// </summary>
    public void GetOrLoadTemplateAsync(CustomModelDescriptor descriptor, Action<LoadedModelTemplate> onComplete)
    {
        if (descriptor == null || CustomKit.IsNullOrWhiteSpace(descriptor.ModelId))
        {
            onComplete?.Invoke(null);
            return;
        }

        var cached = TryGetCachedTemplate(descriptor.ModelId);
        if (cached != null)
        {
            onComplete?.Invoke(cached);
            return;
        }

        if (CustomKit.IsNullOrWhiteSpace(descriptor.LocalPath))
        {
            var diskPath = FindCachedFileForModel(descriptor.Sha256 ?? descriptor.ModelId, descriptor.Format);
            if (diskPath != null)
            {
                descriptor.LocalPath = diskPath;
            }
            else
            {
                onComplete?.Invoke(null);
                return;
            }
        }

        if (descriptor.Format != CustomModelFormat.Glb)
        {
            onComplete?.Invoke(GetOrLoadTemplate(descriptor));
            return;
        }

        List<Action<LoadedModelTemplate>> callbacks;
        if (_inFlightLoads.TryGetValue(descriptor.ModelId, out callbacks))
        {
            if (onComplete != null) callbacks.Add(onComplete);
            return;
        }

        callbacks = new List<Action<LoadedModelTemplate>>();
        if (onComplete != null) callbacks.Add(onComplete);
        _inFlightLoads[descriptor.ModelId] = callbacks;

        StartCoroutine(LoadGlbTemplateAsyncCoroutine(descriptor));
    }

    private IEnumerator LoadGlbTemplateAsyncCoroutine(CustomModelDescriptor descriptor)
    {
        GameObject builtPrefab = null;
        string shadingMode = CustomKit.ResolveEffectiveShading(descriptor.ModelId, descriptor.DisplayName, descriptor.TransformConfig);
        yield return StartCoroutine(GlbLoader.LoadGlbToTemplateAsync(
            descriptor.LocalPath,
            descriptor.TransformConfig,
            $"Template_{descriptor.DisplayName}",
            go => builtPrefab = go,
            shadingModeOverride: shadingMode));

        LoadedModelTemplate loaded = null;
        if (builtPrefab != null)
        {
            loaded = new LoadedModelTemplate
            {
                Descriptor = descriptor,
                TemplatePrefab = builtPrefab,
                BackingBundle = null
            };
            StoreCachedTemplate(descriptor.ModelId, loaded);
        }

        List<Action<LoadedModelTemplate>> callbacks;
        if (_inFlightLoads.TryGetValue(descriptor.ModelId, out callbacks))
        {
            _inFlightLoads.Remove(descriptor.ModelId);
            for (int i = 0; i < callbacks.Count; i++)
            {
                try { callbacks[i]?.Invoke(loaded); }
                catch (Exception ex) { CustomKit.LogError($"Async model load callback error: {ex}"); }
            }
        }
    }

    private void StoreCachedTemplate(string modelId, LoadedModelTemplate loaded)
    {
        if (loaded == null || loaded.TemplatePrefab == null || CustomKit.IsNullOrWhiteSpace(modelId)) return;

        loaded.TemplatePrefab.SetActive(false);
        if (_templateContainer != null)
        {
            loaded.TemplatePrefab.transform.SetParent(_templateContainer, false);
        }
        _loadedTemplates[modelId] = loaded;
        TouchTemplateLru(modelId);
        EnforceCacheLimit(modelId);
    }

    private void TouchTemplateLru(string modelId)
    {
        for (int i = _templateLru.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_templateLru[i], modelId, StringComparison.OrdinalIgnoreCase))
            {
                _templateLru.RemoveAt(i);
            }
        }
        _templateLru.Add(modelId);
    }

    private void EnforceCacheLimit(string protectModelId)
    {
        var activeLocalId = CustomKitManager.SyncService?.LocalEquippedModelId;
        for (int i = 0; i < _templateLru.Count && _loadedTemplates.Count > MaxCachedTemplates; )
        {
            var candidateId = _templateLru[i];
            if (string.Equals(candidateId, protectModelId, StringComparison.OrdinalIgnoreCase) ||
                (!CustomKit.IsNullOrWhiteSpace(activeLocalId) && string.Equals(candidateId, activeLocalId, StringComparison.OrdinalIgnoreCase)) ||
                CustomModelController.IsModelInUse(candidateId))
            {
                i++;
                continue;
            }
            UnloadTemplate(candidateId);
        }
    }

    /// <summary>
    /// Synchronously loads (or retrieves from memory cache) the template GameObject for a locally available model.
    /// </summary>
    public LoadedModelTemplate GetOrLoadTemplate(CustomModelDescriptor descriptor)
    {
        if (descriptor == null || CustomKit.IsNullOrWhiteSpace(descriptor.ModelId))
        {
            return null;
        }

        var existing = TryGetCachedTemplate(descriptor.ModelId);
        if (existing != null)
        {
            return existing;
        }

        if (CustomKit.IsNullOrWhiteSpace(descriptor.LocalPath))
        {
            var cached = FindCachedFileForModel(descriptor.Sha256 ?? descriptor.ModelId, descriptor.Format);
            if (cached != null)
            {
                descriptor.LocalPath = cached;
            }
            else
            {
                return null;
            }
        }

        LoadedModelTemplate loaded = null;
        try
        {
            switch (descriptor.Format)
            {
                case CustomModelFormat.AssetBundle:
                    loaded = LoadAssetBundleTemplate(descriptor);
                    break;
                case CustomModelFormat.Obj:
                    loaded = LoadObjFileTemplate(descriptor, descriptor.LocalPath);
                    break;
                case CustomModelFormat.ObjPackage:
                    loaded = LoadObjPackageTemplate(descriptor);
                    break;
                case CustomModelFormat.Glb:
                    loaded = LoadGlbTemplate(descriptor);
                    break;
                default:
                    CustomKit.LogWarning($"Unsupported model format for {descriptor.DisplayName}: {descriptor.Format}");
                    break;
            }
        }
        catch (Exception ex)
        {
            CustomKit.LogError($"Failed to load model '{descriptor.DisplayName}' ({descriptor.LocalPath}): {ex}");
        }

        if (loaded != null && loaded.TemplatePrefab != null)
        {
            StoreCachedTemplate(descriptor.ModelId, loaded);
        }

        return loaded;
    }

    private LoadedModelTemplate LoadAssetBundleTemplate(CustomModelDescriptor descriptor)
    {
        if (!File.Exists(descriptor.LocalPath))
        {
            CustomKit.LogError($"AssetBundle file missing: {descriptor.LocalPath}");
            return null;
        }

        var bundle = AssetBundle.LoadFromFile(descriptor.LocalPath);
        if (bundle == null)
        {
            CustomKit.LogError($"Failed to open Unity 5.5.4 AssetBundle: {descriptor.LocalPath}. Make sure it was built for Unity 5.5.x (StandaloneWindows).");
            return null;
        }

        GameObject prefab = null;
        var assetName = descriptor.TransformConfig?.AssetName;

        if (!CustomKit.IsNullOrWhiteSpace(assetName))
        {
            prefab = bundle.LoadAsset<GameObject>(assetName);
        }

        if (prefab == null)
        {
            var allGameObjects = bundle.LoadAllAssets<GameObject>();
            // Prefer a prefab that contains a SkinnedMeshRenderer, then any MeshRenderer, then first GameObject
            foreach (var go in allGameObjects)
            {
                if (go.GetComponentInChildren<SkinnedMeshRenderer>(true) != null)
                {
                    prefab = go;
                    break;
                }
            }
            if (prefab == null)
            {
                foreach (var go in allGameObjects)
                {
                    if (go.GetComponentInChildren<Renderer>(true) != null)
                    {
                        prefab = go;
                        break;
                    }
                }
            }
            if (prefab == null && allGameObjects.Length > 0)
            {
                prefab = allGameObjects[0];
            }
        }

        if (prefab == null)
        {
            CustomKit.LogError($"AssetBundle '{descriptor.DisplayName}' contains no GameObject prefab.");
            bundle.Unload(true);
            return null;
        }

        // Instantiate a clean inactive template copy so we never mutate the bundle asset directly
        var template = Instantiate(prefab);
        template.name = $"Template_{descriptor.DisplayName}";
        template.SetActive(false);

        CustomKit.LogDebug($"Loaded AssetBundle model '{descriptor.DisplayName}' (root prefab: {prefab.name}).");
        return new LoadedModelTemplate
        {
            Descriptor = descriptor,
            TemplatePrefab = template,
            BackingBundle = bundle
        };
    }

    private LoadedModelTemplate LoadObjFileTemplate(CustomModelDescriptor descriptor, string objFilePath)
    {
        var template = ObjLoader.LoadObjToTemplate(objFilePath, descriptor.TransformConfig, $"Template_{descriptor.DisplayName}");
        if (template == null) return null;

        CustomKit.LogDebug($"Loaded OBJ model '{descriptor.DisplayName}' from {objFilePath}.");
        return new LoadedModelTemplate
        {
            Descriptor = descriptor,
            TemplatePrefab = template,
            BackingBundle = null
        };
    }

    private LoadedModelTemplate LoadObjPackageTemplate(CustomModelDescriptor descriptor)
    {
        string workingDir = descriptor.LocalPath;

        if (File.Exists(descriptor.LocalPath))
        {
            // Extract cached .ckobj/.zip to a cache subfolder keyed by SHA-256
            var extractDir = Path.Combine(
                CustomKit.CacheDirectory,
                "extracted_" + ModelPackageUtil.SanitizeFileName(descriptor.Sha256 ?? descriptor.ModelId));

            if (!Directory.Exists(extractDir) || Directory.GetFiles(extractDir, "*.obj", SearchOption.AllDirectories).Length == 0)
            {
                ModelPackageUtil.ExtractPackageToDirectory(descriptor.LocalPath, extractDir);
            }
            workingDir = extractDir;

            // Load embedded model.json if present and descriptor had default transform config
            var embeddedMeta = ModelPackageUtil.TryLoadSidecarMetadata(workingDir);
            if (embeddedMeta != null && descriptor.TransformConfig == null)
            {
                descriptor.TransformConfig = embeddedMeta;
            }
        }

        if (!Directory.Exists(workingDir))
        {
            CustomKit.LogError($"OBJ package directory not found: {workingDir}");
            return null;
        }

        var objFiles = Directory.GetFiles(workingDir, "*.obj", SearchOption.AllDirectories);
        if (objFiles.Length == 0)
        {
            CustomKit.LogError($"No .obj file found inside package: {workingDir}");
            return null;
        }

        Array.Sort(objFiles, StringComparer.OrdinalIgnoreCase);
        return LoadObjFileTemplate(descriptor, objFiles[0]);
    }

    private LoadedModelTemplate LoadGlbTemplate(CustomModelDescriptor descriptor)
    {
        string shadingMode = CustomKit.ResolveEffectiveShading(descriptor.ModelId, descriptor.DisplayName, descriptor.TransformConfig);
        var template = GlbLoader.LoadGlbToTemplate(
            descriptor.LocalPath,
            descriptor.TransformConfig,
            $"Template_{descriptor.DisplayName}",
            shadingModeOverride: shadingMode);
        if (template == null) return null;

        return new LoadedModelTemplate
        {
            Descriptor = descriptor,
            TemplatePrefab = template,
            BackingBundle = null
        };
    }

    private static void DestroyTemplateAssets(GameObject templatePrefab, bool isBundleBacked)
    {
        if (templatePrefab == null) return;

        // Explicitly destroy runtime-allocated Mesh/Material/Texture assets (OBJ/GLB) so memory frees immediately
        // WITHOUT calling slow Resources.UnloadUnusedAssets() which causes 300-500ms engine freezes!
        if (!isBundleBacked)
        {
            var destroyedMeshes = new HashSet<Mesh>();
            var destroyedMats = new HashSet<Material>();
            var destroyedTex = new HashSet<Texture>();

            foreach (var smr in templatePrefab.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr.sharedMesh != null && destroyedMeshes.Add(smr.sharedMesh)) Destroy(smr.sharedMesh);
                CollectAndDestroyMaterials(smr.sharedMaterials, destroyedMats, destroyedTex);
            }
            foreach (var mf in templatePrefab.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf.sharedMesh != null && destroyedMeshes.Add(mf.sharedMesh)) Destroy(mf.sharedMesh);
            }
            foreach (var mr in templatePrefab.GetComponentsInChildren<MeshRenderer>(true))
            {
                CollectAndDestroyMaterials(mr.sharedMaterials, destroyedMats, destroyedTex);
            }
        }

        Destroy(templatePrefab);
    }

    private static void CollectAndDestroyMaterials(Material[] mats, HashSet<Material> destroyedMats, HashSet<Texture> destroyedTex)
    {
        if (mats == null) return;
        for (int i = 0; i < mats.Length; i++)
        {
            var mat = mats[i];
            if (mat == null || !destroyedMats.Add(mat)) continue;
            if (mat.mainTexture != null && destroyedTex.Add(mat.mainTexture)) Destroy(mat.mainTexture);
            if (mat.HasProperty("_BumpMap"))
            {
                var bump = mat.GetTexture("_BumpMap");
                if (bump != null && destroyedTex.Add(bump)) Destroy(bump);
            }
            if (mat.HasProperty("_EmissionMap"))
            {
                var em = mat.GetTexture("_EmissionMap");
                if (em != null && destroyedTex.Add(em)) Destroy(em);
            }
            Destroy(mat);
        }
    }

    public void UnloadTemplate(string modelId)
    {
        if (CustomKit.IsNullOrWhiteSpace(modelId)) return;
        CustomModelController.ClearPreviewPoolForModel(modelId);
        LoadedModelTemplate loaded;
        if (_loadedTemplates.TryGetValue(modelId, out loaded))
        {
            if (loaded.TemplatePrefab != null)
            {
                DestroyTemplateAssets(loaded.TemplatePrefab, loaded.BackingBundle != null);
            }
            if (loaded.BackingBundle != null)
            {
                loaded.BackingBundle.Unload(true);
            }
            _loadedTemplates.Remove(modelId);
        }
        for (int i = _templateLru.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_templateLru[i], modelId, StringComparison.OrdinalIgnoreCase))
            {
                _templateLru.RemoveAt(i);
            }
        }
    }

    public void UnloadAllTemplates()
    {
        CustomModelController.ClearAllPreviewPools();
        foreach (var kv in _loadedTemplates)
        {
            if (kv.Value.TemplatePrefab != null)
            {
                DestroyTemplateAssets(kv.Value.TemplatePrefab, kv.Value.BackingBundle != null);
            }
            if (kv.Value.BackingBundle != null)
            {
                kv.Value.BackingBundle.Unload(true);
            }
        }
        _loadedTemplates.Clear();
        _templateLru.Clear();
    }

    public static CustomModelFormat DetectFormatFromPath(string filePath)
    {
        if (CustomKit.IsNullOrWhiteSpace(filePath)) return CustomModelFormat.Unknown;
        if (filePath.EndsWith(".glb.gz", StringComparison.OrdinalIgnoreCase))
        {
            return CustomModelFormat.Glb;
        }
        return DetectFormatFromExtension(Path.GetExtension(filePath));
    }

    public static CustomModelFormat DetectFormatFromExtension(string ext)
    {
        if (string.IsNullOrEmpty(ext)) return CustomModelFormat.Unknown;
        for (int i = 0; i < AssetBundleExtensions.Length; i++)
        {
            if (string.Equals(ext, AssetBundleExtensions[i], StringComparison.OrdinalIgnoreCase))
            {
                return CustomModelFormat.AssetBundle;
            }
        }
        if (string.Equals(ext, ".obj", StringComparison.OrdinalIgnoreCase))
        {
            return CustomModelFormat.Obj;
        }
        if (string.Equals(ext, ".glb", StringComparison.OrdinalIgnoreCase))
        {
            return CustomModelFormat.Glb;
        }
        for (int i = 0; i < PackageExtensions.Length; i++)
        {
            if (string.Equals(ext, PackageExtensions[i], StringComparison.OrdinalIgnoreCase))
            {
                return CustomModelFormat.ObjPackage;
            }
        }
        return CustomModelFormat.Unknown;
    }
}
