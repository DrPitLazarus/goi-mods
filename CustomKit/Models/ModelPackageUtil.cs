using ICSharpCode.SharpZipLib.Silverlight.Zip;
using LitJson;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace CustomKit.Models;

/// <summary>
/// Helpers for SHA-256 hashing and ZIP packing/unpacking of multi-file OBJ model directories
/// using SharpZipLib (bundled in Assembly-CSharp.dll).
/// </summary>
public static class ModelPackageUtil
{
    private static readonly string[] AllowedPackageExtensions =
    {
        ".obj", ".mtl", ".png", ".jpg", ".jpeg", ".json", ".txt"
    };

    private const int MaxDecompressedGlbBytes = 128 * 1024 * 1024; // 128 MB safety cap against zip bombs

    public static bool IsGzipBytes(byte[] bytes)
    {
        return bytes != null && bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B;
    }

    public static bool IsFileGzipped(string filePath)
    {
        try
        {
            if (CustomKit.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
            using (var fs = File.OpenRead(filePath))
            {
                int b0 = fs.ReadByte();
                int b1 = fs.ReadByte();
                return b0 == 0x1F && b1 == 0x8B;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Compresses raw bytes using standard GZip with a deterministic zeroed MTIME header so identical inputs
    /// always produce identical SHA-256 hashes for content-addressed server deduplication.
    /// </summary>
    public static byte[] CompressGzip(byte[] rawBytes)
    {
        if (rawBytes == null) return null;
        using (var ms = new MemoryStream(Math.Max(256, rawBytes.Length / 3)))
        {
            using (var gz = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
            {
                gz.Write(rawBytes, 0, rawBytes.Length);
            }
            var result = ms.ToArray();
            // Zero GZip header MTIME bytes [4..7] to guarantee deterministic SHA-256 across platforms/runs
            if (result.Length >= 10)
            {
                result[4] = 0;
                result[5] = 0;
                result[6] = 0;
                result[7] = 0;
            }
            return result;
        }
    }

    public static byte[] DecompressGzip(byte[] gzBytes)
    {
        if (gzBytes == null || gzBytes.Length < 10) return null;
        using (var src = new MemoryStream(gzBytes))
        using (var gz = new GZipStream(src, CompressionMode.Decompress))
        using (var dst = new MemoryStream(Math.Min(MaxDecompressedGlbBytes, Math.Max(4096, gzBytes.Length * 3))))
        {
            var buf = new byte[32768];
            int total = 0;
            int read;
            while ((read = gz.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > MaxDecompressedGlbBytes)
                {
                    throw new IOException($"Decompressed GLB exceeds {MaxDecompressedGlbBytes / (1024 * 1024)} MB safety limit.");
                }
                dst.Write(buf, 0, read);
            }
            return dst.ToArray();
        }
    }

    public static string GetModelBaseName(string filePath)
    {
        if (CustomKit.IsNullOrWhiteSpace(filePath)) return string.Empty;
        var name = Path.GetFileName(filePath);
        if (name.EndsWith(".glb.gz", StringComparison.OrdinalIgnoreCase))
        {
            return name.Substring(0, name.Length - 7);
        }
        return Path.GetFileNameWithoutExtension(name);
    }

    public static string ComputeSha256Hex(byte[] bytes)
    {
        using (var sha = SHA256.Create())
        {
            var hash = sha.ComputeHash(bytes);
            var sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++)
            {
                sb.Append(hash[i].ToString("x2"));
            }
            return sb.ToString();
        }
    }

    public static string ComputeFileSha256Hex(string filePath)
    {
        using (var stream = File.OpenRead(filePath))
        using (var sha = SHA256.Create())
        {
            var hash = sha.ComputeHash(stream);
            var sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++)
            {
                sb.Append(hash[i].ToString("x2"));
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// Builds the uploadable binary payload for any local CustomModelDescriptor.
    /// - AssetBundle: raw bundle bytes
    /// - Single OBJ file: zips the .obj plus any matching .mtl / model.json / textures in the same folder if referenced, or raw .obj if standalone
    /// - OBJ directory: zips all allowed model files inside the directory deterministically
    /// - Already-zipped .ckobj/.zip: raw bytes
    /// </summary>
    public static byte[] BuildUploadPayload(CustomModelDescriptor descriptor, out string fileName, out CustomModelFormat uploadFormat)
    {
        if (descriptor == null || CustomKit.IsNullOrWhiteSpace(descriptor.LocalPath))
        {
            throw new InvalidOperationException("Cannot build payload: local path is missing.");
        }

        if (descriptor.Format == CustomModelFormat.AssetBundle)
        {
            uploadFormat = CustomModelFormat.AssetBundle;
            fileName = Path.GetFileName(descriptor.LocalPath);
            return File.ReadAllBytes(descriptor.LocalPath);
        }

        if (descriptor.Format == CustomModelFormat.Glb)
        {
            uploadFormat = CustomModelFormat.Glb;
            var raw = File.ReadAllBytes(descriptor.LocalPath);
            var origName = Path.GetFileName(descriptor.LocalPath);
            if (IsGzipBytes(raw))
            {
                fileName = origName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? origName : origName + ".gz";
                return raw;
            }

            fileName = origName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? origName : origName + ".gz";
            return CompressGzip(raw);
        }

        if (descriptor.Format == CustomModelFormat.ObjPackage && File.Exists(descriptor.LocalPath))
        {
            uploadFormat = CustomModelFormat.ObjPackage;
            fileName = Path.GetFileName(descriptor.LocalPath);
            return File.ReadAllBytes(descriptor.LocalPath);
        }

        if (Directory.Exists(descriptor.LocalPath))
        {
            uploadFormat = CustomModelFormat.ObjPackage;
            fileName = SanitizeFileName(descriptor.DisplayName) + ".ckobj";
            return PackDirectoryToZipBytes(descriptor.LocalPath);
        }

        if (File.Exists(descriptor.LocalPath) &&
            descriptor.LocalPath.EndsWith(".obj", StringComparison.OrdinalIgnoreCase))
        {
            // Check for companion .mtl or .json with same base name
            var dir = Path.GetDirectoryName(descriptor.LocalPath);
            var baseName = Path.GetFileNameWithoutExtension(descriptor.LocalPath);
            var companions = CollectSingleObjCompanions(descriptor.LocalPath, dir, baseName);

            if (companions.Count > 1)
            {
                uploadFormat = CustomModelFormat.ObjPackage;
                fileName = SanitizeFileName(baseName) + ".ckobj";
                return PackFilesToZipBytes(companions);
            }

            uploadFormat = CustomModelFormat.Obj;
            fileName = Path.GetFileName(descriptor.LocalPath);
            return File.ReadAllBytes(descriptor.LocalPath);
        }

        throw new FileNotFoundException("Model path not found.", descriptor.LocalPath);
    }

    private static List<KeyValuePair<string, string>> CollectSingleObjCompanions(string objPath, string dir, string baseName)
    {
        var files = new List<KeyValuePair<string, string>>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Action<string> tryAdd = path =>
        {
            if (CustomKit.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            var full = Path.GetFullPath(path);
            if (!seen.Add(full)) return;
            files.Add(new KeyValuePair<string, string>(Path.GetFileName(full), full));
        };

        tryAdd(objPath);
        tryAdd(Path.Combine(dir, baseName + ".mtl"));
        tryAdd(Path.Combine(dir, baseName + ".json"));
        tryAdd(Path.Combine(dir, baseName + ".png"));
        tryAdd(Path.Combine(dir, baseName + ".jpg"));
        tryAdd(Path.Combine(dir, baseName + ".jpeg"));

        // Also inspect mtllib references inside the .obj and map_Kd/map_Bump inside referenced .mtl
        try
        {
            foreach (var line in File.ReadAllLines(objPath))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("mtllib ", StringComparison.OrdinalIgnoreCase))
                {
                    var mtlRel = trimmed.Substring(7).Trim();
                    var mtlPath = Path.Combine(dir, mtlRel);
                    tryAdd(mtlPath);
                    if (File.Exists(mtlPath))
                    {
                        foreach (var mtlLine in File.ReadAllLines(mtlPath))
                        {
                            var mt = mtlLine.Trim();
                            if (mt.StartsWith("map_Kd ", StringComparison.OrdinalIgnoreCase) ||
                                mt.StartsWith("map_Bump ", StringComparison.OrdinalIgnoreCase) ||
                                mt.StartsWith("bump ", StringComparison.OrdinalIgnoreCase))
                            {
                                var parts = mt.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                                if (parts.Length >= 2)
                                {
                                    var texRel = parts[parts.Length - 1];
                                    tryAdd(Path.Combine(dir, texRel));
                                }
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            CustomKit.LogWarning($"Failed scanning OBJ companions for {objPath}: {ex.Message}");
        }

        return files;
    }

    public static byte[] PackDirectoryToZipBytes(string directoryPath)
    {
        var allFiles = Directory.GetFiles(directoryPath, "*", SearchOption.AllDirectories);
        Array.Sort(allFiles, StringComparer.OrdinalIgnoreCase);

        var rootFull = Path.GetFullPath(directoryPath);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar.ToString()))
        {
            rootFull += Path.DirectorySeparatorChar;
        }

        var entries = new List<KeyValuePair<string, string>>();
        foreach (var file in allFiles)
        {
            var ext = Path.GetExtension(file);
            if (!IsAllowedPackageExtension(ext)) continue;

            var full = Path.GetFullPath(file);
            var rel = full.Substring(rootFull.Length).Replace('\\', '/');
            entries.Add(new KeyValuePair<string, string>(rel, full));
        }

        return PackFilesToZipBytes(entries);
    }

    private static byte[] PackFilesToZipBytes(List<KeyValuePair<string, string>> entries)
    {
        using (var ms = new MemoryStream())
        using (var zip = new ZipOutputStream(ms))
        {
            zip.SetLevel(6);
            var fixedTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            foreach (var kv in entries)
            {
                var data = File.ReadAllBytes(kv.Value);
                var entry = new ZipEntry(kv.Key)
                {
                    DateTime = fixedTime,
                    Size = data.Length
                };
                zip.PutNextEntry(entry);
                zip.Write(data, 0, data.Length);
                zip.CloseEntry();
            }

            zip.IsStreamOwner = false;
            zip.Finish();
            zip.Close();
            return ms.ToArray();
        }
    }

    /// <summary>
    /// Safely extracts a .ckobj/.zip package to a destination directory, preventing Zip Slip path traversal
    /// and restricting extracted file types to safe model/texture/metadata formats.
    /// </summary>
    public static string ExtractPackageToDirectory(string zipFilePath, string targetDirectory)
    {
        if (!Directory.Exists(targetDirectory))
        {
            Directory.CreateDirectory(targetDirectory);
        }

        var targetRoot = Path.GetFullPath(targetDirectory);
        if (!targetRoot.EndsWith(Path.DirectorySeparatorChar.ToString()))
        {
            targetRoot += Path.DirectorySeparatorChar;
        }

        var buffer = new byte[8192];
        using (var fs = File.OpenRead(zipFilePath))
        using (var zis = new ZipInputStream(fs))
        {
            ZipEntry entry;
            while ((entry = zis.GetNextEntry()) != null)
            {
                if (entry.IsDirectory) continue;

                var entryName = (entry.Name ?? string.Empty).Replace('\\', '/').TrimStart('/');
                if (CustomKit.IsNullOrWhiteSpace(entryName) || entryName.Contains(".."))
                {
                    continue;
                }

                var ext = Path.GetExtension(entryName);
                if (!IsAllowedPackageExtension(ext))
                {
                    continue;
                }

                var destPath = Path.GetFullPath(Path.Combine(targetRoot, entryName.Replace('/', Path.DirectorySeparatorChar)));
                if (!destPath.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase))
                {
                    continue; // Zip Slip protection
                }

                var destDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }

                using (var outStream = File.Create(destPath))
                {
                    int read;
                    while ((read = zis.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        outStream.Write(buffer, 0, read);
                    }
                }
            }
        }

        return targetDirectory;
    }

    public static ModelTransformConfig TryLoadSidecarMetadata(string path)
    {
        try
        {
            string jsonPath = null;
            if (Directory.Exists(path))
            {
                var candidate = Path.Combine(path, "model.json");
                if (File.Exists(candidate)) jsonPath = candidate;
            }
            else if (File.Exists(path))
            {
                var dir = Path.GetDirectoryName(path);
                var modelBase = GetModelBaseName(path);
                var simpleBase = Path.GetFileNameWithoutExtension(path);
                var candidate1 = Path.Combine(dir, modelBase + ".json");
                var candidate2 = Path.Combine(dir, simpleBase + ".json");
                var candidate3 = Path.Combine(dir, "model.json");
                if (File.Exists(candidate1)) jsonPath = candidate1;
                else if (File.Exists(candidate2)) jsonPath = candidate2;
                else if (File.Exists(candidate3)) jsonPath = candidate3;
            }

            if (jsonPath != null)
            {
                var text = File.ReadAllText(jsonPath, Encoding.UTF8);
                var json = JsonMapper.ToObject(text);
                return ModelTransformConfig.FromJson(json);
            }
        }
        catch (Exception ex)
        {
            CustomKit.LogWarning($"Failed to parse sidecar metadata for {path}: {ex.Message}");
        }

        return ModelTransformConfig.Default();
    }

    public static string SanitizeFileName(string name)
    {
        if (CustomKit.IsNullOrWhiteSpace(name)) return "model";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            var isBad = false;
            for (int i = 0; i < invalid.Length; i++)
            {
                if (ch == invalid[i])
                {
                    isBad = true;
                    break;
                }
            }
            sb.Append(isBad ? '_' : ch);
        }
        return sb.ToString().Trim();
    }

    private static bool IsAllowedPackageExtension(string ext)
    {
        if (string.IsNullOrEmpty(ext)) return false;
        for (int i = 0; i < AllowedPackageExtensions.Length; i++)
        {
            if (string.Equals(ext, AllowedPackageExtensions[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
