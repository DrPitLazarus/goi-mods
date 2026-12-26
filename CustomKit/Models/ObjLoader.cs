using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace CustomKit.Models;

/// <summary>
/// Runtime Wavefront .obj + .mtl + texture loader compatible with Unity 5.5.4 (.NET 3.5).
/// Automatically handles quads/n-gon fan triangulation, negative indices, multiple materials,
/// and Unity 5.5's 65,535-vertex per-mesh limit by splitting large meshes into child GameObjects.
/// </summary>
public static class ObjLoader
{
    private const int MaxVerticesPerMesh = 60000;

    private struct FaceVertex
    {
        public int PosIndex;
        public int UvIndex;
        public int NormIndex;
    }

    private class MaterialChunk
    {
        public string MaterialName;
        public List<Vector3> Vertices = new List<Vector3>();
        public List<Vector3> Normals = new List<Vector3>();
        public List<Vector2> Uvs = new List<Vector2>();
        public List<int> Triangles = new List<int>();
        public Dictionary<string, int> VertexMap = new Dictionary<string, int>();
        public bool HasNormals;
        public bool HasUvs;
    }

    private class MtlDef
    {
        public string Name;
        public Color DiffuseColor = Color.white;
        public float Alpha = 1f;
        public string DiffuseMapPath;
        public string BumpMapPath;
    }

    /// <summary>
    /// Loads a .obj file (and optional companion .mtl / textures) into a new inactive template GameObject.
    /// </summary>
    public static GameObject LoadObjToTemplate(string objFilePath, ModelTransformConfig config, string templateName)
    {
        if (CustomKit.IsNullOrWhiteSpace(objFilePath) || !File.Exists(objFilePath))
        {
            CustomKit.LogError($"OBJ file not found: {objFilePath}");
            return null;
        }

        var baseDir = Path.GetDirectoryName(objFilePath);
        var allTextures = CollectAllTexturesInDirectory(baseDir);
        var positions = new List<Vector3>();
        var uvs = new List<Vector2>();
        var normals = new List<Vector3>();
        var mtlDefs = new Dictionary<string, MtlDef>(StringComparer.OrdinalIgnoreCase);

        var chunks = new List<MaterialChunk>();
        var currentChunk = new MaterialChunk { MaterialName = "default" };
        chunks.Add(currentChunk);

        var culture = CultureInfo.InvariantCulture;

        using (var reader = new StreamReader(objFilePath))
        {
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length == 0 || line[0] == '#') continue;

                var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;

                var keyword = parts[0];
                if (keyword == "v" && parts.Length >= 4)
                {
                    float x = ParseFloat(parts[1], culture);
                    float y = ParseFloat(parts[2], culture);
                    float z = ParseFloat(parts[3], culture);
                    // Flip X to convert right-handed OBJ coordinates to Unity's left-handed coordinate system
                    positions.Add(new Vector3(-x, y, z));
                }
                else if (keyword == "vt" && parts.Length >= 3)
                {
                    float u = ParseFloat(parts[1], culture);
                    float v = ParseFloat(parts[2], culture);
                    uvs.Add(new Vector2(u, v));
                }
                else if (keyword == "vn" && parts.Length >= 4)
                {
                    float x = ParseFloat(parts[1], culture);
                    float y = ParseFloat(parts[2], culture);
                    float z = ParseFloat(parts[3], culture);
                    normals.Add(new Vector3(-x, y, z).normalized);
                }
                else if (keyword == "mtllib" && parts.Length >= 2)
                {
                    var mtlFileName = line.Substring(6).Trim();
                    var mtlPath = ResolveFileInDirectory(baseDir, mtlFileName);
                    if (mtlPath != null)
                    {
                        ParseMtlFile(mtlPath, baseDir, mtlDefs, allTextures);
                    }
                }
                else if (keyword == "usemtl" && parts.Length >= 2)
                {
                    var matName = line.Substring(6).Trim();
                    currentChunk = new MaterialChunk { MaterialName = matName };
                    chunks.Add(currentChunk);
                }
                else if (keyword == "f" && parts.Length >= 4)
                {
                    var faceVerts = new FaceVertex[parts.Length - 1];
                    for (int i = 1; i < parts.Length; i++)
                    {
                        faceVerts[i - 1] = ParseFaceVertex(parts[i], positions.Count, uvs.Count, normals.Count);
                    }

                    // Fan triangulation; reverse winding order because X was flipped
                    for (int i = 1; i < faceVerts.Length - 1; i++)
                    {
                        if (currentChunk.Vertices.Count + 3 > MaxVerticesPerMesh)
                        {
                            var matName = currentChunk.MaterialName;
                            currentChunk = new MaterialChunk { MaterialName = matName };
                            chunks.Add(currentChunk);
                        }

                        int i0 = GetOrAddVertex(currentChunk, faceVerts[0], positions, uvs, normals);
                        int i1 = GetOrAddVertex(currentChunk, faceVerts[i + 1], positions, uvs, normals);
                        int i2 = GetOrAddVertex(currentChunk, faceVerts[i], positions, uvs, normals);

                        currentChunk.Triangles.Add(i0);
                        currentChunk.Triangles.Add(i1);
                        currentChunk.Triangles.Add(i2);
                    }
                }
            }
        }

        // If no mtl was declared, look for same-name .mtl or any .mtl in the folder
        var baseName = Path.GetFileNameWithoutExtension(objFilePath);
        if (mtlDefs.Count == 0)
        {
            var autoMtl = Path.Combine(baseDir, baseName + ".mtl");
            if (!File.Exists(autoMtl))
            {
                var anyMtls = Directory.GetFiles(baseDir, "*.mtl", SearchOption.TopDirectoryOnly);
                if (anyMtls.Length > 0) autoMtl = anyMtls[0];
            }
            if (File.Exists(autoMtl))
            {
                ParseMtlFile(autoMtl, baseDir, mtlDefs, allTextures);
            }
        }

        Texture2D fallbackTex = TryFindFallbackTexture(baseDir, baseName, allTextures);
        var createdMaterials = new Dictionary<string, Material>(StringComparer.OrdinalIgnoreCase);

        var root = new GameObject(string.IsNullOrEmpty(templateName) ? baseName : templateName);
        root.SetActive(false);

        int partIndex = 0;
        var combinedBounds = new Bounds();
        bool hasBounds = false;

        foreach (var chunk in chunks)
        {
            if (chunk.Triangles.Count == 0 || chunk.Vertices.Count == 0) continue;

            var mesh = new Mesh();
            mesh.name = $"{baseName}_part{partIndex}";
            mesh.vertices = chunk.Vertices.ToArray();
            if (chunk.HasUvs)
            {
                mesh.uv = chunk.Uvs.ToArray();
            }
            mesh.triangles = chunk.Triangles.ToArray();

            if (chunk.HasNormals)
            {
                mesh.normals = chunk.Normals.ToArray();
            }
            else
            {
                mesh.RecalculateNormals();
            }
            mesh.RecalculateBounds();

            if (!hasBounds)
            {
                combinedBounds = mesh.bounds;
                hasBounds = true;
            }
            else
            {
                combinedBounds.Encapsulate(mesh.bounds);
            }

            var child = new GameObject($"Mesh_{partIndex}_{chunk.MaterialName}");
            child.transform.SetParent(root.transform, false);

            var mf = child.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;

            var mr = child.AddComponent<MeshRenderer>();
            mr.sharedMaterial = GetOrCreateMaterial(chunk.MaterialName, mtlDefs, allTextures, fallbackTex, createdMaterials);

            partIndex++;
        }

        if (partIndex == 0)
        {
            UnityEngine.Object.Destroy(root);
            CustomKit.LogWarning($"OBJ file contained no renderable geometry: {objFilePath}");
            return null;
        }

        // Optional auto-scale and ground alignment so arbitrary OBJ models fit a GoI character cleanly
        if (config != null && config.AutoScale && hasBounds && combinedBounds.size.y > 0.0001f)
        {
            var targetHeight = config.TargetHeight > 0.05f ? config.TargetHeight : 1.75f;
            var factor = targetHeight / combinedBounds.size.y;
            var pivotOffset = new Vector3(-combinedBounds.center.x, -combinedBounds.min.y, -combinedBounds.center.z);

            for (int i = 0; i < root.transform.childCount; i++)
            {
                var child = root.transform.GetChild(i);
                child.localScale = Vector3.one * factor;
                child.localPosition = pivotOffset * factor;
            }
        }

        return root;
    }

    private static FaceVertex ParseFaceVertex(string token, int posCount, int uvCount, int normCount)
    {
        var fv = new FaceVertex { PosIndex = -1, UvIndex = -1, NormIndex = -1 };
        var parts = token.Split('/');

        if (parts.Length >= 1 && parts[0].Length > 0)
        {
            fv.PosIndex = ResolveObjIndex(parts[0], posCount);
        }
        if (parts.Length >= 2 && parts[1].Length > 0)
        {
            fv.UvIndex = ResolveObjIndex(parts[1], uvCount);
        }
        if (parts.Length >= 3 && parts[2].Length > 0)
        {
            fv.NormIndex = ResolveObjIndex(parts[2], normCount);
        }

        return fv;
    }

    private static int ResolveObjIndex(string raw, int count)
    {
        int idx;
        if (!int.TryParse(raw, out idx)) return -1;
        if (idx > 0) return idx - 1;
        if (idx < 0) return count + idx;
        return -1;
    }

    private static int GetOrAddVertex(
        MaterialChunk chunk,
        FaceVertex fv,
        List<Vector3> positions,
        List<Vector2> uvs,
        List<Vector3> normals)
    {
        var key = $"{fv.PosIndex}/{fv.UvIndex}/{fv.NormIndex}";
        int existing;
        if (chunk.VertexMap.TryGetValue(key, out existing))
        {
            return existing;
        }

        int newIndex = chunk.Vertices.Count;
        chunk.Vertices.Add(fv.PosIndex >= 0 && fv.PosIndex < positions.Count ? positions[fv.PosIndex] : Vector3.zero);

        if (fv.UvIndex >= 0 && fv.UvIndex < uvs.Count)
        {
            chunk.Uvs.Add(uvs[fv.UvIndex]);
            chunk.HasUvs = true;
        }
        else
        {
            chunk.Uvs.Add(Vector2.zero);
        }

        if (fv.NormIndex >= 0 && fv.NormIndex < normals.Count)
        {
            chunk.Normals.Add(normals[fv.NormIndex]);
            chunk.HasNormals = true;
        }
        else
        {
            chunk.Normals.Add(Vector3.up);
        }

        chunk.VertexMap[key] = newIndex;
        return newIndex;
    }

    private static void ParseMtlFile(string mtlPath, string baseDir, Dictionary<string, MtlDef> defs, List<string> allTextures)
    {
        var culture = CultureInfo.InvariantCulture;
        MtlDef current = null;

        try
        {
            using (var reader = new StreamReader(mtlPath))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;

                    var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0) continue;

                    var kw = parts[0];
                    if (kw.Equals("newmtl", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
                    {
                        var name = line.Substring(6).Trim();
                        current = new MtlDef { Name = name };
                        defs[name] = current;
                    }
                    else if (current != null && kw.Equals("Kd", StringComparison.OrdinalIgnoreCase) && parts.Length >= 4)
                    {
                        current.DiffuseColor = new Color(
                            ParseFloat(parts[1], culture),
                            ParseFloat(parts[2], culture),
                            ParseFloat(parts[3], culture),
                            current.Alpha);
                    }
                    else if (current != null && kw.Equals("d", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
                    {
                        current.Alpha = Mathf.Clamp01(ParseFloat(parts[1], culture));
                        current.DiffuseColor.a = current.Alpha;
                    }
                    else if (current != null && kw.Equals("map_Kd", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
                    {
                        var texFile = ExtractMtlTexturePath(line.Substring(kw.Length));
                        current.DiffuseMapPath = ResolveTexturePath(baseDir, texFile, allTextures);
                    }
                    else if (current != null && kw.Equals("map_Ka", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2 && CustomKit.IsNullOrWhiteSpace(current.DiffuseMapPath))
                    {
                        var texFile = ExtractMtlTexturePath(line.Substring(kw.Length));
                        current.DiffuseMapPath = ResolveTexturePath(baseDir, texFile, allTextures);
                    }
                    else if (current != null &&
                             (kw.Equals("map_Bump", StringComparison.OrdinalIgnoreCase) ||
                              kw.Equals("bump", StringComparison.OrdinalIgnoreCase) ||
                              kw.Equals("norm", StringComparison.OrdinalIgnoreCase)) &&
                             parts.Length >= 2)
                    {
                        var texFile = ExtractMtlTexturePath(line.Substring(kw.Length));
                        current.BumpMapPath = ResolveTexturePath(baseDir, texFile, allTextures);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            CustomKit.LogWarning($"Failed parsing MTL {mtlPath}: {ex.Message}");
        }
    }

    /// <summary>
    /// Strips optional MTL map flags (e.g. -bm 1.0, -s 1 1 1, -o 0 0 0, -clamp on) while preserving spaces in file paths.
    /// </summary>
    private static string ExtractMtlTexturePath(string remainder)
    {
        if (CustomKit.IsNullOrWhiteSpace(remainder)) return null;
        var s = remainder.Trim();

        while (s.StartsWith("-"))
        {
            int idx = 0;
            // Read option token
            while (idx < s.Length && !char.IsWhiteSpace(s[idx])) idx++;
            var opt = s.Substring(0, idx).ToLowerInvariant();
            s = s.Substring(idx).TrimStart();

            int argCount = 1;
            if (opt == "-o" || opt == "-s" || opt == "-t") argCount = 3;
            else if (opt == "-mm") argCount = 2;

            for (int a = 0; a < argCount && s.Length > 0; a++)
            {
                // Stop skipping if the next token does not look like a numeric/option value
                int tokEnd = 0;
                while (tokEnd < s.Length && !char.IsWhiteSpace(s[tokEnd])) tokEnd++;
                var tok = s.Substring(0, tokEnd);
                float dummy;
                bool isOptionVal = float.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out dummy) ||
                                   tok.Equals("on", StringComparison.OrdinalIgnoreCase) ||
                                   tok.Equals("off", StringComparison.OrdinalIgnoreCase);
                if (!isOptionVal && a > 0) break;
                s = s.Substring(tokEnd).TrimStart();
            }
        }

        return s.Trim().Trim('"');
    }

    internal static List<string> CollectAllTexturesInDirectory(string baseDir)
    {
        var result = new List<string>();
        if (CustomKit.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir)) return result;

        try
        {
            var files = Directory.GetFiles(baseDir, "*.*", SearchOption.AllDirectories);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < files.Length; i++)
            {
                var ext = Path.GetExtension(files[i]);
                if (string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(files[i]);
                }
            }
        }
        catch (Exception ex)
        {
            CustomKit.LogWarning($"Failed scanning textures in {baseDir}: {ex.Message}");
        }
        return result;
    }

    private static string ResolveFileInDirectory(string baseDir, string rawPath)
    {
        if (CustomKit.IsNullOrWhiteSpace(rawPath)) return null;
        var clean = rawPath.Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var candidate = Path.Combine(baseDir, clean);
        if (File.Exists(candidate)) return candidate;
        var fileOnly = Path.Combine(baseDir, Path.GetFileName(clean));
        if (File.Exists(fileOnly)) return fileOnly;
        return null;
    }

    private static string ResolveTexturePath(string baseDir, string rawPath, List<string> allTextures)
    {
        if (CustomKit.IsNullOrWhiteSpace(rawPath)) return null;
        var clean = rawPath.Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);

        // 1. Direct relative path (e.g. texture\tex_bdy1041_00_diff.png)
        var candidate = Path.Combine(baseDir, clean);
        if (File.Exists(candidate)) return candidate;

        // 2. Same folder as .obj
        var fileName = Path.GetFileName(clean);
        var fileOnly = Path.Combine(baseDir, fileName);
        if (File.Exists(fileOnly)) return fileOnly;

        // 3. Exact filename match anywhere inside model directory (including texture/ or textures/ subfolders)
        var baseNameNoExt = Path.GetFileNameWithoutExtension(fileName);
        for (int i = 0; i < allTextures.Count; i++)
        {
            if (string.Equals(Path.GetFileName(allTextures[i]), fileName, StringComparison.OrdinalIgnoreCase))
            {
                return allTextures[i];
            }
        }

        // 4. Same filename stem with different image extension (e.g. MTL says .tga/.dds, disk has .png)
        for (int i = 0; i < allTextures.Count; i++)
        {
            if (string.Equals(Path.GetFileNameWithoutExtension(allTextures[i]), baseNameNoExt, StringComparison.OrdinalIgnoreCase))
            {
                return allTextures[i];
            }
        }

        return null;
    }

    private static bool IsNonDiffuseTextureName(string fileNameNoExt)
    {
        var lower = fileNameNoExt.ToLowerInvariant();
        return lower.Contains("norm") ||
               lower.Contains("_nrm") ||
               lower.Contains("bump") ||
               lower.Contains("spec") ||
               lower.Contains("rough") ||
               lower.Contains("metal") ||
               lower.Contains("_ao") ||
               lower.Contains("mask") ||
               lower.Contains("emiss") ||
               lower.Contains("emit") ||
               lower.Contains("alpha") ||
               lower.Contains("opac") ||
               lower.EndsWith("_n") ||
               lower.EndsWith("_s") ||
               lower.EndsWith("_r") ||
               lower.EndsWith("_m");
    }

    private static bool IsLikelyDiffuseTextureName(string fileNameNoExt)
    {
        var lower = fileNameNoExt.ToLowerInvariant();
        return lower.Contains("diff") ||
               lower.Contains("albedo") ||
               lower.Contains("basecolor") ||
               lower.Contains("base_color") ||
               lower.Contains("color") ||
               lower.Contains("_col") ||
               lower.Contains("_bc") ||
               lower.EndsWith("_d") ||
               lower.EndsWith("_c");
    }

    internal static string TryMatchDiffuseTextureForMaterial(string matName, List<string> allTextures)
    {
        if (allTextures == null || allTextures.Count == 0) return null;

        // 1. Try matching material name against diffuse textures
        if (!CustomKit.IsNullOrWhiteSpace(matName))
        {
            var matTokens = matName.ToLowerInvariant().Split(new[] { '_', '-', '.', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string bestMatch = null;
            int bestScore = 0;

            for (int i = 0; i < allTextures.Count; i++)
            {
                var stem = Path.GetFileNameWithoutExtension(allTextures[i]);
                if (IsNonDiffuseTextureName(stem)) continue;

                var stemLower = stem.ToLowerInvariant();
                int score = 0;
                if (stemLower.Contains(matName.ToLowerInvariant())) score += 10;
                for (int t = 0; t < matTokens.Length; t++)
                {
                    if (matTokens[t].Length >= 3 && stemLower.Contains(matTokens[t]))
                    {
                        score += 3;
                    }
                }
                if (score > 0 && IsLikelyDiffuseTextureName(stem)) score += 2;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestMatch = allTextures[i];
                }
            }

            if (bestMatch != null) return bestMatch;
        }

        // 2. Otherwise pick the first texture with a diffuse naming pattern (e.g. *_diff.png)
        for (int i = 0; i < allTextures.Count; i++)
        {
            var stem = Path.GetFileNameWithoutExtension(allTextures[i]);
            if (!IsNonDiffuseTextureName(stem) && IsLikelyDiffuseTextureName(stem))
            {
                return allTextures[i];
            }
        }

        return null;
    }

    private static Texture2D TryFindFallbackTexture(string baseDir, string baseName, List<string> allTextures)
    {
        string[] candidates =
        {
            Path.Combine(baseDir, baseName + ".png"),
            Path.Combine(baseDir, baseName + ".jpg"),
            Path.Combine(baseDir, baseName + ".jpeg"),
            Path.Combine(baseDir, "texture.png"),
            Path.Combine(baseDir, "diffuse.png"),
            Path.Combine(baseDir, "albedo.png")
        };

        for (int i = 0; i < candidates.Length; i++)
        {
            if (File.Exists(candidates[i]))
            {
                return LoadTextureFromFile(candidates[i]);
            }
        }

        // Fall back to any *_diff / albedo / non-normal texture in subfolders (e.g. texture/tex_bdy1041_00_diff.png)
        var bestDiff = TryMatchDiffuseTextureForMaterial(baseName, allTextures);
        if (bestDiff != null)
        {
            return LoadTextureFromFile(bestDiff);
        }

        for (int i = 0; i < allTextures.Count; i++)
        {
            var stem = Path.GetFileNameWithoutExtension(allTextures[i]);
            if (!IsNonDiffuseTextureName(stem))
            {
                return LoadTextureFromFile(allTextures[i]);
            }
        }

        return null;
    }

    private static Material GetOrCreateMaterial(
        string matName,
        Dictionary<string, MtlDef> mtlDefs,
        List<string> allTextures,
        Texture2D fallbackTex,
        Dictionary<string, Material> cache)
    {
        var key = matName ?? "default";
        Material existing;
        if (cache.TryGetValue(key, out existing))
        {
            return existing;
        }

        var shader = Shader.Find("Legacy Shaders/Diffuse");
        if (shader == null) shader = Shader.Find("Diffuse");
        if (shader == null) shader = Shader.Find("Mobile/Diffuse");
        if (shader == null) shader = Shader.Find("Standard");
        if (shader == null) shader = Shader.Find("Unlit/Texture");

        var mat = new Material(shader);
        mat.name = $"CustomKit_{key}";

        Texture2D appliedDiffuse = null;
        string appliedTexPath = null;

        MtlDef def;
        if (mtlDefs.TryGetValue(key, out def))
        {
            mat.color = def.DiffuseColor;
            if (!CustomKit.IsNullOrWhiteSpace(def.DiffuseMapPath))
            {
                appliedDiffuse = LoadTextureFromFile(def.DiffuseMapPath);
                appliedTexPath = def.DiffuseMapPath;
            }
            if (!CustomKit.IsNullOrWhiteSpace(def.BumpMapPath))
            {
                var bump = LoadTextureFromFile(def.BumpMapPath);
                if (bump != null && mat.HasProperty("_BumpMap"))
                {
                    mat.SetTexture("_BumpMap", bump);
                    mat.EnableKeyword("_NORMALMAP");
                }
            }
        }

        // If MTL had no map_Kd (or path didn't resolve), try matching a diffuse texture from subfolders by material name
        if (appliedDiffuse == null)
        {
            var matchedPath = TryMatchDiffuseTextureForMaterial(key, allTextures);
            if (matchedPath != null)
            {
                appliedDiffuse = LoadTextureFromFile(matchedPath);
                appliedTexPath = matchedPath;
            }
            else if (fallbackTex != null)
            {
                appliedDiffuse = fallbackTex;
                appliedTexPath = fallbackTex.name;
            }
        }

        if (appliedDiffuse != null)
        {
            mat.mainTexture = appliedDiffuse;
            float brightness = CustomKit.ModelBrightness != null ? Mathf.Clamp(CustomKit.ModelBrightness.Value, 0.2f, 1.5f) : 0.70f;
            if (mat.color.r < 0.05f && mat.color.g < 0.05f && mat.color.b < 0.05f)
            {
                mat.color = new Color(brightness, brightness, brightness, 1f);
            }
            else
            {
                mat.color = new Color(mat.color.r * brightness, mat.color.g * brightness, mat.color.b * brightness, mat.color.a);
            }
            CustomKit.LogDebug($"OBJ material '{key}' using shader '{shader?.name}' and texture '{appliedTexPath}'.");
        }
        else
        {
            CustomKit.LogWarning($"OBJ material '{key}' using shader '{shader?.name}' with NO diffuse texture found.");
        }

        if (mat.HasProperty("_Glossiness"))
        {
            mat.SetFloat("_Glossiness", 0.25f);
        }

        cache[key] = mat;
        return mat;
    }

    internal static Texture2D LoadTextureFromFile(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true);
            if (tex.LoadImage(bytes))
            {
                tex.name = Path.GetFileName(path);
                tex.Apply(true, false);
                return tex;
            }
            UnityEngine.Object.Destroy(tex);
        }
        catch (Exception ex)
        {
            CustomKit.LogWarning($"Failed to load texture {path}: {ex.Message}");
        }
        return null;
    }

    private static float ParseFloat(string s, CultureInfo culture)
    {
        float value;
        return float.TryParse(s, NumberStyles.Float, culture, out value) ? value : 0f;
    }
}
