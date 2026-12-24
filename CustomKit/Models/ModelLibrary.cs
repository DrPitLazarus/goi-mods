using System;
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

    private readonly Dictionary<string, CustomModelDescriptor> _descriptorsById = new Dictionary<string, CustomModelDescriptor>(StringComparer.OrdinalIgnoreCase);
    private readonly List<CustomModelDescriptor> _localModels = new List<CustomModelDescriptor>();
    private readonly List<CustomModelDescriptor> _catalogModels = new List<CustomModelDescriptor>();
    private readonly Dictionary<string, LoadedModelTemplate> _loadedTemplates = new Dictionary<string, LoadedModelTemplate>(StringComparer.OrdinalIgnoreCase);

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
        }

        OnLibraryChanged?.Invoke();
    }

    /// <summary>
    /// Scans BepInEx/plugins/CustomKit/Models/ for:
    /// - Unity 5.5.4 AssetBundles (.assetbundle, .unity3d, .bundle)
    /// - Standalone Wavefront .obj files
    /// - Packaged OBJ archives (.ckobj, .zip)
    /// - Subdirectories containing at least one .obj file (with optional .mtl, textures, model.json)
    /// </summary>
    public void ScanLocalModels()
    {
        // Unload previously cached local templates so edited textures/MTL/JSON reload cleanly
        for (int i = 0; i < _localModels.Count; i++)
        {
            UnloadTemplate(_localModels[i].ModelId);
        }
        _localModels.Clear();

        if (!Directory.Exists(CustomKit.ModelsDirectory))
        {
            Directory.CreateDirectory(CustomKit.ModelsDirectory);
            OnLibraryChanged?.Invoke();
            return;
        }

        try
        {
            // 1. Top-level files
            var files = Directory.GetFiles(CustomKit.ModelsDirectory);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            foreach (var file in files)
            {
                var ext = Path.GetExtension(file);
                if (string.IsNullOrEmpty(ext)) continue;

                CustomModelFormat format = DetectFormatFromExtension(ext);
                if (format == CustomModelFormat.Unknown) continue;

                var meta = ModelPackageUtil.TryLoadSidecarMetadata(file);
                var displayName = !CustomKit.IsNullOrWhiteSpace(meta.DisplayName)
                    ? meta.DisplayName
                    : Path.GetFileNameWithoutExtension(file);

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

                var glbFiles = Directory.GetFiles(dir, "*.glb", SearchOption.AllDirectories);
                if (glbFiles.Length > 0)
                {
                    Array.Sort(glbFiles, StringComparer.OrdinalIgnoreCase);
                    var glbPath = glbFiles[0];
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

        OnLibraryChanged?.Invoke();
    }

    public string GetCacheFilePath(string sha256, CustomModelFormat format)
    {
        var safeId = ModelPackageUtil.SanitizeFileName(sha256);
        string ext;
        switch (format)
        {
            case CustomModelFormat.AssetBundle: ext = ".assetbundle"; break;
            case CustomModelFormat.Obj: ext = ".obj"; break;
            case CustomModelFormat.ObjPackage: ext = ".ckobj"; break;
            case CustomModelFormat.Glb: ext = ".glb"; break;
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

        if (format != CustomModelFormat.Unknown)
        {
            var exact = GetCacheFilePath(sha256, format);
            if (File.Exists(exact)) return exact;
        }

        string[] exts = { ".assetbundle", ".glb", ".ckobj", ".obj" };
        var safeId = ModelPackageUtil.SanitizeFileName(sha256);
        for (int i = 0; i < exts.Length; i++)
        {
            var candidate = Path.Combine(CustomKit.CacheDirectory, safeId + exts[i]);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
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

        LoadedModelTemplate existing;
        if (_loadedTemplates.TryGetValue(descriptor.ModelId, out existing) && existing.TemplatePrefab != null)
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
            loaded.TemplatePrefab.SetActive(false);
            if (_templateContainer != null)
            {
                loaded.TemplatePrefab.transform.SetParent(_templateContainer, false);
            }
            _loadedTemplates[descriptor.ModelId] = loaded;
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

        CustomKit.Log($"Loaded AssetBundle model '{descriptor.DisplayName}' (root prefab: {prefab.name}).");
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

        CustomKit.Log($"Loaded OBJ model '{descriptor.DisplayName}' from {objFilePath}.");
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
        var template = GlbLoader.LoadGlbToTemplate(descriptor.LocalPath, descriptor.TransformConfig, $"Template_{descriptor.DisplayName}");
        if (template == null) return null;

        return new LoadedModelTemplate
        {
            Descriptor = descriptor,
            TemplatePrefab = template,
            BackingBundle = null
        };
    }

    public void UnloadTemplate(string modelId)
    {
        if (CustomKit.IsNullOrWhiteSpace(modelId)) return;
        LoadedModelTemplate loaded;
        if (_loadedTemplates.TryGetValue(modelId, out loaded))
        {
            if (loaded.TemplatePrefab != null)
            {
                Destroy(loaded.TemplatePrefab);
            }
            if (loaded.BackingBundle != null)
            {
                loaded.BackingBundle.Unload(true);
            }
            _loadedTemplates.Remove(modelId);
        }
    }

    public void UnloadAllTemplates()
    {
        foreach (var kv in _loadedTemplates)
        {
            if (kv.Value.TemplatePrefab != null)
            {
                Destroy(kv.Value.TemplatePrefab);
            }
            if (kv.Value.BackingBundle != null)
            {
                kv.Value.BackingBundle.Unload(true);
            }
        }
        _loadedTemplates.Clear();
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
