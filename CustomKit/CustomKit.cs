using BepInEx;
using BepInEx.Configuration;
using CustomKit.Models;
using CustomKit.Sync;
using CustomKit.UI;
using HarmonyLib;
using MuseBase.Multiplayer;
using MuseBase.Multiplayer.Unity;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEngine;

namespace CustomKit;

[BepInPlugin(PluginInfo.PLUGIN_GUID, PluginInfo.PLUGIN_NAME, PluginInfo.PLUGIN_VERSION)]
public class CustomKit : BaseUnityPlugin
{
    public static CustomKit Instance { get; private set; }

    private Harmony _harmony;

    // Configuration entries (persisted in BepInEx/config/CustomKit.cfg)
    public static ConfigEntry<string> ApiBaseUrl { get; private set; }
    public static ConfigEntry<string> DevApiBaseUrl { get; private set; }
    public static ConfigEntry<bool> IsDevMode { get; private set; }
    public static ConfigEntry<bool> EnableCustomModels { get; private set; }
    public static ConfigEntry<bool> ShowLocalPlayerCustomModel { get; private set; }
    public static ConfigEntry<bool> ShowOtherPlayersCustomModels { get; private set; }
    public static ConfigEntry<bool> HideLocalModelInFirstPerson { get; private set; }
    public static ConfigEntry<float> ModelBrightness { get; private set; }
    public static ConfigEntry<string> ModelShading { get; private set; }
    public static ConfigEntry<string> PerModelShading { get; private set; }
    public static ConfigEntry<bool> HelmStepStool { get; private set; }
    public static ConfigEntry<bool> HelmBottomWheel { get; private set; }
    public static ConfigEntry<bool> EnableSpringPhysics { get; private set; }
    public static ConfigEntry<float> PhysicsIntensity { get; private set; }
    public static ConfigEntry<bool> EnableFacialExpressions { get; private set; }
    public static ConfigEntry<bool> EnableAutoBlink { get; private set; }
    public static ConfigEntry<string> DefaultExpression { get; private set; }
    public static ConfigEntry<bool> ApplyLocalModelToAi { get; private set; }
    public static ConfigEntry<bool> EnableDebugLogging { get; private set; }
    public static ConfigEntry<int> MaxDownloadSizeMB { get; private set; }
    public static ConfigEntry<float> SyncIntervalSeconds { get; private set; }
    public static ConfigEntry<string> LastEquippedModelId { get; private set; }
    public static ConfigEntry<string> LastEquippedModelByUser { get; private set; }
    public static ConfigEntry<string> FaceSettingsByUser { get; private set; }
    public static ConfigEntry<bool> AutoUploadOnEquip { get; private set; }
    public static ConfigEntry<string> ClientAuthToken { get; private set; }

    public static string PluginDirectory { get; private set; }
    public static string ModelsDirectory { get; private set; }
    public static string CacheDirectory { get; private set; }

    private void Awake()
    {
        Instance = this;

        PluginDirectory = Path.GetDirectoryName(Info.Location);
        if (string.IsNullOrEmpty(PluginDirectory))
        {
            PluginDirectory = Path.Combine(Paths.PluginPath, PluginInfo.PLUGIN_NAME);
        }
        ModelsDirectory = Path.Combine(PluginDirectory, "Models");
        CacheDirectory = Path.Combine(PluginDirectory, "Cache");

        EnsureDirectories();
        BindConfig();

        _harmony = new Harmony(PluginInfo.PLUGIN_GUID);
        _harmony.PatchAll();

        Log($"{PluginInfo.PLUGIN_NAME} {PluginInfo.PLUGIN_VERSION} loaded! Models folder: {ModelsDirectory}");
    }

    private void EnsureDirectories()
    {
        try
        {
            if (!Directory.Exists(ModelsDirectory))
            {
                Directory.CreateDirectory(ModelsDirectory);
            }
            if (!Directory.Exists(CacheDirectory))
            {
                Directory.CreateDirectory(CacheDirectory);
            }
        }
        catch (Exception ex)
        {
            LogError($"Failed to create plugin directories: {ex.Message}");
        }
    }

    private void BindConfig()
    {
        ApiBaseUrl = Config.Bind(
            "Network",
            "ApiBaseUrl",
            "https://goi-library.drpitlazar.us/api/customkit/",
            "Production CustomKit backend API base URL (must end with '/').");

        DevApiBaseUrl = Config.Bind(
            "Network",
            "DevApiBaseUrl",
            "http://localhost:5173/api/customkit/",
            "Development CustomKit backend API base URL.");

        IsDevMode = Config.Bind(
            "Network",
            "IsDevMode",
            false,
            "Use DevApiBaseUrl instead of ApiBaseUrl.");

        SyncIntervalSeconds = Config.Bind(
            "Network",
            "SyncIntervalSeconds",
            15f,
            "How often (in seconds) to poll the backend for other players' custom models.");

        MaxDownloadSizeMB = Config.Bind(
            "Network",
            "MaxDownloadSizeMB",
            10,
            "Maximum allowed file size (in MB) when uploading or downloading custom player models.");

        AutoUploadOnEquip = Config.Bind(
            "Network",
            "AutoUploadOnEquip",
            true,
            "Automatically upload local custom models to the backend when equipping so other CustomKit users can see them.");

        EnableCustomModels = Config.Bind(
            "Rendering",
            "EnableCustomModels",
            true,
            "Master toggle for rendering custom player models.");

        ShowLocalPlayerCustomModel = Config.Bind(
            "Rendering",
            "ShowLocalPlayerCustomModel",
            true,
            "Whether to render your own custom model.");

        ShowOtherPlayersCustomModels = Config.Bind(
            "Rendering",
            "ShowOtherPlayersCustomModels",
            true,
            "Whether to download and render custom models worn by other CustomKit users.");

        HideLocalModelInFirstPerson = Config.Bind(
            "Rendering",
            "HideLocalModelInFirstPerson",
            true,
            "Hide your own custom model while in first-person view so it does not obstruct the camera.");

        ModelBrightness = Config.Bind(
            "Rendering",
            "ModelBrightness",
            0.70f,
            "Diffuse brightness multiplier (0.2 - 1.5) for GLB/OBJ models to match GoI's lighting.");

        ModelShading = Config.Bind(
            "Rendering",
            "ModelShading",
            "Unlit",
            "Default shading mode for GLB models: 'Unlit' (default, flat anime/toon look), 'Diffuse' (lit), or 'Auto' (Unlit for face/unlit materials, Diffuse for body).");

        PerModelShading = Config.Bind(
            "Rendering",
            "PerModelShading",
            "",
            "Per-model shading overrides (semicolon-separated 'modelName=Diffuse;other=Auto'). Use '/customkit shading <diffuse|unlit|auto|default>' in chat.");

        HelmStepStool = Config.Bind(
            "Rendering",
            "HelmStepStool",
            true,
            "Give shorter custom characters a wooden step-stool when using the Captain's Wheel so they can reach the controls.");

        HelmBottomWheel = Config.Bind(
            "Rendering",
            "HelmBottomWheel",
            true,
            "When HelmStepStool is disabled, let shorter characters stand on the deck and spin the Captain's Wheel from the bottom rim.");

        EnableSpringPhysics = Config.Bind(
            "Rendering",
            "EnableSpringPhysics",
            true,
            "Enable dynamic spring-bone physics for hair, skirts, dresses, ribbons, capes, tails, and ears.");

        PhysicsIntensity = Config.Bind(
            "Rendering",
            "PhysicsIntensity",
            1.0f,
            "Multiplier (0.0 - 2.0) controlling how lively spring-bone hair/skirt physics feel.");

        EnableFacialExpressions = Config.Bind(
            "Rendering",
            "EnableFacialExpressions",
            true,
            "Enable facial expressions and natural blinking on custom models.");

        EnableAutoBlink = Config.Bind(
            "Rendering",
            "EnableAutoBlink",
            true,
            "Enable natural periodic blinking on custom models with eyelid rigs or blink blendshapes.");

        DefaultExpression = Config.Bind(
            "Rendering",
            "DefaultExpression",
            "neutral",
            "Default facial expression preset: neutral, smile, happy, sad, angry, surprised, smug, or sleepy.");

        ApplyLocalModelToAi = Config.Bind(
            "Testing",
            "ApplyLocalModelToAi",
            false,
            "Test mode: replace AI player models with your currently equipped custom model to preview how other players look (e.g. manning guns or repairing).");

        EnableDebugLogging = Config.Bind(
            "Testing",
            "EnableDebugLogging",
            false,
            "Enable verbose debug logging (GLB load timings, material/bone/spring/face diagnostics, UI hierarchy, sync details).");

        LastEquippedModelId = Config.Bind(
            "State",
            "LastEquippedModelId",
            "",
            "Legacy single-user equipped model ID (automatically migrated to LastEquippedModelByUser).");

        LastEquippedModelByUser = Config.Bind(
            "State",
            "LastEquippedModelByUser",
            "",
            "Per-account last equipped model IDs (semicolon-separated 'userId=modelId') so multiple accounts sharing a PC keep separate loadouts.");

        FaceSettingsByUser = Config.Bind(
            "State",
            "FaceSettingsByUser",
            "",
            "Per-account facial expression settings (semicolon-separated 'userId=enabled,blink,expression').");

        ClientAuthToken = Config.Bind(
            "State",
            "ClientAuthToken",
            "",
            "Auto-generated per-client secret token used to bind your GoI userId on the CustomKit server so other users cannot overwrite your loadout. Do not share.");

        EnsureClientAuthToken();
    }

    private static void EnsureClientAuthToken()
    {
        if (ClientAuthToken == null) return;
        if (!IsNullOrWhiteSpace(ClientAuthToken.Value) && ClientAuthToken.Value.Trim().Length >= 32) return;

        var bytes = new byte[32];
        var rng = new System.Security.Cryptography.RNGCryptoServiceProvider();
        rng.GetBytes(bytes);
        var sb = new System.Text.StringBuilder(64);
        for (int i = 0; i < bytes.Length; i++)
        {
            sb.Append(bytes[i].ToString("x2"));
        }
        ClientAuthToken.Value = sb.ToString();
    }

    public static bool IsDebugLoggingEnabled => EnableDebugLogging != null && EnableDebugLogging.Value;

    public static void Log(string message)
    {
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
        var frame = new StackFrame(1, false);
        var classFullName = frame.GetMethod()?.DeclaringType?.FullName ?? nameof(CustomKit);
        UnityEngine.Debug.Log($"{timestamp} [INFO] {classFullName} - {message}");
    }

    public static void LogDebug(string message)
    {
        if (!IsDebugLoggingEnabled) return;
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
        var frame = new StackFrame(1, false);
        var classFullName = frame.GetMethod()?.DeclaringType?.FullName ?? nameof(CustomKit);
        UnityEngine.Debug.Log($"{timestamp} [DEBUG] {classFullName} - {message}");
    }

    public static void LogWarning(string message)
    {
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
        var frame = new StackFrame(1, false);
        var classFullName = frame.GetMethod()?.DeclaringType?.FullName ?? nameof(CustomKit);
        UnityEngine.Debug.LogWarning($"{timestamp} [WARN] {classFullName} - {message}");
    }

    public static void LogError(string message)
    {
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
        var frame = new StackFrame(1, false);
        var classFullName = frame.GetMethod()?.DeclaringType?.FullName ?? nameof(CustomKit);
        UnityEngine.Debug.LogError($"{timestamp} [ERROR] {classFullName} - {message}");
    }

    /// <summary>
    /// Add a red console message to the chat. Only visible to the local player.
    /// </summary>
    public static void SendConsoleChatMessage(string message)
    {
        try
        {
            if (MuseWorldClient.Instance != null && MuseWorldClient.Instance.ChatHandler != null)
            {
                MuseWorldClient.Instance.ChatHandler.AddMessage(ChatMessage.Console(message));
            }
        }
        catch (Exception ex)
        {
            LogWarning($"Could not send console chat message: {ex.Message}");
        }
    }

    public static string GetApiUrl(string endpoint)
    {
        var baseUrl = (IsDevMode != null && IsDevMode.Value)
            ? DevApiBaseUrl.Value
            : ApiBaseUrl.Value;

        if (string.IsNullOrEmpty(baseUrl))
        {
            baseUrl = "https://goi-library.drpitlazar.us/api/customkit/";
        }
        if (!baseUrl.EndsWith("/"))
        {
            baseUrl += "/";
        }
        var cleanEndpoint = endpoint ?? string.Empty;
        if (cleanEndpoint.StartsWith("/"))
        {
            cleanEndpoint = cleanEndpoint.Substring(1);
        }
        return baseUrl + cleanEndpoint;
    }

    public static bool IsNullOrWhiteSpace(string value)
    {
        return string.IsNullOrEmpty(value) || value.Trim().Length == 0;
    }

    public static string NormalizeShadingMode(string mode)
    {
        if (IsNullOrWhiteSpace(mode)) return null;
        var lower = mode.Trim().ToLowerInvariant();
        if (lower == "unlit") return "Unlit";
        if (lower == "diffuse" || lower == "lit") return "Diffuse";
        if (lower == "auto") return "Auto";
        return null;
    }

    private static Dictionary<string, string> ParsePerModelShadingMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var raw = PerModelShading != null ? PerModelShading.Value : null;
        if (IsNullOrWhiteSpace(raw)) return map;

        var entries = raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i].Trim();
            int eq = entry.IndexOf('=');
            if (eq <= 0 || eq + 1 >= entry.Length) continue;
            var key = entry.Substring(0, eq).Trim();
            var val = NormalizeShadingMode(entry.Substring(eq + 1));
            if (!IsNullOrWhiteSpace(key) && val != null)
            {
                map[key] = val;
            }
        }
        return map;
    }

    public static string GetModelShadingOverride(string modelId, string displayName)
    {
        var map = ParsePerModelShadingMap();
        string val;
        if (!IsNullOrWhiteSpace(displayName) && map.TryGetValue(displayName.Trim(), out val)) return val;
        if (!IsNullOrWhiteSpace(modelId) && map.TryGetValue(modelId.Trim(), out val)) return val;
        return null;
    }

    public static void SetModelShadingOverride(string modelId, string displayName, string shadingMode)
    {
        if (PerModelShading == null) return;
        var map = ParsePerModelShadingMap();

        if (!IsNullOrWhiteSpace(modelId)) map.Remove(modelId.Trim());
        if (!IsNullOrWhiteSpace(displayName)) map.Remove(displayName.Trim());

        var normalized = NormalizeShadingMode(shadingMode);
        var storeKey = !IsNullOrWhiteSpace(displayName) ? displayName.Trim() : modelId?.Trim();
        if (normalized != null && !IsNullOrWhiteSpace(storeKey))
        {
            map[storeKey] = normalized;
        }

        var parts = new List<string>(map.Count);
        foreach (var kv in map)
        {
            parts.Add($"{kv.Key}={kv.Value}");
        }
        parts.Sort(StringComparer.OrdinalIgnoreCase);
        PerModelShading.Value = string.Join(";", parts.ToArray());
    }

    public static string ResolveEffectiveShading(string modelId, string displayName, ModelTransformConfig config)
    {
        var userOverride = GetModelShadingOverride(modelId, displayName);
        if (userOverride != null) return userOverride;

        var jsonOverride = config != null ? NormalizeShadingMode(config.Shading) : null;
        if (jsonOverride != null) return jsonOverride;

        var globalMode = ModelShading != null ? NormalizeShadingMode(ModelShading.Value) : null;
        return globalMode ?? "Unlit";
    }

    private static Dictionary<int, string> ParseUserStringMap(string raw)
    {
        var map = new Dictionary<int, string>();
        if (IsNullOrWhiteSpace(raw)) return map;

        var entries = raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i].Trim();
            int eq = entry.IndexOf('=');
            if (eq <= 0) continue;
            int uid;
            if (!int.TryParse(entry.Substring(0, eq).Trim(), out uid) || uid <= 0) continue;
            var val = eq + 1 < entry.Length ? entry.Substring(eq + 1).Trim() : string.Empty;
            map[uid] = val;
        }
        return map;
    }

    private static string SerializeUserStringMap(Dictionary<int, string> map)
    {
        var keys = new List<int>(map.Keys);
        keys.Sort();
        var parts = new List<string>(keys.Count);
        for (int i = 0; i < keys.Count; i++)
        {
            int uid = keys[i];
            parts.Add($"{uid}={map[uid] ?? string.Empty}");
        }
        return string.Join(";", parts.ToArray());
    }

    public static bool HasSavedUserModelEntry(int userId)
    {
        if (userId <= 0 || LastEquippedModelByUser == null) return false;
        var map = ParseUserStringMap(LastEquippedModelByUser.Value);
        return map.ContainsKey(userId);
    }

    public static bool TryGetSavedUserModelId(int userId, out string modelId)
    {
        modelId = null;
        if (userId <= 0) return false;

        var map = ParseUserStringMap(LastEquippedModelByUser != null ? LastEquippedModelByUser.Value : null);
        if (map.TryGetValue(userId, out modelId))
        {
            return true;
        }

        // One-time migration from legacy single-user LastEquippedModelId (only if no per-user entries exist yet)
        if (map.Count == 0 && LastEquippedModelId != null && !IsNullOrWhiteSpace(LastEquippedModelId.Value))
        {
            modelId = LastEquippedModelId.Value.Trim();
            SetSavedUserModelId(userId, modelId);
            SaveCurrentFaceSettingsForUser(userId);
            LastEquippedModelId.Value = string.Empty;
            return true;
        }

        return false;
    }

    public static void SetSavedUserModelId(int userId, string modelId)
    {
        if (userId <= 0 || LastEquippedModelByUser == null) return;
        var map = ParseUserStringMap(LastEquippedModelByUser.Value);
        map[userId] = (modelId ?? string.Empty).Trim();
        LastEquippedModelByUser.Value = SerializeUserStringMap(map);

        if (LastEquippedModelId != null && !IsNullOrWhiteSpace(LastEquippedModelId.Value))
        {
            LastEquippedModelId.Value = string.Empty;
        }
    }

    public static void SaveCurrentFaceSettingsForUser(int userId)
    {
        if (userId <= 0 || FaceSettingsByUser == null) return;
        bool faceOn = EnableFacialExpressions == null || EnableFacialExpressions.Value;
        bool blinkOn = EnableAutoBlink == null || EnableAutoBlink.Value;
        var expr = (DefaultExpression != null && !IsNullOrWhiteSpace(DefaultExpression.Value))
            ? DefaultExpression.Value.Trim().ToLowerInvariant()
            : "neutral";

        var map = ParseUserStringMap(FaceSettingsByUser.Value);
        map[userId] = $"{(faceOn ? "1" : "0")},{(blinkOn ? "1" : "0")},{expr}";
        FaceSettingsByUser.Value = SerializeUserStringMap(map);
    }

    public static bool LoadSavedFaceSettingsForUser(int userId, bool resetToDefaultsIfMissing = true)
    {
        if (userId <= 0) return false;

        var map = ParseUserStringMap(FaceSettingsByUser != null ? FaceSettingsByUser.Value : null);
        string raw;
        if (map.TryGetValue(userId, out raw) && !IsNullOrWhiteSpace(raw))
        {
            var parts = raw.Split(',');
            if (parts.Length >= 3)
            {
                if (EnableFacialExpressions != null) EnableFacialExpressions.Value = parts[0].Trim() != "0";
                if (EnableAutoBlink != null) EnableAutoBlink.Value = parts[1].Trim() != "0";
                if (DefaultExpression != null)
                {
                    var expr = parts[2].Trim().ToLowerInvariant();
                    DefaultExpression.Value = IsNullOrWhiteSpace(expr) ? "neutral" : expr;
                }
                FacialExpressionController.NotifySettingsChanged();
                return true;
            }
        }

        if (resetToDefaultsIfMissing)
        {
            if (EnableFacialExpressions != null) EnableFacialExpressions.Value = true;
            if (EnableAutoBlink != null) EnableAutoBlink.Value = true;
            if (DefaultExpression != null) DefaultExpression.Value = "neutral";
            FacialExpressionController.NotifySettingsChanged();
        }
        return false;
    }
}

[HarmonyPatch]
public class CustomKitManager : MonoBehaviour
{
    public static CustomKitManager Instance { get; private set; }
    public static UpdateChecker UpdateChecker { get; private set; }
    public static ModelLibrary ModelLibrary { get; private set; }
    public static ModelSyncService SyncService { get; private set; }

    private static GameObject _gameObject;
    private static bool _initialized = false;

    [HarmonyPatch(typeof(UIManager.UINewMainMenuState), nameof(UIManager.UINewMainMenuState.Enter))]
    [HarmonyPostfix]
    private static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        CustomKit.LogDebug("Initializing CustomKit services...");
        _gameObject = new GameObject(PluginInfo.PLUGIN_NAME);
        DontDestroyOnLoad(_gameObject);

        Instance = _gameObject.AddComponent<CustomKitManager>();
        ModelLibrary = _gameObject.AddComponent<ModelLibrary>();
        SyncService = _gameObject.AddComponent<ModelSyncService>();
        UpdateChecker = _gameObject.AddComponent<UpdateChecker>();
    }

    private void Start()
    {
        CustomKit.LogDebug("CustomKitManager started.");
        ModelLibrary.ScanLocalModels();
    }

    private void OnDestroy()
    {
        if (ModelLibrary != null)
        {
            ModelLibrary.UnloadAllTemplates();
        }
    }
}
