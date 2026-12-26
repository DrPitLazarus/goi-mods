using CustomKit.Models;
using HarmonyLib;
using LitJson;
using MuseBase.Multiplayer;
using System;
using System.Collections;
using System.Diagnostics;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;
using Version = System.Version;

namespace CustomKit;

[HarmonyPatch]
public class UpdateChecker : MonoBehaviour
{
    private const string ChatPrefix = "/customkit";
    private const string GitHubReleasesUrl = "https://api.github.com/repos/drpitlazarus/goi-mods/releases";
    private const string GitHubUrl = "https://github.com/DrPitLazarus/goi-mods/tree/master/CustomKit";

    private static string _latestReleasePageUrl = "https://github.com/DrPitLazarus/goi-mods/releases";

    private void Start()
    {
        StartCoroutine(CheckForUpdates());
    }

    private IEnumerator CheckForUpdates()
    {
        var currentVersion = PluginInfo.PLUGIN_VERSION;
        CustomKit.Log($"Current {PluginInfo.PLUGIN_NAME} version: {currentVersion}.");
        CustomKit.SendConsoleChatMessage($"{PluginInfo.PLUGIN_NAME} {currentVersion} loaded. Type \"/customkit help\" for commands.");

        using (var request = UnityWebRequest.Get(GitHubReleasesUrl))
        {
            yield return request.Send();
            if (request.isError || request.responseCode != 200)
            {
                CustomKit.Log($"Failed to check for update. Error: {request.error}");
                yield break;
            }

            try
            {
                var releasesJson = JsonMapper.ToObject(request.downloadHandler.text);
                var foundLatestRelease = false;
                var versionFromServer = currentVersion;

                foreach (JsonData release in releasesJson)
                {
                    if (release["tag_name"].ToString().Contains("CustomKit@"))
                    {
                        foundLatestRelease = true;
                        versionFromServer = release["tag_name"].ToString().Split('@')[1];
                        CustomKit.Log($"Latest {PluginInfo.PLUGIN_NAME} version: {versionFromServer}.");
                        _latestReleasePageUrl = release["html_url"].ToString();
                        break;
                    }
                }

                if (!foundLatestRelease)
                {
                    CustomKit.Log("No CustomKit GitHub release tag found yet.");
                    yield break;
                }

                var isOutdated = new Version(currentVersion).CompareTo(new Version(versionFromServer)) < 0;
                if (!isOutdated)
                {
                    CustomKit.Log("No update available.");
                    yield break;
                }

                var message = $"{PluginInfo.PLUGIN_NAME} {versionFromServer} is available. Type \"/customkit update\" to open download page.";
                CustomKit.SendConsoleChatMessage(message);
            }
            catch (Exception ex)
            {
                CustomKit.Log($"Failed to check for update. Error: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Prefix patch on MessageClient.TrySendMessage to intercept /customkit chat commands locally.
    /// </summary>
    [HarmonyPatch(typeof(MessageClient), nameof(MessageClient.TrySendMessage))]
    [HarmonyPrefix]
    private static bool HandleChatCommand(string msg)
    {
        if (CustomKit.IsNullOrWhiteSpace(msg)) return true;

        var trimmed = msg.Trim();
        if (!trimmed.StartsWith(ChatPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Ensure exact command boundary (/customkit or /customkit ...)
        if (trimmed.Length > ChatPrefix.Length && !char.IsWhiteSpace(trimmed[ChatPrefix.Length]))
        {
            return true;
        }

        var argsRaw = trimmed.Length > ChatPrefix.Length
            ? trimmed.Substring(ChatPrefix.Length).Trim()
            : string.Empty;

        ExecuteCommand(argsRaw);
        return false;
    }

    private static void ExecuteCommand(string argsRaw)
    {
        if (CustomKit.IsNullOrWhiteSpace(argsRaw) ||
            argsRaw.Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            PrintHelp();
            return;
        }

        var splitIdx = argsRaw.IndexOf(' ');
        var subCommand = (splitIdx >= 0 ? argsRaw.Substring(0, splitIdx) : argsRaw).ToLowerInvariant();
        var rest = splitIdx >= 0 ? argsRaw.Substring(splitIdx + 1).Trim() : string.Empty;

        switch (subCommand)
        {
            case "update":
                Application.OpenURL(_latestReleasePageUrl);
                break;

            case "github":
                Application.OpenURL(GitHubUrl);
                break;

            case "list":
                HandleListCommand();
                break;

            case "set":
            case "equip":
                HandleSetCommand(rest);
                break;

            case "clear":
            case "reset":
            case "vanilla":
                CustomKitManager.SyncService?.ClearLocalModel((ok, status) =>
                {
                    CustomKit.SendConsoleChatMessage($"[CustomKit] {status}");
                });
                break;

            case "reload":
            case "refresh":
                CustomKitManager.ModelLibrary?.ScanLocalModels();
                CustomKitManager.SyncService?.RefreshCatalog();
                CustomKit.SendConsoleChatMessage($"[CustomKit] Reloaded {CustomKitManager.ModelLibrary?.GetLocalModels().Count ?? 0} local model(s) and refreshed server catalog.");
                break;

            case "sync":
                CustomKitManager.SyncService?.PollOnlinePlayers();
                CustomKit.SendConsoleChatMessage("[CustomKit] Triggered multiplayer model sync.");
                break;

            case "toggle":
                if (CustomKit.EnableCustomModels != null)
                {
                    CustomKit.EnableCustomModels.Value = !CustomKit.EnableCustomModels.Value;
                    CustomModelController.RefreshAllVisibility();
                    CustomKit.SendConsoleChatMessage($"[CustomKit] Custom models {(CustomKit.EnableCustomModels.Value ? "ENABLED" : "DISABLED")}.");
                }
                break;

            case "folder":
                try
                {
                    Process.Start(new ProcessStartInfo { FileName = CustomKit.ModelsDirectory, UseShellExecute = true });
                }
                catch
                {
                    Application.OpenURL("file:///" + CustomKit.ModelsDirectory.Replace('\\', '/'));
                }
                CustomKit.SendConsoleChatMessage($"[CustomKit] Models folder: {CustomKit.ModelsDirectory}");
                break;

            case "brightness":
                HandleBrightnessCommand(rest);
                break;

            case "shading":
                HandleShadingCommand(rest);
                break;

            case "stool":
                if (CustomKit.HelmStepStool != null)
                {
                    CustomKit.HelmStepStool.Value = !CustomKit.HelmStepStool.Value;
                    if (CustomKit.HelmStepStool.Value)
                    {
                        CustomKit.SendConsoleChatMessage("[CustomKit] Captain's Wheel step-stool ENABLED.");
                    }
                    else
                    {
                        bool bottom = CustomKit.HelmBottomWheel == null || CustomKit.HelmBottomWheel.Value;
                        CustomKit.SendConsoleChatMessage(bottom
                            ? "[CustomKit] Captain's Wheel step-stool DISABLED (short characters will spin the Captain's Wheel from the bottom)."
                            : "[CustomKit] Captain's Wheel step-stool DISABLED (hands reach up to the top of the wheel from deck).");
                    }
                }
                break;

            case "helm":
                HandleHelmCommand(rest);
                break;

            case "physics":
                HandlePhysicsCommand(rest);
                break;

            case "face":
            case "emote":
                HandleFaceCommand(rest);
                break;

            case "ai":
            case "testai":
            case "bots":
                HandleAiTestCommand(rest);
                break;

            case "debugtool":
                SkeletonRetargeter.DebugToolLogging = !SkeletonRetargeter.DebugToolLogging;
                CustomKit.SendConsoleChatMessage($"[CustomKit] Tool alignment debug logging {(SkeletonRetargeter.DebugToolLogging ? "ON" : "OFF")}.");
                break;

            case "dumpbones":
                HandleDumpBonesCommand();
                break;

            case "status":
                var equipped = CustomKitManager.SyncService?.LocalEquippedModelId;
                var statusMsg = CustomKitManager.SyncService?.LastSyncStatus ?? "Unknown";
                CustomKit.SendConsoleChatMessage(
                    $"[CustomKit] v{PluginInfo.PLUGIN_VERSION} | Enabled: {CustomKit.EnableCustomModels?.Value} | " +
                    $"Equipped: {(CustomKit.IsNullOrWhiteSpace(equipped) ? "Vanilla" : equipped)} | Status: {statusMsg}");
                break;

            default:
                CustomKit.SendConsoleChatMessage($"[CustomKit] Unknown subcommand '{subCommand}'. Type \"/customkit help\" for usage.");
                break;
        }
    }

    private static void PrintHelp()
    {
        CustomKit.SendConsoleChatMessage(
            "[CustomKit Commands]\n" +
            "/customkit list - List local and server models\n" +
            "/customkit set <name> - Equip & sync a custom model\n" +
            "/customkit clear - Reset back to vanilla avatar\n" +
            "/customkit reload - Rescan Models/ folder & server catalog\n" +
            "/customkit sync - Force sync other players' models\n" +
            "/customkit toggle - Enable/disable custom model rendering\n" +
            "/customkit brightness <0.2-1.5> - Adjust custom model brightness\n" +
            "/customkit shading <auto|diffuse|unlit> - Switch GLB shading mode\n" +
            "/customkit stool - Toggle wooden step-stool (off = spin wheel from bottom)\n" +
            "/customkit helm <stool|bottom|top> - Set short-character helm mode\n" +
            "/customkit physics [0.0-2.0] - Toggle hair/skirt physics or set intensity\n" +
            "/customkit face <mood|blink|on|off> - Set facial expression (neutral/smile/happy/sad/angry/surprised/smug/sleepy)\n" +
            "/customkit ai [on|off] - Test mode: apply your current model to AI players\n" +
            "/customkit folder - Open local Models/ folder\n" +
            "/customkit dumpbones - Log GoI PlayerRig bone names for rigging\n" +
            "/customkit debugtool - Toggle tool/effect position debug logging\n" +
            "/customkit status | github | update");
    }

    private static void HandleListCommand()
    {
        var models = CustomKitManager.ModelLibrary?.GetAllSelectableModels();
        if (models == null || models.Count == 0)
        {
            CustomKit.SendConsoleChatMessage($"[CustomKit] No models found. Put .assetbundle or .obj files in: {CustomKit.ModelsDirectory}");
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"[CustomKit] Available models ({models.Count}):");
        for (int i = 0; i < models.Count; i++)
        {
            var m = models[i];
            var tag = m.Source == CustomModelSource.Local ? "Local" : "Server";
            sb.AppendLine($"  - {m.DisplayName} [{tag}, {m.GetFormatLabel()}]");
        }
        CustomKit.SendConsoleChatMessage(sb.ToString().TrimEnd());
    }

    private static void HandleSetCommand(string query)
    {
        if (CustomKit.IsNullOrWhiteSpace(query))
        {
            CustomKit.SendConsoleChatMessage("[CustomKit] Usage: /customkit set <model name>");
            return;
        }

        var desc = CustomKitManager.ModelLibrary?.FindByNameOrId(query);
        if (desc == null)
        {
            CustomKit.SendConsoleChatMessage($"[CustomKit] Model '{query}' not found. Run \"/customkit list\" or \"/customkit reload\".");
            return;
        }

        CustomKitManager.SyncService?.EquipLocalModel(desc, uploadToServer: true, onComplete: (ok, status) =>
        {
            CustomKit.SendConsoleChatMessage($"[CustomKit] {status}");
        });
    }

    private static void HandleBrightnessCommand(string arg)
    {
        if (CustomKit.ModelBrightness == null) return;
        float val;
        if (CustomKit.IsNullOrWhiteSpace(arg) ||
            !float.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out val))
        {
            CustomKit.SendConsoleChatMessage($"[CustomKit] Current ModelBrightness: {CustomKit.ModelBrightness.Value:0.00}. Usage: /customkit brightness <0.2-1.5>");
            return;
        }

        val = Mathf.Clamp(val, 0.2f, 1.5f);
        CustomKit.ModelBrightness.Value = val;
        CustomKitManager.ModelLibrary?.UnloadAllTemplates();
        foreach (var ctrl in CustomModelController.All)
        {
            if (ctrl != null && ctrl.HasActiveCustomModel)
            {
                var desc = CustomKitManager.ModelLibrary?.GetDescriptor(ctrl.ActiveModelId);
                if (desc != null)
                {
                    ctrl.ClearCustomModel(clearPending: false);
                    ctrl.ApplyModel(desc);
                }
            }
        }
        CustomKit.SendConsoleChatMessage($"[CustomKit] ModelBrightness set to {val:0.00} and reloaded active models.");
    }

    private static void HandleShadingCommand(string arg)
    {
        if (CustomKit.ModelShading == null) return;
        var mode = (arg ?? string.Empty).Trim().ToLowerInvariant();
        if (mode != "auto" && mode != "diffuse" && mode != "unlit")
        {
            CustomKit.SendConsoleChatMessage($"[CustomKit] Current ModelShading: {CustomKit.ModelShading.Value}. Usage: /customkit shading <auto|diffuse|unlit>");
            return;
        }

        CustomKit.ModelShading.Value = char.ToUpperInvariant(mode[0]) + mode.Substring(1);
        CustomKitManager.ModelLibrary?.UnloadAllTemplates();
        foreach (var ctrl in CustomModelController.All)
        {
            if (ctrl != null && ctrl.HasActiveCustomModel)
            {
                var desc = CustomKitManager.ModelLibrary?.GetDescriptor(ctrl.ActiveModelId);
                if (desc != null)
                {
                    ctrl.ClearCustomModel(clearPending: false);
                    ctrl.ApplyModel(desc);
                }
            }
        }
        CustomKit.SendConsoleChatMessage($"[CustomKit] ModelShading set to {CustomKit.ModelShading.Value} and reloaded active models.");
    }

    private static void HandleHelmCommand(string arg)
    {
        if (CustomKit.HelmStepStool == null || CustomKit.HelmBottomWheel == null) return;
        var mode = (arg ?? string.Empty).Trim().ToLowerInvariant();
        if (mode == "stool")
        {
            CustomKit.HelmStepStool.Value = true;
            CustomKit.SendConsoleChatMessage("[CustomKit] Helm mode set to STEP-STOOL (short characters stand on a wooden stool).");
        }
        else if (mode == "bottom")
        {
            CustomKit.HelmStepStool.Value = false;
            CustomKit.HelmBottomWheel.Value = true;
            CustomKit.SendConsoleChatMessage("[CustomKit] Helm mode set to BOTTOM-WHEEL (short characters stand on deck and spin the wheel from the bottom).");
        }
        else if (mode == "top" || mode == "off" || mode == "none")
        {
            CustomKit.HelmStepStool.Value = false;
            CustomKit.HelmBottomWheel.Value = false;
            CustomKit.SendConsoleChatMessage("[CustomKit] Helm mode set to TOP (stand on deck and reach up to the top of the wheel).");
        }
        else
        {
            string cur = CustomKit.HelmStepStool.Value ? "stool" : (CustomKit.HelmBottomWheel.Value ? "bottom" : "top");
            CustomKit.SendConsoleChatMessage($"[CustomKit] Current helm mode: {cur}. Usage: /customkit helm <stool|bottom|top>");
        }
    }

    private static void HandlePhysicsCommand(string arg)
    {
        if (CustomKit.EnableSpringPhysics == null || CustomKit.PhysicsIntensity == null) return;

        if (CustomKit.IsNullOrWhiteSpace(arg))
        {
            CustomKit.EnableSpringPhysics.Value = !CustomKit.EnableSpringPhysics.Value;
            CustomKit.SendConsoleChatMessage(
                $"[CustomKit] Spring-bone physics {(CustomKit.EnableSpringPhysics.Value ? "ENABLED" : "DISABLED")} (intensity={CustomKit.PhysicsIntensity.Value:0.00}).");
            return;
        }

        float val;
        if (float.TryParse(arg.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out val))
        {
            val = Mathf.Clamp(val, 0f, 2f);
            CustomKit.PhysicsIntensity.Value = val;
            CustomKit.EnableSpringPhysics.Value = val > 0.001f;
            CustomKit.SendConsoleChatMessage($"[CustomKit] Spring-bone physics intensity set to {val:0.00}.");
            return;
        }

        CustomKit.SendConsoleChatMessage("[CustomKit] Usage: /customkit physics (toggle) or /customkit physics <0.0-2.0>");
    }

    private static void HandleFaceCommand(string arg)
    {
        if (CustomKit.EnableFacialExpressions == null || CustomKit.DefaultExpression == null) return;

        var token = (arg ?? string.Empty).Trim().ToLowerInvariant();
        if (CustomKit.IsNullOrWhiteSpace(token))
        {
            CustomKit.SendConsoleChatMessage(
                $"[CustomKit] Facial expressions: {(CustomKit.EnableFacialExpressions.Value ? "ON" : "OFF")} | " +
                $"Auto-blink: {(CustomKit.EnableAutoBlink?.Value == true ? "ON" : "OFF")} | " +
                $"Current: {CustomKit.DefaultExpression.Value}\n" +
                $"Presets: {FacialExpressionController.GetPresetListText()} (or 'blink', 'on', 'off')");
            return;
        }

        if (token == "off" || token == "disable")
        {
            CustomKit.EnableFacialExpressions.Value = false;
            FacialExpressionController.NotifySettingsChanged();
            CustomKit.SendConsoleChatMessage("[CustomKit] Facial expressions DISABLED.");
            return;
        }

        if (token == "on" || token == "enable")
        {
            CustomKit.EnableFacialExpressions.Value = true;
            FacialExpressionController.NotifySettingsChanged();
            CustomKit.SendConsoleChatMessage($"[CustomKit] Facial expressions ENABLED (preset={CustomKit.DefaultExpression.Value}).");
            return;
        }

        if (token == "blink")
        {
            if (CustomKit.EnableAutoBlink != null)
            {
                CustomKit.EnableAutoBlink.Value = !CustomKit.EnableAutoBlink.Value;
                FacialExpressionController.NotifySettingsChanged();
                CustomKit.SendConsoleChatMessage($"[CustomKit] Facial auto-blink {(CustomKit.EnableAutoBlink.Value ? "ENABLED" : "DISABLED")}.");
            }
            return;
        }

        if (FacialExpressionController.TryParsePreset(token, out var preset))
        {
            CustomKit.EnableFacialExpressions.Value = true;
            CustomKit.DefaultExpression.Value = preset.ToString().ToLowerInvariant();
            FacialExpressionController.NotifySettingsChanged();
            CustomKit.SendConsoleChatMessage($"[CustomKit] Facial expression set to '{CustomKit.DefaultExpression.Value}'.");
            return;
        }

        CustomKit.SendConsoleChatMessage(
            $"[CustomKit] Unknown expression '{token}'. Available: {FacialExpressionController.GetPresetListText()}, blink, on, off");
    }

    private static void HandleAiTestCommand(string arg)
    {
        if (CustomKit.ApplyLocalModelToAi == null) return;

        var token = (arg ?? string.Empty).Trim().ToLowerInvariant();
        if (token == "on" || token == "enable" || token == "true" || token == "1")
        {
            CustomKit.ApplyLocalModelToAi.Value = true;
        }
        else if (token == "off" || token == "disable" || token == "false" || token == "0")
        {
            CustomKit.ApplyLocalModelToAi.Value = false;
        }
        else if (CustomKit.IsNullOrWhiteSpace(token))
        {
            CustomKit.ApplyLocalModelToAi.Value = !CustomKit.ApplyLocalModelToAi.Value;
        }
        else
        {
            CustomKit.SendConsoleChatMessage("[CustomKit] Usage: /customkit ai [on|off]");
            return;
        }

        int aiCount = CustomModelController.RefreshAllAiPlayers();
        if (CustomKit.ApplyLocalModelToAi.Value)
        {
            var localDesc = CustomKitManager.SyncService?.GetLocalEquippedDescriptor();
            if (localDesc != null)
            {
                CustomKit.SendConsoleChatMessage(
                    $"[CustomKit] AI model preview ENABLED: applied '{localDesc.DisplayName}' to {aiCount} active AI player(s).");
            }
            else
            {
                CustomKit.SendConsoleChatMessage(
                    "[CustomKit] AI model preview ENABLED (equip a custom model first to see it on AI players).");
            }
        }
        else
        {
            CustomKit.SendConsoleChatMessage(
                $"[CustomKit] AI model preview DISABLED: restored {aiCount} AI player(s) to vanilla.");
        }
    }

    private static void HandleDumpBonesCommand()
    {
        PlayerRig rig = null;
        if (NetworkedPlayer.Local != null && NetworkedPlayer.Local.Graphics != null)
        {
            rig = NetworkedPlayer.Local.Graphics.playerRig;
        }
        if (rig == null && UICharacterCustomizationScreen.Instance != null && UICharacterCustomizationScreen.Instance.graphics != null)
        {
            rig = UICharacterCustomizationScreen.Instance.graphics.playerRig;
        }
        if (rig == null)
        {
            rig = UnityEngine.Object.FindObjectOfType<PlayerRig>();
        }

        var dump = CustomModelController.DumpRigBones(rig);
        CustomKit.Log(dump);

        if (rig != null)
        {
            var ctrl = rig.GetComponentInParent<CustomModelController>();
            if (ctrl != null && ctrl.HasActiveCustomModel)
            {
                CustomKit.Log(ctrl.DumpActiveCustomModelBones());
            }
        }

        CustomKit.SendConsoleChatMessage(rig != null
            ? "[CustomKit] Dumped GoI PlayerRig & custom model bone info to BepInEx/Unity log."
            : "[CustomKit] No active PlayerRig found (open Character Customization or join a match first).");
    }
}
