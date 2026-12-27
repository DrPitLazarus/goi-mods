using LitJson;
using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace CustomKit.Models;

public enum CustomModelFormat
{
    Unknown = 0,
    AssetBundle = 1,
    Obj = 2,
    ObjPackage = 3, // ZIP archive containing .obj + .mtl + textures + optional model.json
    Glb = 4         // Binary glTF 2.0 (.glb) with embedded meshes, skeleton/skinning, and textures
}

public enum CustomModelSource
{
    Local = 0,
    ServerCatalog = 1,
    RemoteCache = 2
}

/// <summary>
/// Optional transform and rigging hints stored in model.json (or sent in API metadata).
/// </summary>
public class ModelTransformConfig
{
    public string DisplayName { get; set; }
    public string Author { get; set; }
    public string Description { get; set; }
    public string AssetName { get; set; } // Optional specific prefab name inside an AssetBundle
    public string AttachBone { get; set; } // Optional bone path/name on PlayerRig (e.g. "Hips", "Head"). Empty = rig root.
    public bool RebindSkeleton { get; set; } = true; // Attempt to rebind/retarget SkinnedMeshRenderer bones to GoI PlayerRig
    public bool EnablePhysics { get; set; } = true;  // Enable spring-bone physics on secondary hair/skirt/cloth chains
    public string Shading { get; set; } // Optional per-model shading override: "unlit", "diffuse", or "auto"
    public bool AutoScale { get; set; } = false; // If true, normalize height to TargetHeight (~1.75m)
    public bool AutoScaleSpecified { get; set; } = false; // Tracks whether model.json explicitly specified autoScale
    public float TargetHeight { get; set; } = 1.75f;
    public Vector3 PositionOffset { get; set; } = Vector3.zero;
    public Vector3 RotationOffset { get; set; } = Vector3.zero;
    public Vector3 Scale { get; set; } = Vector3.one;
    public Dictionary<string, string> BoneMap { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public static ModelTransformConfig Default()
    {
        return new ModelTransformConfig();
    }

    public static ModelTransformConfig FromJson(JsonData data)
    {
        var cfg = new ModelTransformConfig();
        if (data == null || !data.IsObject) return cfg;

        cfg.DisplayName = ReadString(data, "displayName", null);
        cfg.Author = ReadString(data, "author", null);
        cfg.Description = ReadString(data, "description", null);
        cfg.AssetName = ReadString(data, "assetName", null);
        cfg.AttachBone = ReadString(data, "attachBone", null);
        cfg.RebindSkeleton = ReadBool(data, "rebindSkeleton", true);
        cfg.EnablePhysics = ReadBool(data, "enablePhysics", true);
        cfg.Shading = ReadString(data, "shading", null);
        if (HasKey(data, "autoScale"))
        {
            cfg.AutoScaleSpecified = true;
            cfg.AutoScale = ReadBool(data, "autoScale", false);
        }
        cfg.TargetHeight = ReadFloat(data, "targetHeight", 1.75f);
        cfg.PositionOffset = ReadVector3(data, "positionOffset", Vector3.zero);
        cfg.RotationOffset = ReadVector3(data, "rotationOffset", Vector3.zero);
        cfg.Scale = ReadVector3(data, "scale", Vector3.one);

        if (HasKey(data, "boneMap") && data["boneMap"] != null && data["boneMap"].IsObject)
        {
            var mapObj = (IDictionary)data["boneMap"];
            foreach (DictionaryEntry entry in mapObj)
            {
                var k = entry.Key?.ToString();
                var v = entry.Value?.ToString();
                if (!CustomKit.IsNullOrWhiteSpace(k) && !CustomKit.IsNullOrWhiteSpace(v))
                {
                    cfg.BoneMap[k] = v;
                }
            }
        }

        if (cfg.Scale == Vector3.zero)
        {
            cfg.Scale = Vector3.one;
        }
        return cfg;
    }

    public JsonData ToJsonData()
    {
        var json = new JsonData();
        if (!CustomKit.IsNullOrWhiteSpace(DisplayName)) json["displayName"] = DisplayName;
        if (!CustomKit.IsNullOrWhiteSpace(Author)) json["author"] = Author;
        if (!CustomKit.IsNullOrWhiteSpace(Description)) json["description"] = Description;
        if (!CustomKit.IsNullOrWhiteSpace(AssetName)) json["assetName"] = AssetName;
        if (!CustomKit.IsNullOrWhiteSpace(AttachBone)) json["attachBone"] = AttachBone;
        json["rebindSkeleton"] = RebindSkeleton;
        json["enablePhysics"] = EnablePhysics;
        if (!CustomKit.IsNullOrWhiteSpace(Shading)) json["shading"] = Shading;
        json["autoScale"] = AutoScale;
        json["targetHeight"] = (double)TargetHeight;
        json["positionOffset"] = Vector3ToJson(PositionOffset);
        json["rotationOffset"] = Vector3ToJson(RotationOffset);
        json["scale"] = Vector3ToJson(Scale);
        if (BoneMap != null && BoneMap.Count > 0)
        {
            var bm = new JsonData();
            foreach (var kv in BoneMap)
            {
                bm[kv.Key] = kv.Value;
            }
            json["boneMap"] = bm;
        }
        return json;
    }

    private static JsonData Vector3ToJson(Vector3 v)
    {
        var arr = new JsonData();
        arr.Add((double)v.x);
        arr.Add((double)v.y);
        arr.Add((double)v.z);
        return arr;
    }

    public static bool HasKey(JsonData data, string key)
    {
        return data != null && data.IsObject && ((IDictionary)data).Contains(key);
    }

    private static Vector3 ReadVector3(JsonData data, string key, Vector3 fallback)
    {
        if (!HasKey(data, key)) return fallback;
        var val = data[key];
        if (val == null) return fallback;

        if (val.IsArray && val.Count >= 3)
        {
            return new Vector3(
                ReadNumber(val[0], fallback.x),
                ReadNumber(val[1], fallback.y),
                ReadNumber(val[2], fallback.z));
        }

        if (val.IsObject)
        {
            return new Vector3(
                ReadFloat(val, "x", fallback.x),
                ReadFloat(val, "y", fallback.y),
                ReadFloat(val, "z", fallback.z));
        }

        return fallback;
    }

    public static string ReadString(JsonData data, string key, string fallback)
    {
        if (!HasKey(data, key)) return fallback;
        var val = data[key];
        if (val == null) return fallback;
        return val.ToString();
    }

    public static bool ReadBool(JsonData data, string key, bool fallback)
    {
        if (!HasKey(data, key)) return fallback;
        var val = data[key];
        if (val == null) return fallback;
        if (val.IsBoolean) return (bool)val;
        bool parsed;
        return bool.TryParse(val.ToString(), out parsed) ? parsed : fallback;
    }

    public static float ReadFloat(JsonData data, string key, float fallback)
    {
        if (!HasKey(data, key)) return fallback;
        return ReadNumber(data[key], fallback);
    }

    public static int ReadInt(JsonData data, string key, int fallback)
    {
        if (!HasKey(data, key)) return fallback;
        var val = data[key];
        if (val == null) return fallback;
        if (val.IsInt) return (int)val;
        if (val.IsLong) return (int)(long)val;
        int parsed;
        return int.TryParse(val.ToString(), out parsed) ? parsed : fallback;
    }

    public static long ReadLong(JsonData data, string key, long fallback)
    {
        if (!HasKey(data, key)) return fallback;
        var val = data[key];
        if (val == null) return fallback;
        if (val.IsLong) return (long)val;
        if (val.IsInt) return (int)val;
        long parsed;
        return long.TryParse(val.ToString(), out parsed) ? parsed : fallback;
    }

    private static float ReadNumber(JsonData val, float fallback)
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

/// <summary>
/// Represents a discovered custom model (either local file/folder, server catalog entry, or cached remote download).
/// </summary>
public class CustomModelDescriptor
{
    /// <summary>
    /// Unique identifier for this model. Typically the lowercase SHA-256 hex digest of its package bytes,
    /// or a server-assigned ID.
    /// </summary>
    public string ModelId { get; set; }

    public string DisplayName { get; set; }
    public CustomModelFormat Format { get; set; }
    public CustomModelSource Source { get; set; }

    /// <summary>
    /// Path on local disk: either an .assetbundle/.unity3d file, a .obj file, a .ckobj/.zip archive, or a directory containing model.obj.
    /// Null if not yet downloaded locally.
    /// </summary>
    public string LocalPath { get; set; }

    /// <summary>
    /// Remote download URL provided by the CustomKit backend API.
    /// </summary>
    public string DownloadUrl { get; set; }

    /// <summary>
    /// Lowercase SHA-256 hash of the uploaded/downloadable file payload.
    /// </summary>
    public string Sha256 { get; set; }

    public long FileSizeBytes { get; set; }
    public ModelTransformConfig TransformConfig { get; set; } = ModelTransformConfig.Default();

    public string GetFormatLabel()
    {
        switch (Format)
        {
            case CustomModelFormat.AssetBundle: return "Bundle";
            case CustomModelFormat.Obj: return "OBJ";
            case CustomModelFormat.ObjPackage: return "OBJ+Pack";
            case CustomModelFormat.Glb: return "GLB";
            default: return "Model";
        }
    }

    public string GetFormatWireName()
    {
        switch (Format)
        {
            case CustomModelFormat.AssetBundle: return "assetbundle";
            case CustomModelFormat.Obj: return "obj";
            case CustomModelFormat.ObjPackage: return "obj_zip";
            case CustomModelFormat.Glb: return "glb";
            default: return "unknown";
        }
    }

    public static CustomModelFormat ParseFormatWireName(string wire)
    {
        if (CustomKit.IsNullOrWhiteSpace(wire)) return CustomModelFormat.Unknown;
        switch (wire.Trim().ToLowerInvariant())
        {
            case "assetbundle":
            case "bundle":
            case "unity3d":
                return CustomModelFormat.AssetBundle;
            case "obj":
                return CustomModelFormat.Obj;
            case "obj_zip":
            case "objpackage":
            case "ckobj":
            case "zip":
                return CustomModelFormat.ObjPackage;
            case "glb":
            case "gltf":
                return CustomModelFormat.Glb;
            default:
                return CustomModelFormat.Unknown;
        }
    }
}

/// <summary>
/// Represents which custom model a specific Guns of Icarus UserId currently has equipped.
/// </summary>
public class PlayerModelAssignment
{
    public int UserId { get; set; }
    public string ModelId { get; set; }
    public string DisplayName { get; set; }
    public CustomModelFormat Format { get; set; }
    public string Sha256 { get; set; }
    public string DownloadUrl { get; set; }
    public long FileSizeBytes { get; set; }
    public string UpdatedAt { get; set; }
    public ModelTransformConfig TransformConfig { get; set; } = ModelTransformConfig.Default();

    // Synced per-player facial expression settings from customkit_player_loadout.metadata
    public string FaceExpression { get; set; }
    public bool? FaceEnabled { get; set; }
    public bool? FaceBlink { get; set; }
    public bool HasFaceMetadata => !CustomKit.IsNullOrWhiteSpace(FaceExpression) || FaceEnabled.HasValue || FaceBlink.HasValue;

    public bool HasSameFaceSettings(PlayerModelAssignment other)
    {
        if (other == null) return false;
        return string.Equals(FaceExpression ?? string.Empty, other.FaceExpression ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
               FaceEnabled == other.FaceEnabled &&
               FaceBlink == other.FaceBlink;
    }

    public bool HasModel => !CustomKit.IsNullOrWhiteSpace(ModelId);

    public CustomModelDescriptor ToDescriptor(string localPath)
    {
        return new CustomModelDescriptor
        {
            ModelId = ModelId,
            DisplayName = CustomKit.IsNullOrWhiteSpace(DisplayName) ? ModelId : DisplayName,
            Format = Format,
            Source = CustomModelSource.RemoteCache,
            LocalPath = localPath,
            DownloadUrl = DownloadUrl,
            Sha256 = Sha256,
            FileSizeBytes = FileSizeBytes,
            TransformConfig = TransformConfig ?? ModelTransformConfig.Default()
        };
    }

    public static PlayerModelAssignment FromJson(int userId, JsonData data)
    {
        if (data == null || !data.IsObject) return null;

        var modelId = ModelTransformConfig.ReadString(data, "modelId", null);
        if (CustomKit.IsNullOrWhiteSpace(modelId)) return null;

        var assignment = new PlayerModelAssignment
        {
            UserId = ModelTransformConfig.ReadInt(data, "userId", userId),
            ModelId = modelId,
            DisplayName = ModelTransformConfig.ReadString(data, "displayName", modelId),
            Format = CustomModelDescriptor.ParseFormatWireName(ModelTransformConfig.ReadString(data, "format", null)),
            Sha256 = ModelTransformConfig.ReadString(data, "sha256", modelId),
            DownloadUrl = ModelTransformConfig.ReadString(data, "downloadUrl", null),
            FileSizeBytes = ModelTransformConfig.ReadLong(data, "fileSize", 0),
            UpdatedAt = ModelTransformConfig.ReadString(data, "updatedAt", null)
        };

        if (ModelTransformConfig.HasKey(data, "metadata") && data["metadata"] != null && data["metadata"].IsObject)
        {
            var meta = data["metadata"];
            assignment.TransformConfig = ModelTransformConfig.FromJson(meta);
            assignment.FaceExpression = ModelTransformConfig.ReadString(meta, "faceExpression", null);
            if (ModelTransformConfig.HasKey(meta, "faceEnabled"))
            {
                assignment.FaceEnabled = ModelTransformConfig.ReadBool(meta, "faceEnabled", true);
            }
            if (ModelTransformConfig.HasKey(meta, "faceBlink"))
            {
                assignment.FaceBlink = ModelTransformConfig.ReadBool(meta, "faceBlink", true);
            }
        }

        return assignment;
    }
}
