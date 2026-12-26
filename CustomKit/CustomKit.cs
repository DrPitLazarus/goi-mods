using BepInEx;
using BepInEx.Configuration;
using CustomKit.Models;
using CustomKit.Sync;
using CustomKit.UI;
using HarmonyLib;
using MuseBase.Multiplayer;
using MuseBase.Multiplayer.Unity;
using System;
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
    public static ConfigEntry<bool> ShowOtherPlayersCustomModels { get; private set; }
    public static ConfigEntry<bool> HideLocalModelInFirstPerson { get; private set; }
    public static ConfigEntry<float> ModelBrightness { get; private set; }
    public static ConfigEntry<string> ModelShading { get; private set; }
    public static ConfigEntry<bool> HelmStepStool { get; private set; }
    public static ConfigEntry<bool> HelmBottomWheel { get; private set; }
    public static ConfigEntry<bool> EnableSpringPhysics { get; private set; }
    public static ConfigEntry<float> PhysicsIntensity { get; private set; }
    public static ConfigEntry<bool> EnableFacialExpressions { get; private set; }
    public static ConfigEntry<bool> EnableAutoBlink { get; private set; }
    public static ConfigEntry<string> DefaultExpression { get; private set; }
    public static ConfigEntry<bool> ApplyLocalModelToAi { get; private set; }
    public static ConfigEntry<int> MaxDownloadSizeMB { get; private set; }
    public static ConfigEntry<float> SyncIntervalSeconds { get; private set; }
    public static ConfigEntry<string> LastEquippedModelId { get; private set; }
    public static ConfigEntry<bool> AutoUploadOnEquip { get; private set; }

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
            25,
            "Maximum allowed file size (in MB) when downloading remote player models.");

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
            "Auto",
            "Shading mode for GLB models: 'Auto' (Unlit for face/unlit materials, Diffuse for body), 'Diffuse' (lit), or 'Unlit' (flat anime/toon look, no harsh face shadows).");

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

        LastEquippedModelId = Config.Bind(
            "State",
            "LastEquippedModelId",
            "",
            "Model ID or local filename last equipped by the local player.");
    }

    public static void Log(string message)
    {
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
        var frame = new StackFrame(1, false);
        var classFullName = frame.GetMethod()?.DeclaringType?.FullName ?? nameof(CustomKit);
        UnityEngine.Debug.Log($"{timestamp} [INFO] {classFullName} - {message}");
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

        CustomKit.Log("Initializing CustomKit services...");
        _gameObject = new GameObject(PluginInfo.PLUGIN_NAME);
        DontDestroyOnLoad(_gameObject);

        Instance = _gameObject.AddComponent<CustomKitManager>();
        ModelLibrary = _gameObject.AddComponent<ModelLibrary>();
        SyncService = _gameObject.AddComponent<ModelSyncService>();
        UpdateChecker = _gameObject.AddComponent<UpdateChecker>();
    }

    private void Start()
    {
        CustomKit.Log("CustomKitManager started.");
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
