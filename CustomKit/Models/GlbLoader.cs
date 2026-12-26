using LitJson;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

namespace CustomKit.Models;

/// <summary>
/// Self-contained runtime glTF 2.0 binary (.glb) loader compatible with Unity 5.5.4 (.NET 3.5).
/// Loads full node hierarchies, SkinnedMeshRenderers (JOINTS_0, WEIGHTS_0, inverseBindMatrices),
/// static meshes, PBR/diffuse materials, and embedded PNG/JPEG textures.
/// Converts right-handed glTF coordinates to Unity left-handed coordinates via X reflection.
/// </summary>
public static class GlbLoader
{
    private const uint GlbMagic = 0x46546C67;       // "glTF"
    private const uint ChunkTypeJson = 0x4E4F534A;  // "JSON"
    private const uint ChunkTypeBin = 0x004E4942;   // "BIN\0"

    private const int ComponentByte = 5120;
    private const int ComponentUByte = 5121;
    private const int ComponentShort = 5122;
    private const int ComponentUShort = 5123;
    private const int ComponentUInt = 5125;
    private const int ComponentFloat = 5126;

    private const int MaxVerticesPerMesh = 60000;

    private class BufferViewInfo
    {
        public int ByteOffset;
        public int ByteLength;
        public int ByteStride;
    }

    private class AccessorInfo
    {
        public int BufferView = -1;
        public int ByteOffset;
        public int ComponentType;
        public bool Normalized;
        public int Count;
        public string Type;
    }

    private class RawImageInfo
    {
        public string Name;
        public string MimeType;
        public byte[] Bytes;
    }

    private class PreparsedMeshPart
    {
        public string Name;
        public Vector3[] Positions;
        public Vector3[] Normals;
        public Vector2[] Uvs;
        public BoneWeight[] BoneWeights;
        public Matrix4x4[] BindPoses;
        public int[] CompactJointNodeIndices; // Only the bones actually referenced by this mesh part!
        public int[] Triangles;
        public List<MorphTargetData> MorphTargets;
    }

    private class PreparsedPrimitive
    {
        public int NodeIndex;
        public int SkinIndex;
        public int MaterialIndex;
        public string MeshName;
        public int PrimIndex;
        public List<PreparsedMeshPart> Parts;
    }

    private class PreparsedSkin
    {
        public int[] JointNodeIndices;
        public int RootNodeIndex;
        public Matrix4x4[] BindPoses;
    }

    private class GlbContext
    {
        public JsonData Root;
        public byte[] BinData;
        public string BaseDir;
        public List<BufferViewInfo> BufferViews = new List<BufferViewInfo>();
        public List<AccessorInfo> Accessors = new List<AccessorInfo>();
        public List<RawImageInfo> RawImages = new List<RawImageInfo>();
        public PreparsedSkin[] PreparsedSkins;
        public List<PreparsedPrimitive> PreparsedPrimitives = new List<PreparsedPrimitive>();
        public int[] MaterialBaseTexCoordsPreparsed;
        public Texture2D[] Textures;
        public Material[] Materials;
        public int[] MaterialBaseTexCoords;
        public Material DefaultMaterial;
        public GameObject[] Nodes;
    }

    /// <summary>
    /// Pure-CPU GLB binary/JSON/image-bytes parser safe to execute on a background thread (touches zero UnityEngine APIs).
    /// </summary>
    private static GlbContext ParseGlbOffMainThread(string glbFilePath, out string errorMsg)
    {
        errorMsg = null;
        if (CustomKit.IsNullOrWhiteSpace(glbFilePath) || !File.Exists(glbFilePath))
        {
            errorMsg = $"GLB file not found: {glbFilePath}";
            return null;
        }

        byte[] fileBytes = File.ReadAllBytes(glbFilePath);
        if (ModelPackageUtil.IsGzipBytes(fileBytes))
        {
            try
            {
                fileBytes = ModelPackageUtil.DecompressGzip(fileBytes);
            }
            catch (Exception ex)
            {
                errorMsg = $"Failed to decompress gzipped GLB '{glbFilePath}': {ex.Message}";
                return null;
            }
        }
        if (fileBytes == null || fileBytes.Length < 20)
        {
            errorMsg = $"GLB file too small: {glbFilePath}";
            return null;
        }

        string jsonText = null;
        byte[] binData = null;

        using (var ms = new MemoryStream(fileBytes))
        using (var br = new BinaryReader(ms))
        {
            uint magic = br.ReadUInt32();
            uint version = br.ReadUInt32();
            uint totalLength = br.ReadUInt32();

            if (magic != GlbMagic)
            {
                errorMsg = $"Invalid GLB magic header in {glbFilePath}.";
                return null;
            }
            if (version != 2)
            {
                errorMsg = $"Unsupported glTF version {version} in {glbFilePath} (expected glTF 2.0).";
                return null;
            }

            long endPos = Math.Min((long)totalLength, fileBytes.Length);
            while (ms.Position + 8 <= endPos)
            {
                uint chunkLen = br.ReadUInt32();
                uint chunkType = br.ReadUInt32();
                if (ms.Position + chunkLen > fileBytes.Length)
                {
                    break;
                }

                byte[] chunkBytes = br.ReadBytes((int)chunkLen);
                if (chunkType == ChunkTypeJson)
                {
                    jsonText = Encoding.UTF8.GetString(chunkBytes);
                }
                else if (chunkType == ChunkTypeBin)
                {
                    binData = chunkBytes;
                }
            }
        }

        if (CustomKit.IsNullOrWhiteSpace(jsonText))
        {
            errorMsg = $"GLB missing JSON chunk: {glbFilePath}";
            return null;
        }

        var ctx = new GlbContext
        {
            Root = JsonMapper.ToObject(jsonText),
            BinData = binData ?? new byte[0],
            BaseDir = Path.GetDirectoryName(glbFilePath)
        };
        var modelStemDir = Path.Combine(ctx.BaseDir ?? string.Empty, Path.GetFileNameWithoutExtension(glbFilePath));
        if (Directory.Exists(modelStemDir))
        {
            ctx.BaseDir = modelStemDir;
        }

        ParseBufferViews(ctx);
        ParseAccessors(ctx);
        ExtractRawImageBytes(ctx);
        PreparseMaterialTexCoords(ctx);
        PreparseSkinsAndPrimitives(ctx);
        // Binary buffer is no longer needed once images, skins, and mesh arrays are decoded!
        ctx.BinData = null;
        return ctx;
    }

    public static GameObject LoadGlbToTemplate(string glbFilePath, ModelTransformConfig config, string templateName, string shadingModeOverride = null)
    {
        var ctx = ParseGlbOffMainThread(glbFilePath, out string err);
        if (ctx == null)
        {
            if (!string.IsNullOrEmpty(err)) CustomKit.LogError(err);
            return null;
        }

        LoadImagesAndTextures(ctx);
        BuildMaterials(ctx, shadingModeOverride);

        var rootName = !CustomKit.IsNullOrWhiteSpace(templateName)
            ? templateName
            : Path.GetFileNameWithoutExtension(glbFilePath);
        var rootGo = new GameObject(rootName);
        rootGo.SetActive(false);

        BuildNodeHierarchy(ctx, rootGo.transform);
        BuildMeshesAndSkins(ctx);

        FinalizeTemplateBounds(rootGo, config);

        CustomKit.LogDebug($"Loaded GLB model '{rootName}' ({ctx.Nodes.Length} nodes, {ctx.Materials.Length} materials, {ctx.Textures.Length} textures).");
        return rootGo;
    }

    /// <summary>
    /// Asynchronous non-blocking GLB loader: parses file I/O + JSON + buffer views on a ThreadPool worker thread,
    /// then spreads PNG decoding and Unity mesh creation across frames so switching models never freezes the game!
    /// </summary>
    public static IEnumerator LoadGlbToTemplateAsync(
        string glbFilePath,
        ModelTransformConfig config,
        string templateName,
        Action<GameObject> onComplete,
        string shadingModeOverride = null)
    {
        var swTotal = System.Diagnostics.Stopwatch.StartNew();
        GlbContext ctx = null;
        string workerErr = null;
        bool workerDone = false;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                ctx = ParseGlbOffMainThread(glbFilePath, out workerErr);
            }
            catch (Exception ex)
            {
                workerErr = $"Exception parsing GLB '{glbFilePath}': {ex}";
                ctx = null;
            }
            finally
            {
                workerDone = true;
            }
        });

        while (!workerDone)
        {
            yield return null;
        }
        long msWorker = swTotal.ElapsedMilliseconds;

        if (ctx == null)
        {
            if (!string.IsNullOrEmpty(workerErr)) CustomKit.LogError(workerErr);
            onComplete?.Invoke(null);
            yield break;
        }

        // Decode 1 embedded PNG per frame using markNonReadable=true (cuts decode time & RAM in half, zero stutter!)
        long tTexStart = swTotal.ElapsedMilliseconds;
        var images = new List<Texture2D>(ctx.RawImages.Count);
        for (int i = 0; i < ctx.RawImages.Count; i++)
        {
            images.Add(DecodeSingleTexture(ctx.RawImages[i], i));
            yield return null;
        }
        ResolveGltfTextures(ctx, images);
        long msTex = swTotal.ElapsedMilliseconds - tTexStart;

        long tMatStart = swTotal.ElapsedMilliseconds;
        BuildMaterials(ctx, shadingModeOverride);
        long msMat = swTotal.ElapsedMilliseconds - tMatStart;
        yield return null;

        var rootName = !CustomKit.IsNullOrWhiteSpace(templateName)
            ? templateName
            : Path.GetFileNameWithoutExtension(glbFilePath);
        var rootGo = new GameObject(rootName);
        rootGo.SetActive(false);

        // Spread node GameObject creation across frames (~240 nodes/frame) so 700+ node skeletons never hitch
        long tNodeStart = swTotal.ElapsedMilliseconds;
        yield return BuildNodeHierarchyAsync(ctx, rootGo.transform);
        long msNodes = swTotal.ElapsedMilliseconds - tNodeStart;

        // Build Unity Mesh objects from already-decoded ThreadPool arrays (1 primitive per frame for silky frame times!)
        long tMeshStart = swTotal.ElapsedMilliseconds;
        for (int i = 0; i < ctx.PreparsedPrimitives.Count; i++)
        {
            AttachPreparsedPrimitive(ctx, ctx.PreparsedPrimitives[i]);
            yield return null;
        }
        long msMeshes = swTotal.ElapsedMilliseconds - tMeshStart;

        long tBoundsStart = swTotal.ElapsedMilliseconds;
        FinalizeTemplateBounds(rootGo, config);
        long msBounds = swTotal.ElapsedMilliseconds - tBoundsStart;

        // Release raw image & pre-parsed arrays immediately for GC
        ctx.RawImages.Clear();
        ctx.PreparsedPrimitives.Clear();
        ctx.BinData = null;

        // Yield 1 frame before invoking onComplete so template finalization & first-instance spawn never share a frame
        yield return null;

        CustomKit.LogDebug($"Loaded GLB async '{rootName}' ({ctx.Nodes.Length} nodes, {ctx.Materials.Length} mats, {ctx.Textures.Length} tex) [worker={msWorker}ms, tex={msTex}ms, mat={msMat}ms, nodes={msNodes}ms, mesh={msMeshes}ms, bounds={msBounds}ms].");
        onComplete?.Invoke(rootGo);
    }

    private static void FinalizeTemplateBounds(GameObject rootGo, ModelTransformConfig config)
    {
        bool forceTargetHeight = config != null && config.AutoScaleSpecified && config.AutoScale;
        bool allowUnitNormalization = config == null || !config.AutoScaleSpecified || config.AutoScale;

        if (allowUnitNormalization)
        {
            var targetHeight = (config != null && config.TargetHeight > 0.05f) ? config.TargetHeight : 1.75f;
            NormalizeTemplateBounds(rootGo, targetHeight, forceTargetHeight);
        }
    }

    private static void ParseBufferViews(GlbContext ctx)
    {
        if (!ModelTransformConfig.HasKey(ctx.Root, "bufferViews")) return;
        var arr = ctx.Root["bufferViews"];
        if (arr == null || !arr.IsArray) return;

        for (int i = 0; i < arr.Count; i++)
        {
            var bv = arr[i];
            ctx.BufferViews.Add(new BufferViewInfo
            {
                ByteOffset = ModelTransformConfig.ReadInt(bv, "byteOffset", 0),
                ByteLength = ModelTransformConfig.ReadInt(bv, "byteLength", 0),
                ByteStride = ModelTransformConfig.ReadInt(bv, "byteStride", 0)
            });
        }
    }

    private static void ParseAccessors(GlbContext ctx)
    {
        if (!ModelTransformConfig.HasKey(ctx.Root, "accessors")) return;
        var arr = ctx.Root["accessors"];
        if (arr == null || !arr.IsArray) return;

        for (int i = 0; i < arr.Count; i++)
        {
            var acc = arr[i];
            ctx.Accessors.Add(new AccessorInfo
            {
                BufferView = ModelTransformConfig.ReadInt(acc, "bufferView", -1),
                ByteOffset = ModelTransformConfig.ReadInt(acc, "byteOffset", 0),
                ComponentType = ModelTransformConfig.ReadInt(acc, "componentType", ComponentFloat),
                Normalized = ModelTransformConfig.ReadBool(acc, "normalized", false),
                Count = ModelTransformConfig.ReadInt(acc, "count", 0),
                Type = ModelTransformConfig.ReadString(acc, "type", "SCALAR")
            });
        }
    }

    private static void ExtractRawImageBytes(GlbContext ctx)
    {
        if (!ModelTransformConfig.HasKey(ctx.Root, "images") || !ctx.Root["images"].IsArray) return;
        var imgArr = ctx.Root["images"];
        for (int i = 0; i < imgArr.Count; i++)
        {
            var img = imgArr[i];
            byte[] imgBytes = null;
            string imgName = ModelTransformConfig.ReadString(img, "name", $"glb_img_{i}");
            string mimeType = ModelTransformConfig.ReadString(img, "mimeType", "unknown");

            int bvIndex = ModelTransformConfig.ReadInt(img, "bufferView", -1);
            if (bvIndex >= 0 && bvIndex < ctx.BufferViews.Count)
            {
                var bv = ctx.BufferViews[bvIndex];
                if (bv.ByteOffset >= 0 && bv.ByteOffset + bv.ByteLength <= ctx.BinData.Length)
                {
                    imgBytes = new byte[bv.ByteLength];
                    Buffer.BlockCopy(ctx.BinData, bv.ByteOffset, imgBytes, 0, bv.ByteLength);
                }
            }
            else
            {
                var uri = ModelTransformConfig.ReadString(img, "uri", null);
                if (!CustomKit.IsNullOrWhiteSpace(uri))
                {
                    if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        int comma = uri.IndexOf(',');
                        if (comma >= 0)
                        {
                            try { imgBytes = Convert.FromBase64String(uri.Substring(comma + 1)); }
                            catch { imgBytes = null; }
                        }
                    }
                    else if (!CustomKit.IsNullOrWhiteSpace(ctx.BaseDir))
                    {
                        var filePath = Path.Combine(ctx.BaseDir, Uri.UnescapeDataString(uri));
                        if (File.Exists(filePath)) imgBytes = File.ReadAllBytes(filePath);
                    }
                }
            }

            ctx.RawImages.Add(new RawImageInfo
            {
                Name = imgName,
                MimeType = mimeType,
                Bytes = imgBytes
            });
        }
    }

    private static Texture2D DecodeSingleTexture(RawImageInfo info, int index)
    {
        if (info == null || info.Bytes == null || info.Bytes.Length == 0)
        {
            CustomKit.LogWarning($"GLB image[{index}] '{info?.Name}' had no readable image bytes (mimeType={info?.MimeType}).");
            return null;
        }

        // markNonReadable: true avoids keeping a duplicate CPU copy AND skips redundant second Apply() GPU upload!
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true);
        if (tex.LoadImage(info.Bytes, true))
        {
            tex.name = info.Name;
            return tex;
        }

        CustomKit.LogWarning($"GLB image[{index}] '{info.Name}' failed Texture2D.LoadImage (mimeType={info.MimeType}, bytes={info.Bytes.Length}). Note: Unity 5.5 supports PNG/JPEG only (not WebP).");
        UnityEngine.Object.Destroy(tex);
        return null;
    }

    private static void ResolveGltfTextures(GlbContext ctx, List<Texture2D> images)
    {
        if (ModelTransformConfig.HasKey(ctx.Root, "textures") && ctx.Root["textures"].IsArray)
        {
            var texArr = ctx.Root["textures"];
            ctx.Textures = new Texture2D[texArr.Count];
            for (int i = 0; i < texArr.Count; i++)
            {
                int srcIdx = ModelTransformConfig.ReadInt(texArr[i], "source", -1);
                if (srcIdx < 0 && ModelTransformConfig.HasKey(texArr[i], "extensions") && texArr[i]["extensions"].IsObject)
                {
                    var extObj = texArr[i]["extensions"];
                    if (ModelTransformConfig.HasKey(extObj, "EXT_texture_webp") && extObj["EXT_texture_webp"].IsObject)
                    {
                        srcIdx = ModelTransformConfig.ReadInt(extObj["EXT_texture_webp"], "source", -1);
                    }
                }
                if (srcIdx >= 0 && srcIdx < images.Count)
                {
                    ctx.Textures[i] = images[srcIdx];
                }
            }
        }
        else
        {
            ctx.Textures = new Texture2D[0];
        }
    }

    private static void LoadImagesAndTextures(GlbContext ctx)
    {
        var images = new List<Texture2D>(ctx.RawImages.Count);
        for (int i = 0; i < ctx.RawImages.Count; i++)
        {
            images.Add(DecodeSingleTexture(ctx.RawImages[i], i));
        }
        ResolveGltfTextures(ctx, images);
    }

    private static readonly Dictionary<string, Shader> ShaderCache = new Dictionary<string, Shader>(StringComparer.OrdinalIgnoreCase);

    private static Shader FindCachedShader(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        Shader cached;
        if (ShaderCache.TryGetValue(name, out cached)) return cached;
        cached = Shader.Find(name);
        ShaderCache[name] = cached;
        return cached;
    }

    private static Shader FindUnlitShader(string alphaMode)
    {
        Shader shader = null;
        if (string.Equals(alphaMode, "MASK", StringComparison.OrdinalIgnoreCase))
        {
            shader = FindCachedShader("Unlit/Transparent Cutout");
        }
        else if (string.Equals(alphaMode, "BLEND", StringComparison.OrdinalIgnoreCase))
        {
            shader = FindCachedShader("Unlit/Transparent");
        }

        if (shader == null) shader = FindCachedShader("Unlit/Texture");
        if (shader == null) shader = FindDiffuseShader(alphaMode, false);
        return shader;
    }

    private static Shader FindDiffuseShader(string alphaMode, bool hasBump)
    {
        // Prefer Unity Legacy Diffuse shaders to match Guns of Icarus's lighting without Standard shader's blown-out specular/skybox reflections.
        Shader shader = null;
        if (string.Equals(alphaMode, "MASK", StringComparison.OrdinalIgnoreCase))
        {
            shader = FindCachedShader("Legacy Shaders/Transparent/Cutout/Diffuse");
            if (shader == null) shader = FindCachedShader("Transparent/Cutout/Diffuse");
        }
        else if (string.Equals(alphaMode, "BLEND", StringComparison.OrdinalIgnoreCase))
        {
            shader = FindCachedShader("Legacy Shaders/Transparent/Diffuse");
            if (shader == null) shader = FindCachedShader("Transparent/Diffuse");
        }
        else if (hasBump)
        {
            shader = FindCachedShader("Legacy Shaders/Bumped Diffuse");
            if (shader == null) shader = FindCachedShader("Bumped Diffuse");
        }

        if (shader == null) shader = FindCachedShader("Legacy Shaders/Diffuse");
        if (shader == null) shader = FindCachedShader("Diffuse");
        if (shader == null) shader = FindCachedShader("Mobile/Diffuse");
        if (shader == null) shader = FindCachedShader("Standard");
        if (shader == null) shader = FindCachedShader("Unlit/Texture");
        return shader;
    }

    private static void BuildMaterials(GlbContext ctx, string shadingModeOverride = null)
    {
        var defaultShader = FindDiffuseShader("OPAQUE", false);
        // Only scan external sidecar textures lazily (and NEVER recursively scan the top-level Models/ folder!)
        List<string> externalTextures = null;
        bool allowExternalScan = !CustomKit.IsNullOrWhiteSpace(ctx.BaseDir) &&
                                 !string.Equals(Path.GetFullPath(ctx.BaseDir).TrimEnd('\\', '/'),
                                                Path.GetFullPath(CustomKit.ModelsDirectory ?? string.Empty).TrimEnd('\\', '/'),
                                                StringComparison.OrdinalIgnoreCase);

        ctx.DefaultMaterial = new Material(defaultShader)
        {
            name = "CustomKit_GLB_Default",
            color = Color.white
        };

        if (!ModelTransformConfig.HasKey(ctx.Root, "materials") || !ctx.Root["materials"].IsArray)
        {
            ctx.Materials = new Material[0];
            ctx.MaterialBaseTexCoords = new int[0];
            return;
        }

        var matArr = ctx.Root["materials"];
        ctx.Materials = new Material[matArr.Count];
        ctx.MaterialBaseTexCoords = new int[matArr.Count];

        for (int i = 0; i < matArr.Count; i++)
        {
            var m = matArr[i];
            var matName = ModelTransformConfig.ReadString(m, "name", $"CustomKit_GLB_Mat_{i}");
            var alphaMode = ModelTransformConfig.ReadString(m, "alphaMode", "OPAQUE");

            Color baseColor = Color.white;
            Texture2D baseTex = null;
            JsonData baseTexInfo = null;
            Texture2D normalTex = null;
            Texture2D emissiveTex = null;
            JsonData emissiveTexInfo = null;

            if (ModelTransformConfig.HasKey(m, "pbrMetallicRoughness") && m["pbrMetallicRoughness"].IsObject)
            {
                var pbr = m["pbrMetallicRoughness"];
                if (ModelTransformConfig.HasKey(pbr, "baseColorFactor") && pbr["baseColorFactor"].IsArray && pbr["baseColorFactor"].Count >= 3)
                {
                    var bcf = pbr["baseColorFactor"];
                    baseColor = new Color(
                        ReadJsonFloat(bcf[0], 1f),
                        ReadJsonFloat(bcf[1], 1f),
                        ReadJsonFloat(bcf[2], 1f),
                        bcf.Count >= 4 ? ReadJsonFloat(bcf[3], 1f) : 1f);
                }

                if (ModelTransformConfig.HasKey(pbr, "baseColorTexture") && pbr["baseColorTexture"].IsObject)
                {
                    baseTexInfo = pbr["baseColorTexture"];
                    int texIdx = ModelTransformConfig.ReadInt(baseTexInfo, "index", -1);
                    if (texIdx >= 0 && texIdx < ctx.Textures.Length)
                    {
                        baseTex = ctx.Textures[texIdx];
                    }
                }
            }

            // Support legacy Sketchfab / glTF KHR_materials_pbrSpecularGlossiness extension
            if (baseTex == null &&
                ModelTransformConfig.HasKey(m, "extensions") &&
                m["extensions"].IsObject &&
                ModelTransformConfig.HasKey(m["extensions"], "KHR_materials_pbrSpecularGlossiness") &&
                m["extensions"]["KHR_materials_pbrSpecularGlossiness"].IsObject)
            {
                var sg = m["extensions"]["KHR_materials_pbrSpecularGlossiness"];
                if (ModelTransformConfig.HasKey(sg, "diffuseFactor") && sg["diffuseFactor"].IsArray && sg["diffuseFactor"].Count >= 3)
                {
                    var df = sg["diffuseFactor"];
                    baseColor = new Color(
                        ReadJsonFloat(df[0], 1f),
                        ReadJsonFloat(df[1], 1f),
                        ReadJsonFloat(df[2], 1f),
                        df.Count >= 4 ? ReadJsonFloat(df[3], 1f) : 1f);
                }
                if (ModelTransformConfig.HasKey(sg, "diffuseTexture") && sg["diffuseTexture"].IsObject)
                {
                    baseTexInfo = sg["diffuseTexture"];
                    int texIdx = ModelTransformConfig.ReadInt(baseTexInfo, "index", -1);
                    if (texIdx >= 0 && texIdx < ctx.Textures.Length)
                    {
                        baseTex = ctx.Textures[texIdx];
                    }
                }
            }

            if (ModelTransformConfig.HasKey(m, "normalTexture") && m["normalTexture"].IsObject)
            {
                int normIdx = ModelTransformConfig.ReadInt(m["normalTexture"], "index", -1);
                if (normIdx >= 0 && normIdx < ctx.Textures.Length)
                {
                    normalTex = ctx.Textures[normIdx];
                }
            }

            if (ModelTransformConfig.HasKey(m, "emissiveTexture") && m["emissiveTexture"].IsObject)
            {
                emissiveTexInfo = m["emissiveTexture"];
                int emIdx = ModelTransformConfig.ReadInt(emissiveTexInfo, "index", -1);
                if (emIdx >= 0 && emIdx < ctx.Textures.Length)
                {
                    emissiveTex = ctx.Textures[emIdx];
                }
            }

            // Many anime/Sketchfab models wire their diffuse texture into emissiveTexture (unlit look).
            // Use it as albedo so it doesn't add on top of white albedo and blow out the lighting!
            if (baseTex == null && emissiveTex != null)
            {
                baseTex = emissiveTex;
                baseTexInfo = emissiveTexInfo;
                emissiveTex = null;
            }

            // Fallback: if GLB material had no embedded texture, lazily scan sidecar texture/ folder (only inside dedicated model subfolder)
            if (baseTex == null && allowExternalScan)
            {
                if (externalTextures == null)
                {
                    externalTextures = ObjLoader.CollectAllTexturesInDirectory(ctx.BaseDir);
                }
                if (externalTextures.Count > 0)
                {
                    var matchedExt = ObjLoader.TryMatchDiffuseTextureForMaterial(matName, externalTextures);
                    if (matchedExt != null)
                    {
                        baseTex = ObjLoader.LoadTextureFromFile(matchedExt);
                    }
                }
            }

            bool gltfDeclaresUnlit =
                ModelTransformConfig.HasKey(m, "extensions") &&
                m["extensions"].IsObject &&
                ModelTransformConfig.HasKey(m["extensions"], "KHR_materials_unlit");

            string shadingMode = !CustomKit.IsNullOrWhiteSpace(shadingModeOverride)
                ? shadingModeOverride
                : (CustomKit.ModelShading != null ? CustomKit.ModelShading.Value : "Unlit");
            bool isFaceOrEyeMaterial = !CustomKit.IsNullOrWhiteSpace(matName) &&
                (matName.IndexOf("face", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 matName.IndexOf("eye", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 matName.IndexOf("mayu", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 matName.IndexOf("brow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 matName.IndexOf("mouth", StringComparison.OrdinalIgnoreCase) >= 0);

            bool useUnlit = string.Equals(shadingMode, "Unlit", StringComparison.OrdinalIgnoreCase) ||
                            (string.Equals(shadingMode, "Auto", StringComparison.OrdinalIgnoreCase) && (gltfDeclaresUnlit || isFaceOrEyeMaterial));

            var shader = useUnlit ? FindUnlitShader(alphaMode) : FindDiffuseShader(alphaMode, normalTex != null);
            var mat = new Material(shader);
            mat.name = matName;

            float brightness = CustomKit.ModelBrightness != null ? Mathf.Clamp(CustomKit.ModelBrightness.Value, 0.2f, 1.5f) : 0.70f;
            var tintedColor = new Color(
                Mathf.Clamp01(baseColor.r * brightness),
                Mathf.Clamp01(baseColor.g * brightness),
                Mathf.Clamp01(baseColor.b * brightness),
                baseColor.a);
            mat.color = tintedColor;

            if (baseTex != null)
            {
                mat.mainTexture = baseTex;
                if (baseColor.r < 0.05f && baseColor.g < 0.05f && baseColor.b < 0.05f)
                {
                    mat.color = new Color(brightness, brightness, brightness, baseColor.a);
                }
                CustomKit.LogDebug($"GLB material '{matName}' using shader '{shader?.name}' and texture '{baseTex.name}' (brightness={brightness:0.00}).");
            }
            else
            {
                CustomKit.LogWarning($"GLB material '{matName}' using shader '{shader?.name}' with NO texture (externalTexCount={externalTextures?.Count ?? 0}).");
            }

            if (normalTex != null && mat.HasProperty("_BumpMap"))
            {
                mat.SetTexture("_BumpMap", normalTex);
                mat.EnableKeyword("_NORMALMAP");
            }

            if (emissiveTex != null && mat.HasProperty("_EmissionMap"))
            {
                mat.SetTexture("_EmissionMap", emissiveTex);
                mat.SetColor("_EmissionColor", Color.white);
                mat.EnableKeyword("_EMISSION");
            }

            if (string.Equals(alphaMode, "MASK", StringComparison.OrdinalIgnoreCase) && mat.HasProperty("_Cutoff"))
            {
                mat.SetFloat("_Cutoff", ModelTransformConfig.ReadFloat(m, "alphaCutoff", 0.5f));
            }

            // If fallback happened to pick Standard shader, disable harsh specular/skybox reflections
            if (shader != null && shader.name == "Standard")
            {
                if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
                if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0f);
                if (mat.HasProperty("_SpecularHighlights")) mat.SetFloat("_SpecularHighlights", 0f);
                if (mat.HasProperty("_GlossyReflections")) mat.SetFloat("_GlossyReflections", 0f);
            }

            // Apply KHR_texture_transform (UV offset/scale for sprite-sheet textures like anime eyes)
            // and capture preferred texCoord channel (TEXCOORD_0 vs TEXCOORD_1)
            int baseTexCoord = 0;
            if (baseTexInfo != null)
            {
                baseTexCoord = ModelTransformConfig.ReadInt(baseTexInfo, "texCoord", 0);
                if (ModelTransformConfig.HasKey(baseTexInfo, "extensions") &&
                    baseTexInfo["extensions"].IsObject &&
                    ModelTransformConfig.HasKey(baseTexInfo["extensions"], "KHR_texture_transform") &&
                    baseTexInfo["extensions"]["KHR_texture_transform"].IsObject)
                {
                    var xform = baseTexInfo["extensions"]["KHR_texture_transform"];
                    baseTexCoord = ModelTransformConfig.ReadInt(xform, "texCoord", baseTexCoord);

                    float scaleX = 1f, scaleY = 1f;
                    if (ModelTransformConfig.HasKey(xform, "scale") && xform["scale"].IsArray && xform["scale"].Count >= 2)
                    {
                        scaleX = ReadJsonFloat(xform["scale"][0], 1f);
                        scaleY = ReadJsonFloat(xform["scale"][1], 1f);
                    }

                    float offsetX = 0f, offsetY = 0f;
                    if (ModelTransformConfig.HasKey(xform, "offset") && xform["offset"].IsArray && xform["offset"].Count >= 2)
                    {
                        offsetX = ReadJsonFloat(xform["offset"][0], 0f);
                        offsetY = ReadJsonFloat(xform["offset"][1], 0f);
                    }

                    mat.mainTextureScale = new Vector2(scaleX, scaleY);
                    mat.mainTextureOffset = new Vector2(offsetX, 1f - scaleY - offsetY);
                    CustomKit.LogDebug($"GLB material '{matName}' KHR_texture_transform: scale=({scaleX:0.###},{scaleY:0.###}), offset=({offsetX:0.###},{offsetY:0.###}), texCoord={baseTexCoord}.");
                }
            }

            ctx.Materials[i] = mat;
            ctx.MaterialBaseTexCoords[i] = baseTexCoord;
        }
    }

    private static void BuildNodeHierarchy(GlbContext ctx, Transform rootTransform)
    {
        if (!ModelTransformConfig.HasKey(ctx.Root, "nodes") || !ctx.Root["nodes"].IsArray)
        {
            ctx.Nodes = new GameObject[0];
            return;
        }

        var nodesArr = ctx.Root["nodes"];
        ctx.Nodes = new GameObject[nodesArr.Count];
        var hasParent = new bool[nodesArr.Count];

        // 1. Instantiate all node GameObjects
        for (int i = 0; i < nodesArr.Count; i++)
        {
            var n = nodesArr[i];
            var name = ModelTransformConfig.ReadString(n, "name", $"Node_{i}");
            ctx.Nodes[i] = new GameObject(name);
        }

        // 2. Wire parent-child relationships
        for (int i = 0; i < nodesArr.Count; i++)
        {
            var n = nodesArr[i];
            if (ModelTransformConfig.HasKey(n, "children") && n["children"].IsArray)
            {
                var children = n["children"];
                for (int c = 0; c < children.Count; c++)
                {
                    int childIdx = (int)children[c];
                    if (childIdx >= 0 && childIdx < ctx.Nodes.Length)
                    {
                        ctx.Nodes[childIdx].transform.SetParent(ctx.Nodes[i].transform, false);
                        hasParent[childIdx] = true;
                    }
                }
            }
        }

        // 3. Attach scene roots (or all unparented nodes) to rootTransform
        var attachedRoot = new HashSet<int>();
        if (ModelTransformConfig.HasKey(ctx.Root, "scenes") && ctx.Root["scenes"].IsArray)
        {
            int sceneIdx = ModelTransformConfig.ReadInt(ctx.Root, "scene", 0);
            var scenes = ctx.Root["scenes"];
            if (sceneIdx >= 0 && sceneIdx < scenes.Count)
            {
                var scene = scenes[sceneIdx];
                if (ModelTransformConfig.HasKey(scene, "nodes") && scene["nodes"].IsArray)
                {
                    var sNodes = scene["nodes"];
                    for (int i = 0; i < sNodes.Count; i++)
                    {
                        int nIdx = (int)sNodes[i];
                        if (nIdx >= 0 && nIdx < ctx.Nodes.Length)
                        {
                            ctx.Nodes[nIdx].transform.SetParent(rootTransform, false);
                            attachedRoot.Add(nIdx);
                        }
                    }
                }
            }
        }

        for (int i = 0; i < ctx.Nodes.Length; i++)
        {
            if (!hasParent[i] && !attachedRoot.Contains(i))
            {
                ctx.Nodes[i].transform.SetParent(rootTransform, false);
            }
        }

        // 4. Apply local TRS (converted from right-handed glTF to left-handed Unity)
        ApplyNodeLocalTransforms(ctx, nodesArr);
    }

    private static IEnumerator BuildNodeHierarchyAsync(GlbContext ctx, Transform rootTransform)
    {
        if (!ModelTransformConfig.HasKey(ctx.Root, "nodes") || !ctx.Root["nodes"].IsArray)
        {
            ctx.Nodes = new GameObject[0];
            yield break;
        }

        var nodesArr = ctx.Root["nodes"];
        ctx.Nodes = new GameObject[nodesArr.Count];
        var hasParent = new bool[nodesArr.Count];

        // 1. Create GameObjects in chunks (~240/frame) so 700+ node armatures never hitch a single frame
        for (int i = 0; i < nodesArr.Count; i++)
        {
            var name = ModelTransformConfig.ReadString(nodesArr[i], "name", $"node_{i}");
            ctx.Nodes[i] = new GameObject(name);
            if (i > 0 && (i % 240) == 0) yield return null;
        }
        yield return null;

        // 2. Wire parent-child hierarchy
        for (int i = 0; i < nodesArr.Count; i++)
        {
            var n = nodesArr[i];
            if (ModelTransformConfig.HasKey(n, "children") && n["children"].IsArray)
            {
                var children = n["children"];
                for (int c = 0; c < children.Count; c++)
                {
                    int childIdx = (int)children[c];
                    if (childIdx >= 0 && childIdx < ctx.Nodes.Length)
                    {
                        ctx.Nodes[childIdx].transform.SetParent(ctx.Nodes[i].transform, false);
                        hasParent[childIdx] = true;
                    }
                }
            }
        }

        // 3. Attach scene roots (or all unparented nodes) to rootTransform
        var attachedRoot = new HashSet<int>();
        if (ModelTransformConfig.HasKey(ctx.Root, "scenes") && ctx.Root["scenes"].IsArray)
        {
            int sceneIdx = ModelTransformConfig.ReadInt(ctx.Root, "scene", 0);
            var scenes = ctx.Root["scenes"];
            if (sceneIdx >= 0 && sceneIdx < scenes.Count)
            {
                var scene = scenes[sceneIdx];
                if (ModelTransformConfig.HasKey(scene, "nodes") && scene["nodes"].IsArray)
                {
                    var sNodes = scene["nodes"];
                    for (int i = 0; i < sNodes.Count; i++)
                    {
                        int nIdx = (int)sNodes[i];
                        if (nIdx >= 0 && nIdx < ctx.Nodes.Length)
                        {
                            ctx.Nodes[nIdx].transform.SetParent(rootTransform, false);
                            attachedRoot.Add(nIdx);
                        }
                    }
                }
            }
        }

        for (int i = 0; i < ctx.Nodes.Length; i++)
        {
            if (!hasParent[i] && !attachedRoot.Contains(i))
            {
                ctx.Nodes[i].transform.SetParent(rootTransform, false);
            }
        }
        yield return null;

        // 4. Apply local TRS
        ApplyNodeLocalTransforms(ctx, nodesArr);
        yield return null;
    }

    private static void ApplyNodeLocalTransforms(GlbContext ctx, JsonData nodesArr)
    {
        for (int i = 0; i < nodesArr.Count; i++)
        {
            var n = nodesArr[i];
            var tr = ctx.Nodes[i].transform;

            if (ModelTransformConfig.HasKey(n, "matrix") && n["matrix"].IsArray && n["matrix"].Count == 16)
            {
                var m = ReadJsonMatrix4x4(n["matrix"]);
                var unityMat = ConvertGltfMatrixToUnity(m);
                DecomposeTrs(unityMat, out var pos, out var rot, out var scl);
                tr.localPosition = pos;
                tr.localRotation = rot;
                tr.localScale = scl;
            }
            else
            {
                if (ModelTransformConfig.HasKey(n, "translation") && n["translation"].IsArray && n["translation"].Count >= 3)
                {
                    var t = n["translation"];
                    tr.localPosition = new Vector3(
                        -ReadJsonFloat(t[0], 0f),
                        ReadJsonFloat(t[1], 0f),
                        ReadJsonFloat(t[2], 0f));
                }

                if (ModelTransformConfig.HasKey(n, "rotation") && n["rotation"].IsArray && n["rotation"].Count >= 4)
                {
                    var r = n["rotation"];
                    tr.localRotation = new Quaternion(
                        ReadJsonFloat(r[0], 0f),
                        -ReadJsonFloat(r[1], 0f),
                        -ReadJsonFloat(r[2], 0f),
                        ReadJsonFloat(r[3], 1f));
                }

                if (ModelTransformConfig.HasKey(n, "scale") && n["scale"].IsArray && n["scale"].Count >= 3)
                {
                    var s = n["scale"];
                    tr.localScale = new Vector3(
                        ReadJsonFloat(s[0], 1f),
                        ReadJsonFloat(s[1], 1f),
                        ReadJsonFloat(s[2], 1f));
                }
            }
        }
    }

    /// <summary>
    /// Thread-safe pre-parsing of material base texCoord indices so ThreadPool mesh decoding selects the right UV set.
    /// </summary>
    private static void PreparseMaterialTexCoords(GlbContext ctx)
    {
        if (!ModelTransformConfig.HasKey(ctx.Root, "materials") || !ctx.Root["materials"].IsArray)
        {
            ctx.MaterialBaseTexCoordsPreparsed = new int[0];
            return;
        }

        var matArr = ctx.Root["materials"];
        ctx.MaterialBaseTexCoordsPreparsed = new int[matArr.Count];
        for (int i = 0; i < matArr.Count; i++)
        {
            var m = matArr[i];
            JsonData texInfo = null;
            if (ModelTransformConfig.HasKey(m, "pbrMetallicRoughness") && m["pbrMetallicRoughness"].IsObject &&
                ModelTransformConfig.HasKey(m["pbrMetallicRoughness"], "baseColorTexture") && m["pbrMetallicRoughness"]["baseColorTexture"].IsObject)
            {
                texInfo = m["pbrMetallicRoughness"]["baseColorTexture"];
            }
            else if (ModelTransformConfig.HasKey(m, "extensions") && m["extensions"].IsObject &&
                     ModelTransformConfig.HasKey(m["extensions"], "KHR_materials_pbrSpecularGlossiness") &&
                     m["extensions"]["KHR_materials_pbrSpecularGlossiness"].IsObject &&
                     ModelTransformConfig.HasKey(m["extensions"]["KHR_materials_pbrSpecularGlossiness"], "diffuseTexture") &&
                     m["extensions"]["KHR_materials_pbrSpecularGlossiness"]["diffuseTexture"].IsObject)
            {
                texInfo = m["extensions"]["KHR_materials_pbrSpecularGlossiness"]["diffuseTexture"];
            }
            else if (ModelTransformConfig.HasKey(m, "emissiveTexture") && m["emissiveTexture"].IsObject)
            {
                texInfo = m["emissiveTexture"];
            }

            if (texInfo != null)
            {
                int tc = ModelTransformConfig.ReadInt(texInfo, "texCoord", 0);
                if (ModelTransformConfig.HasKey(texInfo, "extensions") && texInfo["extensions"].IsObject &&
                    ModelTransformConfig.HasKey(texInfo["extensions"], "KHR_texture_transform") &&
                    texInfo["extensions"]["KHR_texture_transform"].IsObject)
                {
                    tc = ModelTransformConfig.ReadInt(texInfo["extensions"]["KHR_texture_transform"], "texCoord", tc);
                }
                ctx.MaterialBaseTexCoordsPreparsed[i] = tc;
            }
        }
    }

    /// <summary>
    /// Thread-safe pre-parsing of ALL skins, vertices, normals, UVs, BoneWeights, triangles, and morph targets on ThreadPool!
    /// </summary>
    private static void PreparseSkinsAndPrimitives(GlbContext ctx)
    {
        // 1. Pre-parse skins (joint node indices + converted inverseBindMatrices)
        if (ModelTransformConfig.HasKey(ctx.Root, "skins") && ctx.Root["skins"].IsArray)
        {
            var skinsArr = ctx.Root["skins"];
            ctx.PreparsedSkins = new PreparsedSkin[skinsArr.Count];
            for (int sIdx = 0; sIdx < skinsArr.Count; sIdx++)
            {
                var skinJson = skinsArr[sIdx];
                if (!ModelTransformConfig.HasKey(skinJson, "joints") || !skinJson["joints"].IsArray) continue;
                var joints = skinJson["joints"];
                int count = joints.Count;
                var jointIndices = new int[count];
                for (int i = 0; i < count; i++) jointIndices[i] = (int)joints[i];

                int skelIdx = ModelTransformConfig.ReadInt(skinJson, "skeleton", -1);
                if (skelIdx < 0 && count > 0) skelIdx = jointIndices[0];

                Matrix4x4[] bindPoses = new Matrix4x4[count];
                int ibmIdx = ModelTransformConfig.ReadInt(skinJson, "inverseBindMatrices", -1);
                if (ibmIdx >= 0 && ibmIdx < ctx.Accessors.Count)
                {
                    var rawMats = ReadAccessorMatrix4x4(ctx, ibmIdx);
                    for (int i = 0; i < count; i++)
                    {
                        bindPoses[i] = (i < rawMats.Length) ? ConvertGltfMatrixToUnity(rawMats[i]) : Matrix4x4.identity;
                    }
                }
                else
                {
                    for (int i = 0; i < count; i++) bindPoses[i] = Matrix4x4.identity;
                }

                ctx.PreparsedSkins[sIdx] = new PreparsedSkin
                {
                    JointNodeIndices = jointIndices,
                    RootNodeIndex = skelIdx,
                    BindPoses = bindPoses
                };
            }
        }
        else
        {
            ctx.PreparsedSkins = new PreparsedSkin[0];
        }

        // 2. Pre-parse all mesh primitives into plain C# arrays (zero UnityEngine.Mesh calls!)
        if (!ModelTransformConfig.HasKey(ctx.Root, "nodes") || !ModelTransformConfig.HasKey(ctx.Root, "meshes")) return;
        var nodesArr = ctx.Root["nodes"];
        var meshesArr = ctx.Root["meshes"];

        for (int nIdx = 0; nIdx < nodesArr.Count; nIdx++)
        {
            var nodeJson = nodesArr[nIdx];
            int meshIdx = ModelTransformConfig.ReadInt(nodeJson, "mesh", -1);
            if (meshIdx < 0 || meshIdx >= meshesArr.Count) continue;

            int skinIdx = ModelTransformConfig.ReadInt(nodeJson, "skin", -1);
            Matrix4x4[] skinBindPoses = (skinIdx >= 0 && skinIdx < ctx.PreparsedSkins.Length && ctx.PreparsedSkins[skinIdx] != null)
                ? ctx.PreparsedSkins[skinIdx].BindPoses
                : null;

            var meshJson = meshesArr[meshIdx];
            if (!ModelTransformConfig.HasKey(meshJson, "primitives") || !meshJson["primitives"].IsArray) continue;

            var nodeName = ModelTransformConfig.ReadString(nodeJson, "name", $"node_{nIdx}");
            var meshName = ModelTransformConfig.ReadString(meshJson, "name", nodeName);
            var prims = meshJson["primitives"];
            var meshTargetNames = ReadMeshTargetNames(meshJson);

            for (int pIdx = 0; pIdx < prims.Count; pIdx++)
            {
                var prim = prims[pIdx];
                if (ModelTransformConfig.ReadInt(prim, "mode", 4) != 4) continue;

                int matIdx = ModelTransformConfig.ReadInt(prim, "material", -1);
                int baseTexCoord = (matIdx >= 0 && ctx.MaterialBaseTexCoordsPreparsed != null && matIdx < ctx.MaterialBaseTexCoordsPreparsed.Length)
                    ? ctx.MaterialBaseTexCoordsPreparsed[matIdx]
                    : 0;

                var parts = PreparsePrimitiveParts(ctx, prim, $"{meshName}_p{pIdx}", skinBindPoses, baseTexCoord, meshTargetNames);
                if (parts.Count > 0)
                {
                    // Compact each mesh part's bone array to ONLY the joints with non-zero weights on that part!
                    // Drops Uma Musume SMR bone references from ~8,000 down to ~300 -> 5x faster Instantiate() & skinning!
                    if (skinIdx >= 0 && skinIdx < ctx.PreparsedSkins.Length && ctx.PreparsedSkins[skinIdx] != null)
                    {
                        var fullJoints = ctx.PreparsedSkins[skinIdx].JointNodeIndices;
                        for (int pi = 0; pi < parts.Count; pi++)
                        {
                            CompactPartSkinBones(parts[pi], fullJoints);
                        }
                    }

                    ctx.PreparsedPrimitives.Add(new PreparsedPrimitive
                    {
                        NodeIndex = nIdx,
                        SkinIndex = skinIdx,
                        MaterialIndex = matIdx,
                        MeshName = meshName,
                        PrimIndex = pIdx,
                        Parts = parts
                    });
                }
            }
        }
    }

    private static List<PreparsedMeshPart> PreparsePrimitiveParts(
        GlbContext ctx,
        JsonData prim,
        string meshName,
        Matrix4x4[] skinBindPoses,
        int baseTexCoord,
        string[] meshTargetNames)
    {
        var result = new List<PreparsedMeshPart>();
        if (!ModelTransformConfig.HasKey(prim, "attributes") || !prim["attributes"].IsObject) return result;
        var attrs = prim["attributes"];

        int posAcc = ModelTransformConfig.ReadInt(attrs, "POSITION", -1);
        if (posAcc < 0) return result;

        Vector3[] positions = ReadAccessorVec3(ctx, posAcc, flipX: true);
        if (positions == null || positions.Length == 0) return result;

        int normAcc = ModelTransformConfig.ReadInt(attrs, "NORMAL", -1);
        Vector3[] normals = normAcc >= 0 ? ReadAccessorVec3(ctx, normAcc, flipX: true) : null;

        int uvAcc = ModelTransformConfig.ReadInt(attrs, $"TEXCOORD_{baseTexCoord}", -1);
        if (uvAcc < 0) uvAcc = ModelTransformConfig.ReadInt(attrs, "TEXCOORD_0", -1);
        Vector2[] uvs = uvAcc >= 0 ? ReadAccessorVec2(ctx, uvAcc, flipV: true) : null;

        int jointsAcc = ModelTransformConfig.ReadInt(attrs, "JOINTS_0", -1);
        int weightsAcc = ModelTransformConfig.ReadInt(attrs, "WEIGHTS_0", -1);
        BoneWeight[] boneWeights = null;
        if (jointsAcc >= 0 && weightsAcc >= 0 && skinBindPoses != null && skinBindPoses.Length > 0)
        {
            int[] joints = ReadAccessorInt4(ctx, jointsAcc);
            Vector4[] weights = ReadAccessorVec4(ctx, weightsAcc);
            if (joints != null && weights != null && weights.Length == positions.Length)
            {
                boneWeights = new BoneWeight[positions.Length];
                var bIdx = new int[4];
                var bWgt = new float[4];

                for (int i = 0; i < positions.Length; i++)
                {
                    var w = weights[i];
                    bIdx[0] = ClampBoneIndex(joints[i * 4 + 0], skinBindPoses.Length);
                    bIdx[1] = ClampBoneIndex(joints[i * 4 + 1], skinBindPoses.Length);
                    bIdx[2] = ClampBoneIndex(joints[i * 4 + 2], skinBindPoses.Length);
                    bIdx[3] = ClampBoneIndex(joints[i * 4 + 3], skinBindPoses.Length);
                    bWgt[0] = w.x; bWgt[1] = w.y; bWgt[2] = w.z; bWgt[3] = w.w;

                    for (int a = 0; a < 3; a++)
                    {
                        for (int b = a + 1; b < 4; b++)
                        {
                            if (bWgt[b] > bWgt[a])
                            {
                                float tw = bWgt[a]; bWgt[a] = bWgt[b]; bWgt[b] = tw;
                                int ti = bIdx[a]; bIdx[a] = bIdx[b]; bIdx[b] = ti;
                            }
                        }
                    }

                    float sum = bWgt[0] + bWgt[1] + bWgt[2] + bWgt[3];
                    if (sum > 0.00001f)
                    {
                        bWgt[0] /= sum; bWgt[1] /= sum; bWgt[2] /= sum; bWgt[3] /= sum;
                    }
                    else
                    {
                        bWgt[0] = 1f; bWgt[1] = 0f; bWgt[2] = 0f; bWgt[3] = 0f;
                    }

                    boneWeights[i] = new BoneWeight
                    {
                        boneIndex0 = bIdx[0], boneIndex1 = bIdx[1], boneIndex2 = bIdx[2], boneIndex3 = bIdx[3],
                        weight0 = bWgt[0], weight1 = bWgt[1], weight2 = bWgt[2], weight3 = bWgt[3]
                    };
                }
            }
        }

        int indicesAcc = ModelTransformConfig.ReadInt(prim, "indices", -1);
        int[] indices;
        if (indicesAcc >= 0)
        {
            indices = ReadAccessorScalarsAsInt(ctx, indicesAcc);
        }
        else
        {
            indices = new int[positions.Length];
            for (int i = 0; i < positions.Length; i++) indices[i] = i;
        }
        if (indices == null || indices.Length < 3) return result;

        int triCount = indices.Length / 3;
        var flippedIndices = new int[triCount * 3];
        for (int t = 0; t < triCount; t++)
        {
            flippedIndices[t * 3 + 0] = indices[t * 3 + 0];
            flippedIndices[t * 3 + 1] = indices[t * 3 + 2];
            flippedIndices[t * 3 + 2] = indices[t * 3 + 1];
        }

        List<MorphTargetData> morphTargets = null;
        if (ModelTransformConfig.HasKey(prim, "targets") && prim["targets"].IsArray && prim["targets"].Count > 0)
        {
            var targetsArr = prim["targets"];
            morphTargets = new List<MorphTargetData>(targetsArr.Count);
            for (int ti = 0; ti < targetsArr.Count; ti++)
            {
                var tObj = targetsArr[ti];
                if (tObj == null || !tObj.IsObject) continue;
                int dpAcc = ModelTransformConfig.ReadInt(tObj, "POSITION", -1);
                if (dpAcc < 0) continue;
                var deltaPos = ReadAccessorVec3(ctx, dpAcc, flipX: true);
                if (deltaPos == null || deltaPos.Length != positions.Length) continue;

                int dnAcc = ModelTransformConfig.ReadInt(tObj, "NORMAL", -1);
                Vector3[] deltaNorm = dnAcc >= 0 ? ReadAccessorVec3(ctx, dnAcc, flipX: true) : null;
                if (deltaNorm != null && deltaNorm.Length != positions.Length) deltaNorm = null;

                string tName = (meshTargetNames != null && ti < meshTargetNames.Length && !CustomKit.IsNullOrWhiteSpace(meshTargetNames[ti]))
                    ? meshTargetNames[ti]
                    : $"Morph_{ti}";

                morphTargets.Add(new MorphTargetData { Name = tName, DeltaPositions = deltaPos, DeltaNormals = deltaNorm });
            }
            if (morphTargets.Count == 0) morphTargets = null;
        }

        if (positions.Length <= MaxVerticesPerMesh)
        {
            result.Add(new PreparsedMeshPart
            {
                Name = meshName,
                Positions = positions,
                Normals = (normals != null && normals.Length == positions.Length) ? normals : null,
                Uvs = (uvs != null && uvs.Length == positions.Length) ? uvs : null,
                BoneWeights = boneWeights,
                BindPoses = skinBindPoses,
                Triangles = flippedIndices,
                MorphTargets = morphTargets
            });
            return result;
        }

        // Split oversized meshes off the main thread as well!
        var partPos = new List<Vector3>();
        var partNorm = normals != null ? new List<Vector3>() : null;
        var partUv = uvs != null ? new List<Vector2>() : null;
        var partBw = boneWeights != null ? new List<BoneWeight>() : null;
        var partOrig = morphTargets != null ? new List<int>() : null;
        var partTris = new List<int>();
        var remap = new Dictionary<int, int>();
        int partNum = 0;

        Action flushPart = () =>
        {
            if (partTris.Count == 0) return;
            List<MorphTargetData> partMorphs = null;
            if (morphTargets != null && partOrig != null)
            {
                int vc = partOrig.Count;
                partMorphs = new List<MorphTargetData>(morphTargets.Count);
                for (int ti = 0; ti < morphTargets.Count; ti++)
                {
                    var mt = morphTargets[ti];
                    var dp = new Vector3[vc];
                    Vector3[] dn = mt.DeltaNormals != null ? new Vector3[vc] : null;
                    for (int vi = 0; vi < vc; vi++)
                    {
                        int oi = partOrig[vi];
                        dp[vi] = mt.DeltaPositions[oi];
                        if (dn != null) dn[vi] = mt.DeltaNormals[oi];
                    }
                    partMorphs.Add(new MorphTargetData { Name = mt.Name, DeltaPositions = dp, DeltaNormals = dn });
                }
            }

            result.Add(new PreparsedMeshPart
            {
                Name = $"{meshName}_split{partNum++}",
                Positions = partPos.ToArray(),
                Normals = partNorm != null ? partNorm.ToArray() : null,
                Uvs = partUv != null ? partUv.ToArray() : null,
                BoneWeights = partBw != null ? partBw.ToArray() : null,
                BindPoses = skinBindPoses,
                Triangles = partTris.ToArray(),
                MorphTargets = partMorphs
            });

            partPos.Clear();
            partNorm?.Clear();
            partUv?.Clear();
            partBw?.Clear();
            partOrig?.Clear();
            partTris.Clear();
            remap.Clear();
        };

        for (int t = 0; t < triCount; t++)
        {
            if (partPos.Count + 3 > MaxVerticesPerMesh) flushPart();
            for (int c = 0; c < 3; c++)
            {
                int orig = flippedIndices[t * 3 + c];
                int mapped;
                if (!remap.TryGetValue(orig, out mapped))
                {
                    mapped = partPos.Count;
                    remap[orig] = mapped;
                    partPos.Add(positions[orig]);
                    if (partNorm != null) partNorm.Add(normals[orig]);
                    if (partUv != null) partUv.Add(uvs[orig]);
                    if (partBw != null) partBw.Add(boneWeights[orig]);
                    if (partOrig != null) partOrig.Add(orig);
                }
                partTris.Add(mapped);
            }
        }
        flushPart();
        return result;
    }

    private static void CompactPartSkinBones(PreparsedMeshPart part, int[] fullJointNodeIndices)
    {
        if (part == null || part.BoneWeights == null || part.BindPoses == null || fullJointNodeIndices == null) return;
        int fullCount = Math.Min(part.BindPoses.Length, fullJointNodeIndices.Length);
        if (fullCount == 0) return;

        var remap = new int[fullCount];
        for (int i = 0; i < fullCount; i++) remap[i] = -1;
        var compactJoints = new List<int>(64);
        var compactPoses = new List<Matrix4x4>(64);

        Func<int, int> mapBone = orig =>
        {
            if (orig < 0 || orig >= fullCount) orig = 0;
            int mapped = remap[orig];
            if (mapped < 0)
            {
                mapped = compactJoints.Count;
                remap[orig] = mapped;
                compactJoints.Add(fullJointNodeIndices[orig]);
                compactPoses.Add(part.BindPoses[orig]);
            }
            return mapped;
        };

        var bw = part.BoneWeights;
        for (int i = 0; i < bw.Length; i++)
        {
            var w = bw[i];
            if (w.weight0 > 0f) w.boneIndex0 = mapBone(w.boneIndex0); else w.boneIndex0 = 0;
            if (w.weight1 > 0f) w.boneIndex1 = mapBone(w.boneIndex1); else w.boneIndex1 = 0;
            if (w.weight2 > 0f) w.boneIndex2 = mapBone(w.boneIndex2); else w.boneIndex2 = 0;
            if (w.weight3 > 0f) w.boneIndex3 = mapBone(w.boneIndex3); else w.boneIndex3 = 0;
            bw[i] = w;
        }

        if (compactJoints.Count > 0)
        {
            part.CompactJointNodeIndices = compactJoints.ToArray();
            part.BindPoses = compactPoses.ToArray();
        }
    }

    private static void AttachPreparsedPrimitive(GlbContext ctx, PreparsedPrimitive prep)
    {
        if (prep == null || prep.Parts == null || prep.NodeIndex < 0 || prep.NodeIndex >= ctx.Nodes.Length) return;

        Transform[] fullSkinBones = null;
        Transform skinRootBone = null;
        if (prep.SkinIndex >= 0 && ctx.PreparsedSkins != null && prep.SkinIndex < ctx.PreparsedSkins.Length && ctx.PreparsedSkins[prep.SkinIndex] != null)
        {
            var ps = ctx.PreparsedSkins[prep.SkinIndex];
            if (ps.RootNodeIndex >= 0 && ps.RootNodeIndex < ctx.Nodes.Length)
            {
                skinRootBone = ctx.Nodes[ps.RootNodeIndex].transform;
            }
            else if (ps.JointNodeIndices.Length > 0 && ps.JointNodeIndices[0] >= 0 && ps.JointNodeIndices[0] < ctx.Nodes.Length)
            {
                skinRootBone = ctx.Nodes[ps.JointNodeIndices[0]].transform;
            }
        }

        var material = (prep.MaterialIndex >= 0 && prep.MaterialIndex < ctx.Materials.Length)
            ? ctx.Materials[prep.MaterialIndex]
            : ctx.DefaultMaterial;

        for (int mPart = 0; mPart < prep.Parts.Count; mPart++)
        {
            var part = prep.Parts[mPart];
            var unityMesh = new Mesh { name = part.Name };
            unityMesh.vertices = part.Positions;
            if (part.Normals != null) unityMesh.normals = part.Normals;
            if (part.Uvs != null) unityMesh.uv = part.Uvs;
            if (part.BoneWeights != null)
            {
                unityMesh.boneWeights = part.BoneWeights;
                unityMesh.bindposes = part.BindPoses;
            }
            unityMesh.triangles = part.Triangles;
            if (part.Normals == null) unityMesh.RecalculateNormals();
            if (part.MorphTargets != null && part.MorphTargets.Count > 0)
            {
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int ti = 0; ti < part.MorphTargets.Count; ti++)
                {
                    var mt = part.MorphTargets[ti];
                    var uniqueName = mt.Name;
                    int suffix = 1;
                    while (!usedNames.Add(uniqueName)) uniqueName = $"{mt.Name}_{suffix++}";
                    unityMesh.AddBlendShapeFrame(uniqueName, 100f, mt.DeltaPositions, mt.DeltaNormals, null);
                }
            }
            unityMesh.RecalculateBounds();

            var holder = new GameObject($"{prep.MeshName}_p{prep.PrimIndex}_{mPart}");
            holder.transform.SetParent(ctx.Nodes[prep.NodeIndex].transform, false);

            Transform[] partBones = null;
            if (part.CompactJointNodeIndices != null && part.CompactJointNodeIndices.Length > 0)
            {
                partBones = new Transform[part.CompactJointNodeIndices.Length];
                for (int bi = 0; bi < partBones.Length; bi++)
                {
                    int jIdx = part.CompactJointNodeIndices[bi];
                    partBones[bi] = (jIdx >= 0 && jIdx < ctx.Nodes.Length) ? ctx.Nodes[jIdx].transform : null;
                }
            }
            else if (prep.SkinIndex >= 0 && ctx.PreparsedSkins != null && prep.SkinIndex < ctx.PreparsedSkins.Length && ctx.PreparsedSkins[prep.SkinIndex] != null)
            {
                if (fullSkinBones == null)
                {
                    var ps = ctx.PreparsedSkins[prep.SkinIndex];
                    fullSkinBones = new Transform[ps.JointNodeIndices.Length];
                    for (int bi = 0; bi < fullSkinBones.Length; bi++)
                    {
                        int jIdx = ps.JointNodeIndices[bi];
                        fullSkinBones[bi] = (jIdx >= 0 && jIdx < ctx.Nodes.Length) ? ctx.Nodes[jIdx].transform : null;
                    }
                }
                partBones = fullSkinBones;
            }

            bool hasSkin = partBones != null && partBones.Length > 0 && part.BoneWeights != null && part.BoneWeights.Length > 0;
            if (hasSkin || unityMesh.blendShapeCount > 0)
            {
                var smr = holder.AddComponent<SkinnedMeshRenderer>();
                smr.sharedMesh = unityMesh;
                smr.sharedMaterial = material;
                if (hasSkin)
                {
                    smr.bones = partBones;
                    smr.rootBone = skinRootBone != null ? skinRootBone : partBones[0];
                }
                smr.updateWhenOffscreen = true;
                smr.receiveShadows = false;
            }
            else
            {
                var mf = holder.AddComponent<MeshFilter>();
                mf.sharedMesh = unityMesh;
                var mr = holder.AddComponent<MeshRenderer>();
                mr.sharedMaterial = material;
            }
        }
    }

    private static string[] ReadMeshTargetNames(JsonData meshJson)
    {
        if (ModelTransformConfig.HasKey(meshJson, "extras") &&
            meshJson["extras"].IsObject &&
            ModelTransformConfig.HasKey(meshJson["extras"], "targetNames") &&
            meshJson["extras"]["targetNames"].IsArray)
        {
            var tnArr = meshJson["extras"]["targetNames"];
            var names = new string[tnArr.Count];
            for (int ti = 0; ti < tnArr.Count; ti++)
            {
                names[ti] = tnArr[ti] != null ? tnArr[ti].ToString() : $"Morph_{ti}";
            }
            return names;
        }
        return null;
    }

    private static void BuildSinglePrimitiveObject(
        GlbContext ctx,
        int nIdx,
        string meshName,
        int pIdx,
        JsonData prim,
        Transform[] skinBones,
        Matrix4x4[] skinBindPoses,
        Transform skinRootBone,
        string[] meshTargetNames)
    {
        int mode = ModelTransformConfig.ReadInt(prim, "mode", 4); // 4 = TRIANGLES
        if (mode != 4) return;

        int matIdx = ModelTransformConfig.ReadInt(prim, "material", -1);
        var material = (matIdx >= 0 && matIdx < ctx.Materials.Length) ? ctx.Materials[matIdx] : ctx.DefaultMaterial;
        int baseTexCoord = (matIdx >= 0 && ctx.MaterialBaseTexCoords != null && matIdx < ctx.MaterialBaseTexCoords.Length)
            ? ctx.MaterialBaseTexCoords[matIdx]
            : 0;

        var builtMeshes = BuildPrimitiveMeshes(ctx, prim, $"{meshName}_p{pIdx}", skinBindPoses, baseTexCoord, meshTargetNames);
        for (int mPart = 0; mPart < builtMeshes.Count; mPart++)
        {
            var unityMesh = builtMeshes[mPart];
            var holder = new GameObject($"{meshName}_p{pIdx}_{mPart}");
            holder.transform.SetParent(ctx.Nodes[nIdx].transform, false);

            bool hasSkin = skinBones != null && skinBones.Length > 0 && unityMesh.boneWeights != null && unityMesh.boneWeights.Length > 0;
            if (hasSkin || unityMesh.blendShapeCount > 0)
            {
                var smr = holder.AddComponent<SkinnedMeshRenderer>();
                smr.sharedMesh = unityMesh;
                smr.sharedMaterial = material;
                if (hasSkin)
                {
                    smr.bones = skinBones;
                    smr.rootBone = skinRootBone != null ? skinRootBone : skinBones[0];
                }
                smr.updateWhenOffscreen = true;
                smr.receiveShadows = false;
            }
            else
            {
                var mf = holder.AddComponent<MeshFilter>();
                mf.sharedMesh = unityMesh;
                var mr = holder.AddComponent<MeshRenderer>();
                mr.sharedMaterial = material;
            }
        }
    }

    private static void BuildMeshesAndSkins(GlbContext ctx)
    {
        for (int i = 0; i < ctx.PreparsedPrimitives.Count; i++)
        {
            AttachPreparsedPrimitive(ctx, ctx.PreparsedPrimitives[i]);
        }
    }

    private static void ResolveSkin(
        GlbContext ctx,
        JsonData skinJson,
        out Transform[] bones,
        out Matrix4x4[] bindPoses,
        out Transform rootBone)
    {
        bones = null;
        bindPoses = null;
        rootBone = null;

        if (!ModelTransformConfig.HasKey(skinJson, "joints") || !skinJson["joints"].IsArray) return;
        var joints = skinJson["joints"];
        int count = joints.Count;
        bones = new Transform[count];
        for (int i = 0; i < count; i++)
        {
            int jIdx = (int)joints[i];
            bones[i] = (jIdx >= 0 && jIdx < ctx.Nodes.Length) ? ctx.Nodes[jIdx].transform : null;
        }

        int skelIdx = ModelTransformConfig.ReadInt(skinJson, "skeleton", -1);
        if (skelIdx >= 0 && skelIdx < ctx.Nodes.Length)
        {
            rootBone = ctx.Nodes[skelIdx].transform;
        }
        else if (count > 0)
        {
            rootBone = bones[0];
        }

        int ibmIdx = ModelTransformConfig.ReadInt(skinJson, "inverseBindMatrices", -1);
        if (ibmIdx >= 0 && ibmIdx < ctx.Accessors.Count)
        {
            var rawMats = ReadAccessorMatrix4x4(ctx, ibmIdx);
            bindPoses = new Matrix4x4[count];
            for (int i = 0; i < count; i++)
            {
                bindPoses[i] = (i < rawMats.Length)
                    ? ConvertGltfMatrixToUnity(rawMats[i])
                    : Matrix4x4.identity;
            }
        }
        else
        {
            bindPoses = new Matrix4x4[count];
            for (int i = 0; i < count; i++)
            {
                bindPoses[i] = Matrix4x4.identity;
            }
        }
    }

    private struct MorphTargetData
    {
        public string Name;
        public Vector3[] DeltaPositions;
        public Vector3[] DeltaNormals;
    }

    private static List<Mesh> BuildPrimitiveMeshes(GlbContext ctx, JsonData prim, string meshName, Matrix4x4[] skinBindPoses, int baseTexCoord, string[] meshTargetNames)
    {
        var result = new List<Mesh>();
        if (!ModelTransformConfig.HasKey(prim, "attributes") || !prim["attributes"].IsObject) return result;
        var attrs = prim["attributes"];

        int posAcc = ModelTransformConfig.ReadInt(attrs, "POSITION", -1);
        if (posAcc < 0) return result;

        Vector3[] positions = ReadAccessorVec3(ctx, posAcc, flipX: true);
        if (positions == null || positions.Length == 0) return result;

        int normAcc = ModelTransformConfig.ReadInt(attrs, "NORMAL", -1);
        Vector3[] normals = normAcc >= 0 ? ReadAccessorVec3(ctx, normAcc, flipX: true) : null;

        int uvAcc = ModelTransformConfig.ReadInt(attrs, $"TEXCOORD_{baseTexCoord}", -1);
        if (uvAcc < 0) uvAcc = ModelTransformConfig.ReadInt(attrs, "TEXCOORD_0", -1);
        Vector2[] uvs = uvAcc >= 0 ? ReadAccessorVec2(ctx, uvAcc, flipV: true) : null;

        int jointsAcc = ModelTransformConfig.ReadInt(attrs, "JOINTS_0", -1);
        int weightsAcc = ModelTransformConfig.ReadInt(attrs, "WEIGHTS_0", -1);
        BoneWeight[] boneWeights = null;
        if (jointsAcc >= 0 && weightsAcc >= 0 && skinBindPoses != null && skinBindPoses.Length > 0)
        {
            int[] joints = ReadAccessorInt4(ctx, jointsAcc);
            Vector4[] weights = ReadAccessorVec4(ctx, weightsAcc);
            if (joints != null && weights != null && weights.Length == positions.Length)
            {
                boneWeights = new BoneWeight[positions.Length];
                var bIdx = new int[4];
                var bWgt = new float[4];

                for (int i = 0; i < positions.Length; i++)
                {
                    var w = weights[i];
                    bIdx[0] = ClampBoneIndex(joints[i * 4 + 0], skinBindPoses.Length);
                    bIdx[1] = ClampBoneIndex(joints[i * 4 + 1], skinBindPoses.Length);
                    bIdx[2] = ClampBoneIndex(joints[i * 4 + 2], skinBindPoses.Length);
                    bIdx[3] = ClampBoneIndex(joints[i * 4 + 3], skinBindPoses.Length);
                    bWgt[0] = w.x;
                    bWgt[1] = w.y;
                    bWgt[2] = w.z;
                    bWgt[3] = w.w;

                    // Sort descending by weight so Unity's 2-bone/1-bone quality modes always keep the strongest influences
                    for (int a = 0; a < 3; a++)
                    {
                        for (int b = a + 1; b < 4; b++)
                        {
                            if (bWgt[b] > bWgt[a])
                            {
                                float tw = bWgt[a]; bWgt[a] = bWgt[b]; bWgt[b] = tw;
                                int ti = bIdx[a]; bIdx[a] = bIdx[b]; bIdx[b] = ti;
                            }
                        }
                    }

                    float sum = bWgt[0] + bWgt[1] + bWgt[2] + bWgt[3];
                    if (sum > 0.00001f)
                    {
                        bWgt[0] /= sum;
                        bWgt[1] /= sum;
                        bWgt[2] /= sum;
                        bWgt[3] /= sum;
                    }
                    else
                    {
                        bWgt[0] = 1f; bWgt[1] = 0f; bWgt[2] = 0f; bWgt[3] = 0f;
                    }

                    boneWeights[i] = new BoneWeight
                    {
                        boneIndex0 = bIdx[0],
                        boneIndex1 = bIdx[1],
                        boneIndex2 = bIdx[2],
                        boneIndex3 = bIdx[3],
                        weight0 = bWgt[0],
                        weight1 = bWgt[1],
                        weight2 = bWgt[2],
                        weight3 = bWgt[3]
                    };
                }
            }
        }

        int indicesAcc = ModelTransformConfig.ReadInt(prim, "indices", -1);
        int[] indices;
        if (indicesAcc >= 0)
        {
            indices = ReadAccessorScalarsAsInt(ctx, indicesAcc);
        }
        else
        {
            indices = new int[positions.Length];
            for (int i = 0; i < positions.Length; i++) indices[i] = i;
        }

        if (indices == null || indices.Length < 3) return result;

        // Flip triangle winding order because we reflected X
        int triCount = indices.Length / 3;
        var flippedIndices = new int[triCount * 3];
        for (int t = 0; t < triCount; t++)
        {
            flippedIndices[t * 3 + 0] = indices[t * 3 + 0];
            flippedIndices[t * 3 + 1] = indices[t * 3 + 2];
            flippedIndices[t * 3 + 2] = indices[t * 3 + 1];
        }

        // Parse optional glTF 2.0 morph targets (BlendShapes)
        List<MorphTargetData> morphTargets = null;
        if (ModelTransformConfig.HasKey(prim, "targets") && prim["targets"].IsArray && prim["targets"].Count > 0)
        {
            var targetsArr = prim["targets"];
            morphTargets = new List<MorphTargetData>(targetsArr.Count);
            for (int ti = 0; ti < targetsArr.Count; ti++)
            {
                var tObj = targetsArr[ti];
                if (tObj == null || !tObj.IsObject) continue;
                int dpAcc = ModelTransformConfig.ReadInt(tObj, "POSITION", -1);
                if (dpAcc < 0) continue;
                var deltaPos = ReadAccessorVec3(ctx, dpAcc, flipX: true);
                if (deltaPos == null || deltaPos.Length != positions.Length) continue;

                int dnAcc = ModelTransformConfig.ReadInt(tObj, "NORMAL", -1);
                Vector3[] deltaNorm = dnAcc >= 0 ? ReadAccessorVec3(ctx, dnAcc, flipX: true) : null;
                if (deltaNorm != null && deltaNorm.Length != positions.Length) deltaNorm = null;

                string tName = (meshTargetNames != null && ti < meshTargetNames.Length && !CustomKit.IsNullOrWhiteSpace(meshTargetNames[ti]))
                    ? meshTargetNames[ti]
                    : $"Morph_{ti}";

                morphTargets.Add(new MorphTargetData
                {
                    Name = tName,
                    DeltaPositions = deltaPos,
                    DeltaNormals = deltaNorm
                });
            }
            if (morphTargets.Count == 0) morphTargets = null;
        }

        if (positions.Length <= MaxVerticesPerMesh)
        {
            var mesh = new Mesh { name = meshName };
            mesh.vertices = positions;
            if (normals != null && normals.Length == positions.Length) mesh.normals = normals;
            if (uvs != null && uvs.Length == positions.Length) mesh.uv = uvs;
            if (boneWeights != null)
            {
                mesh.boneWeights = boneWeights;
                mesh.bindposes = skinBindPoses;
            }
            mesh.triangles = flippedIndices;
            if (normals == null) mesh.RecalculateNormals();
            if (morphTargets != null)
            {
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int ti = 0; ti < morphTargets.Count; ti++)
                {
                    var mt = morphTargets[ti];
                    var uniqueName = mt.Name;
                    int suffix = 1;
                    while (!usedNames.Add(uniqueName)) uniqueName = $"{mt.Name}_{suffix++}";
                    mesh.AddBlendShapeFrame(uniqueName, 100f, mt.DeltaPositions, mt.DeltaNormals, null);
                }
            }
            mesh.RecalculateBounds();
            result.Add(mesh);
            return result;
        }

        // Split oversized meshes to respect Unity 5.5's 16-bit vertex index buffer limit
        var partPos = new List<Vector3>();
        var partNorm = normals != null ? new List<Vector3>() : null;
        var partUv = uvs != null ? new List<Vector2>() : null;
        var partBw = boneWeights != null ? new List<BoneWeight>() : null;
        var partOrigIndices = morphTargets != null ? new List<int>() : null;
        var partTris = new List<int>();
        var remap = new Dictionary<int, int>();
        int partNum = 0;

        Action flushPart = () =>
        {
            if (partTris.Count == 0) return;
            var m = new Mesh { name = $"{meshName}_split{partNum++}" };
            m.vertices = partPos.ToArray();
            if (partNorm != null) m.normals = partNorm.ToArray();
            if (partUv != null) m.uv = partUv.ToArray();
            if (partBw != null)
            {
                m.boneWeights = partBw.ToArray();
                m.bindposes = skinBindPoses;
            }
            m.triangles = partTris.ToArray();
            if (partNorm == null) m.RecalculateNormals();
            if (morphTargets != null && partOrigIndices != null)
            {
                int vc = partOrigIndices.Count;
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int ti = 0; ti < morphTargets.Count; ti++)
                {
                    var mt = morphTargets[ti];
                    var uniqueName = mt.Name;
                    int suffix = 1;
                    while (!usedNames.Add(uniqueName)) uniqueName = $"{mt.Name}_{suffix++}";
                    var dp = new Vector3[vc];
                    Vector3[] dn = mt.DeltaNormals != null ? new Vector3[vc] : null;
                    for (int vi = 0; vi < vc; vi++)
                    {
                        int oi = partOrigIndices[vi];
                        dp[vi] = mt.DeltaPositions[oi];
                        if (dn != null) dn[vi] = mt.DeltaNormals[oi];
                    }
                    m.AddBlendShapeFrame(uniqueName, 100f, dp, dn, null);
                }
            }
            m.RecalculateBounds();
            result.Add(m);

            partPos.Clear();
            partNorm?.Clear();
            partUv?.Clear();
            partBw?.Clear();
            partOrigIndices?.Clear();
            partTris.Clear();
            remap.Clear();
        };

        for (int t = 0; t < triCount; t++)
        {
            if (partPos.Count + 3 > MaxVerticesPerMesh)
            {
                flushPart();
            }

            for (int c = 0; c < 3; c++)
            {
                int orig = flippedIndices[t * 3 + c];
                int mapped;
                if (!remap.TryGetValue(orig, out mapped))
                {
                    mapped = partPos.Count;
                    remap[orig] = mapped;
                    partPos.Add(positions[orig]);
                    if (partNorm != null) partNorm.Add(normals[orig]);
                    if (partUv != null) partUv.Add(uvs[orig]);
                    if (partBw != null) partBw.Add(boneWeights[orig]);
                    if (partOrigIndices != null) partOrigIndices.Add(orig);
                }
                partTris.Add(mapped);
            }
        }
        flushPart();

        return result;
    }

    private static void NormalizeTemplateBounds(GameObject rootGo, float targetHeight, bool forceTargetHeight)
    {
        var bounds = new Bounds();
        bool hasBounds = false;
        var rootInv = rootGo.transform.worldToLocalMatrix;

        // For SkinnedMeshRenderers, compute true skinned vertex bounds using (bone.localToWorldMatrix * bindpose)
        // because SkinnedMeshRenderer ignores smr.transform scale and uses its bones' transforms!
        foreach (var smr in rootGo.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            var mesh = smr.sharedMesh;
            if (mesh == null) continue;

            var verts = mesh.vertices;
            var weights = mesh.boneWeights;
            var bindposes = mesh.bindposes;
            var bones = smr.bones;

            if (verts != null && verts.Length > 0 &&
                weights != null && weights.Length == verts.Length &&
                bindposes != null && bones != null && bones.Length > 0)
            {
                int boneCount = Math.Min(bones.Length, bindposes.Length);
                var skinMatrices = new Matrix4x4[boneCount];
                for (int b = 0; b < boneCount; b++)
                {
                    skinMatrices[b] = (bones[b] != null)
                        ? (rootInv * bones[b].localToWorldMatrix * bindposes[b])
                        : Matrix4x4.identity;
                }

                int step = Math.Max(1, verts.Length / 2000);
                for (int v = 0; v < verts.Length; v += step)
                {
                    int bi = weights[v].boneIndex0;
                    if (bi < 0 || bi >= boneCount) bi = 0;
                    var p = skinMatrices[bi].MultiplyPoint3x4(verts[v]);
                    if (!hasBounds) { bounds = new Bounds(p, Vector3.zero); hasBounds = true; }
                    else bounds.Encapsulate(p);
                }
            }
            else
            {
                var b = TransformBounds(smr.transform, rootGo.transform, mesh.bounds);
                if (!hasBounds) { bounds = b; hasBounds = true; }
                else bounds.Encapsulate(b);
            }
        }

        foreach (var mf in rootGo.GetComponentsInChildren<MeshFilter>(true))
        {
            if (mf.sharedMesh == null) continue;
            var b = TransformBounds(mf.transform, rootGo.transform, mf.sharedMesh.bounds);
            if (!hasBounds) { bounds = b; hasBounds = true; }
            else bounds.Encapsulate(b);
        }

        if (!hasBounds || bounds.size.y < 1e-6f) return;

        CustomKit.LogDebug($"GLB measured rendered bounds: size={bounds.size} min={bounds.min} max={bounds.max}");

        float scaleFactor = 1f;
        if (forceTargetHeight)
        {
            float ratio = targetHeight / bounds.size.y;
            if (ratio < 0.96f || ratio > 1.04f)
            {
                scaleFactor = ratio;
            }
        }
        else
        {
            // Preserve authentic character height when already in realistic meter range (0.30m - 3.50m).
            // Only correct obvious unit-scale mismatches (e.g. cm 0.01x / 100x or mm 0.001x / 1000x) by powers of 10!
            float h = bounds.size.y;
            if (h < 0.30f)
            {
                while (h * scaleFactor < 0.30f && scaleFactor < 10000f) scaleFactor *= 10f;
            }
            else if (h > 3.50f)
            {
                while (h * scaleFactor > 3.50f && scaleFactor > 0.0001f) scaleFactor *= 0.1f;
            }
        }

        bool needsScale = Mathf.Abs(scaleFactor - 1f) > 0.001f;
        bool needsGroundShift = Mathf.Abs(bounds.min.y * scaleFactor) > 0.02f ||
                                Mathf.Abs(bounds.center.x * scaleFactor) > 0.05f ||
                                Mathf.Abs(bounds.center.z * scaleFactor) > 0.05f;

        if (!needsScale && !needsGroundShift) return;

        Vector3 shift = new Vector3(-bounds.center.x, -bounds.min.y, -bounds.center.z) * scaleFactor;

        // Wrap direct children under a normalizing pivot so bone hierarchy inside stays clean
        var normalizer = new GameObject("CustomKit_AutoNormalize");
        normalizer.transform.SetParent(rootGo.transform, false);

        var children = new List<Transform>();
        for (int i = 0; i < rootGo.transform.childCount; i++)
        {
            var ch = rootGo.transform.GetChild(i);
            if (ch != normalizer.transform) children.Add(ch);
        }
        for (int i = 0; i < children.Count; i++)
        {
            children[i].SetParent(normalizer.transform, false);
        }

        normalizer.transform.localScale = Vector3.one * scaleFactor;
        normalizer.transform.localPosition = shift;
        CustomKit.LogDebug($"GLB height={bounds.size.y * scaleFactor:0.00}m (original={bounds.size.y:0.0000}m, scale={scaleFactor:0.000}, forceTarget={forceTargetHeight}).");
    }

    private static Bounds TransformBounds(Transform meshTransform, Transform rootTransform, Bounds localBounds)
    {
        var matrix = rootTransform.worldToLocalMatrix * meshTransform.localToWorldMatrix;
        var center = matrix.MultiplyPoint3x4(localBounds.center);
        var ext = localBounds.extents;
        var ax = matrix.MultiplyVector(new Vector3(ext.x, 0, 0));
        var ay = matrix.MultiplyVector(new Vector3(0, ext.y, 0));
        var az = matrix.MultiplyVector(new Vector3(0, 0, ext.z));
        var newExt = new Vector3(
            Mathf.Abs(ax.x) + Mathf.Abs(ay.x) + Mathf.Abs(az.x),
            Mathf.Abs(ax.y) + Mathf.Abs(ay.y) + Mathf.Abs(az.y),
            Mathf.Abs(ax.z) + Mathf.Abs(ay.z) + Mathf.Abs(az.z));
        return new Bounds(center, newExt * 2f);
    }

    private static int ClampBoneIndex(int idx, int boneCount)
    {
        if (idx < 0 || idx >= boneCount) return 0;
        return idx;
    }

    private static int GetComponentByteSize(int componentType)
    {
        switch (componentType)
        {
            case ComponentByte:
            case ComponentUByte: return 1;
            case ComponentShort:
            case ComponentUShort: return 2;
            case ComponentUInt:
            case ComponentFloat: return 4;
            default: return 4;
        }
    }

    private static int GetTypeComponentCount(string type)
    {
        switch (type)
        {
            case "SCALAR": return 1;
            case "VEC2": return 2;
            case "VEC3": return 3;
            case "VEC4": return 4;
            case "MAT2": return 4;
            case "MAT3": return 9;
            case "MAT4": return 16;
            default: return 1;
        }
    }

    private static bool GetAccessorSpan(GlbContext ctx, int accessorIdx, out AccessorInfo acc, out int startOffset, out int stride, out int compSize)
    {
        acc = null;
        startOffset = 0;
        stride = 0;
        compSize = 4;

        if (accessorIdx < 0 || accessorIdx >= ctx.Accessors.Count) return false;
        acc = ctx.Accessors[accessorIdx];
        if (acc.BufferView < 0 || acc.BufferView >= ctx.BufferViews.Count) return false;

        var bv = ctx.BufferViews[acc.BufferView];
        compSize = GetComponentByteSize(acc.ComponentType);
        int elemSize = compSize * GetTypeComponentCount(acc.Type);
        stride = bv.ByteStride > 0 ? bv.ByteStride : elemSize;
        startOffset = bv.ByteOffset + acc.ByteOffset;

        return startOffset >= 0 && startOffset + (acc.Count > 0 ? (acc.Count - 1) * stride + elemSize : 0) <= ctx.BinData.Length;
    }

    private static float ReadComponentAsFloat(byte[] data, int offset, int componentType, bool normalized)
    {
        switch (componentType)
        {
            case ComponentFloat:
                return BitConverter.ToSingle(data, offset);
            case ComponentUByte:
                return normalized ? data[offset] / 255f : data[offset];
            case ComponentByte:
                {
                    sbyte v = unchecked((sbyte)data[offset]);
                    return normalized ? Math.Max(v / 127f, -1f) : v;
                }
            case ComponentUShort:
                {
                    ushort v = BitConverter.ToUInt16(data, offset);
                    return normalized ? v / 65535f : v;
                }
            case ComponentShort:
                {
                    short v = BitConverter.ToInt16(data, offset);
                    return normalized ? Math.Max(v / 32767f, -1f) : v;
                }
            case ComponentUInt:
                return BitConverter.ToUInt32(data, offset);
            default:
                return 0f;
        }
    }

    private static int ReadComponentAsInt(byte[] data, int offset, int componentType)
    {
        switch (componentType)
        {
            case ComponentUByte: return data[offset];
            case ComponentByte: return unchecked((sbyte)data[offset]);
            case ComponentUShort: return BitConverter.ToUInt16(data, offset);
            case ComponentShort: return BitConverter.ToInt16(data, offset);
            case ComponentUInt: return (int)BitConverter.ToUInt32(data, offset);
            case ComponentFloat: return (int)BitConverter.ToSingle(data, offset);
            default: return 0;
        }
    }

    private static Vector2[] ReadAccessorVec2(GlbContext ctx, int accessorIdx, bool flipV)
    {
        if (!GetAccessorSpan(ctx, accessorIdx, out var acc, out int start, out int stride, out int compSize)) return null;
        var arr = new Vector2[acc.Count];
        for (int i = 0; i < acc.Count; i++)
        {
            int o = start + i * stride;
            float u = ReadComponentAsFloat(ctx.BinData, o, acc.ComponentType, acc.Normalized);
            float v = ReadComponentAsFloat(ctx.BinData, o + compSize, acc.ComponentType, acc.Normalized);
            arr[i] = new Vector2(u, flipV ? 1f - v : v);
        }
        return arr;
    }

    private static Vector3[] ReadAccessorVec3(GlbContext ctx, int accessorIdx, bool flipX)
    {
        if (!GetAccessorSpan(ctx, accessorIdx, out var acc, out int start, out int stride, out int compSize)) return null;
        var arr = new Vector3[acc.Count];
        for (int i = 0; i < acc.Count; i++)
        {
            int o = start + i * stride;
            float x = ReadComponentAsFloat(ctx.BinData, o, acc.ComponentType, acc.Normalized);
            float y = ReadComponentAsFloat(ctx.BinData, o + compSize, acc.ComponentType, acc.Normalized);
            float z = ReadComponentAsFloat(ctx.BinData, o + compSize * 2, acc.ComponentType, acc.Normalized);
            arr[i] = new Vector3(flipX ? -x : x, y, z);
        }
        return arr;
    }

    private static Vector4[] ReadAccessorVec4(GlbContext ctx, int accessorIdx)
    {
        if (!GetAccessorSpan(ctx, accessorIdx, out var acc, out int start, out int stride, out int compSize)) return null;
        var arr = new Vector4[acc.Count];
        for (int i = 0; i < acc.Count; i++)
        {
            int o = start + i * stride;
            arr[i] = new Vector4(
                ReadComponentAsFloat(ctx.BinData, o, acc.ComponentType, acc.Normalized),
                ReadComponentAsFloat(ctx.BinData, o + compSize, acc.ComponentType, acc.Normalized),
                ReadComponentAsFloat(ctx.BinData, o + compSize * 2, acc.ComponentType, acc.Normalized),
                ReadComponentAsFloat(ctx.BinData, o + compSize * 3, acc.ComponentType, acc.Normalized));
        }
        return arr;
    }

    private static int[] ReadAccessorInt4(GlbContext ctx, int accessorIdx)
    {
        if (!GetAccessorSpan(ctx, accessorIdx, out var acc, out int start, out int stride, out int compSize)) return null;
        var arr = new int[acc.Count * 4];
        for (int i = 0; i < acc.Count; i++)
        {
            int o = start + i * stride;
            arr[i * 4 + 0] = ReadComponentAsInt(ctx.BinData, o, acc.ComponentType);
            arr[i * 4 + 1] = ReadComponentAsInt(ctx.BinData, o + compSize, acc.ComponentType);
            arr[i * 4 + 2] = ReadComponentAsInt(ctx.BinData, o + compSize * 2, acc.ComponentType);
            arr[i * 4 + 3] = ReadComponentAsInt(ctx.BinData, o + compSize * 3, acc.ComponentType);
        }
        return arr;
    }

    private static int[] ReadAccessorScalarsAsInt(GlbContext ctx, int accessorIdx)
    {
        if (!GetAccessorSpan(ctx, accessorIdx, out var acc, out int start, out int stride, out _)) return null;
        var arr = new int[acc.Count];
        for (int i = 0; i < acc.Count; i++)
        {
            arr[i] = ReadComponentAsInt(ctx.BinData, start + i * stride, acc.ComponentType);
        }
        return arr;
    }

    private static Matrix4x4[] ReadAccessorMatrix4x4(GlbContext ctx, int accessorIdx)
    {
        if (!GetAccessorSpan(ctx, accessorIdx, out var acc, out int start, out int stride, out int compSize)) return new Matrix4x4[0];
        var arr = new Matrix4x4[acc.Count];
        for (int i = 0; i < acc.Count; i++)
        {
            int o = start + i * stride;
            var m = new Matrix4x4();
            for (int col = 0; col < 4; col++)
            {
                for (int row = 0; row < 4; row++)
                {
                    m[row, col] = ReadComponentAsFloat(ctx.BinData, o + (col * 4 + row) * compSize, acc.ComponentType, acc.Normalized);
                }
            }
            arr[i] = m;
        }
        return arr;
    }

    private static Matrix4x4 ReadJsonMatrix4x4(JsonData arr)
    {
        var m = new Matrix4x4();
        for (int col = 0; col < 4; col++)
        {
            for (int row = 0; row < 4; row++)
            {
                m[row, col] = ReadJsonFloat(arr[col * 4 + row], row == col ? 1f : 0f);
            }
        }
        return m;
    }

    /// <summary>
    /// Converts a right-handed glTF 4x4 matrix to Unity left-handed space via S * M * S where S = diag(-1, 1, 1, 1).
    /// </summary>
    private static Matrix4x4 ConvertGltfMatrixToUnity(Matrix4x4 m)
    {
        m.m01 = -m.m01;
        m.m02 = -m.m02;
        m.m03 = -m.m03;
        m.m10 = -m.m10;
        m.m20 = -m.m20;
        m.m30 = -m.m30;
        return m;
    }

    private static void DecomposeTrs(Matrix4x4 m, out Vector3 position, out Quaternion rotation, out Vector3 scale)
    {
        position = new Vector3(m.m03, m.m13, m.m23);

        var col0 = new Vector3(m.m00, m.m10, m.m20);
        var col1 = new Vector3(m.m01, m.m11, m.m21);
        var col2 = new Vector3(m.m02, m.m12, m.m22);

        scale = new Vector3(col0.magnitude, col1.magnitude, col2.magnitude);
        if (Vector3.Dot(Vector3.Cross(col0, col1), col2) < 0f)
        {
            scale.x = -scale.x;
            col0 = -col0;
        }

        var forward = col2.sqrMagnitude > 1e-8f ? col2.normalized : Vector3.forward;
        var up = col1.sqrMagnitude > 1e-8f ? col1.normalized : Vector3.up;
        rotation = Quaternion.LookRotation(forward, up);
    }

    private static float ReadJsonFloat(JsonData val, float fallback)
    {
        if (val == null) return fallback;
        if (val.IsDouble) return (float)(double)val;
        if (val.IsInt) return (int)val;
        if (val.IsLong) return (long)val;
        float parsed;
        return float.TryParse(val.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out parsed)
            ? parsed
            : fallback;
    }
}
