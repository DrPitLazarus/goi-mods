using CustomKit.Models;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace CustomKit.UI;

/// <summary>
/// Integrates a native-styled "Custom Model" tab directly into GoI's UICharacterCustomizationScreen
/// (alongside Costume, Appearance, Voice, and Victory Pose) and renders custom models on the
/// customization / player-inspection turntable.
/// </summary>
public class CustomModelTabView : MonoBehaviour
{
    private UICharacterCustomizationScreen _screen;
    private Button _tabButton;
    private GameObject _customModelBlock;
    private Button _itemButtonTemplate;
    private Transform _listContainer;
    private TextMeshProUGUI _statusLabel;

    private readonly List<Button> _modelButtons = new List<Button>();
    private readonly List<string> _modelButtonIds = new List<string>();
    private Button _vanillaButton;
    private Button _refreshButton;
    private Button _openFolderButton;

    public bool IsTabActive { get; private set; }
    private bool _suppressResetFlag;

    public void Initialize(UICharacterCustomizationScreen screen)
    {
        _screen = screen;

        try
        {
            BuildTabButton();
            BuildCustomModelBlock();
            SubscribeEvents();
            RebuildModelButtons();
            CustomKit.Log("CustomModelTabView injected into UICharacterCustomizationScreen.");
        }
        catch (Exception ex)
        {
            CustomKit.LogError($"Failed to initialize CustomModelTabView: {ex}");
        }
    }

    private void OnDestroy()
    {
        if (CustomKitManager.ModelLibrary != null)
        {
            CustomKitManager.ModelLibrary.OnLibraryChanged -= HandleLibraryOrSyncChanged;
        }
        if (CustomKitManager.SyncService != null)
        {
            CustomKitManager.SyncService.OnSyncStateChanged -= HandleLibraryOrSyncChanged;
        }
    }

    private void SubscribeEvents()
    {
        if (CustomKitManager.ModelLibrary != null)
        {
            CustomKitManager.ModelLibrary.OnLibraryChanged -= HandleLibraryOrSyncChanged;
            CustomKitManager.ModelLibrary.OnLibraryChanged += HandleLibraryOrSyncChanged;
        }
        if (CustomKitManager.SyncService != null)
        {
            CustomKitManager.SyncService.OnSyncStateChanged -= HandleLibraryOrSyncChanged;
            CustomKitManager.SyncService.OnSyncStateChanged += HandleLibraryOrSyncChanged;
        }
    }

    private void HandleLibraryOrSyncChanged()
    {
        if (this == null || _customModelBlock == null) return;
        RebuildModelButtons();
        UpdateStatusText();
    }

    private void BuildTabButton()
    {
        var templateBtn = _screen.editPoseButton != null ? _screen.editPoseButton : _screen.editVoiceButton;
        if (templateBtn == null)
        {
            CustomKit.LogWarning("Could not find appearanceMenu tab button template on UICharacterCustomizationScreen.");
            return;
        }

        _tabButton = Instantiate(templateBtn);
        _tabButton.name = "CustomKit_EditCustomModelButton";
        _tabButton.transform.SetParent(templateBtn.transform.parent, false);
        _tabButton.transform.SetAsLastSibling();

        SetButtonLabel(_tabButton, "CUSTOM MODEL");

        _tabButton.onClick = new Button.ButtonClickedEvent();
        _tabButton.onClick.AddListener(OnCustomModelTabClicked);
        _tabButton.gameObject.SetActive(true);
    }

    private void BuildCustomModelBlock()
    {
        var sourceBlock = _screen.voiceBlock != null ? _screen.voiceBlock : _screen.victoryPoseBlock;
        if (sourceBlock == null)
        {
            CustomKit.LogWarning("Could not find voiceBlock/victoryPoseBlock template on UICharacterCustomizationScreen.");
            return;
        }

        _customModelBlock = Instantiate(sourceBlock);
        _customModelBlock.name = "CustomKit_CustomModelBlock";
        _customModelBlock.transform.SetParent(sourceBlock.transform.parent, false);
        _customModelBlock.SetActive(false);

        // Locate cloned sample button inside the cloned block (fallback directly to _screen.sampleVoiceButton)
        var sampleBtnSource = _screen.sampleVoiceButton != null ? _screen.sampleVoiceButton : _screen.sampleVictoryPoseButton;
        var sampleBtnName = sampleBtnSource != null ? sampleBtnSource.name : null;
        Button foundSampleBtn = null;
        foreach (var btn in _customModelBlock.GetComponentsInChildren<Button>(true))
        {
            if (sampleBtnName != null && btn.name == sampleBtnName)
            {
                foundSampleBtn = btn;
                break;
            }
        }
        if (foundSampleBtn == null)
        {
            foundSampleBtn = _customModelBlock.GetComponentInChildren<Button>(true);
        }

        // Locate cloned instruction label and rename any panel header label ("Voice Selection" -> "Custom Model")
        var labelName = _screen.voiceInstructionLabel != null ? _screen.voiceInstructionLabel.name : null;
        foreach (var lbl in _customModelBlock.GetComponentsInChildren<TextMeshProUGUI>(true))
        {
            if (labelName != null && lbl.name == labelName)
            {
                _statusLabel = lbl;
            }
            else if (lbl.GetComponentInParent<Button>() == null)
            {
                // Strip any localization helper component so GoI does not revert the title back to "Voice Selection"
                foreach (var comp in lbl.GetComponents<MonoBehaviour>())
                {
                    if (comp != null && comp != lbl && comp.GetType().Name.IndexOf("Localiz", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Destroy(comp);
                    }
                }
                lbl.text = "CUSTOM MODEL";
            }
        }

        if (foundSampleBtn != null)
        {
            _listContainer = foundSampleBtn.transform.parent;
            // Keep the cloned sample button inactive as our template (do NOT destroy header/spacer/background siblings!)
            _itemButtonTemplate = foundSampleBtn;
            _itemButtonTemplate.name = "CustomKit_ModelButtonTemplate";
            _itemButtonTemplate.gameObject.SetActive(false);

            // Only remove any OTHER pre-existing Button siblings inside _listContainer (leaving headers/labels/spacers intact)
            var toDestroy = new List<GameObject>();
            for (int i = 0; i < _listContainer.childCount; i++)
            {
                var child = _listContainer.GetChild(i);
                if (child == _itemButtonTemplate.transform) continue;
                if (_statusLabel != null && (child == _statusLabel.transform || _statusLabel.transform.IsChildOf(child))) continue;
                if (child.GetComponent<Button>() != null)
                {
                    toDestroy.Add(child.gameObject);
                }
            }
            foreach (var go in toDestroy)
            {
                Destroy(go);
            }
        }
        else if (sampleBtnSource != null)
        {
            // Fallback: clone _screen.sampleVoiceButton directly and place inside _statusLabel's parent or _customModelBlock
            _listContainer = _statusLabel != null ? _statusLabel.transform.parent : _customModelBlock.transform;
            _itemButtonTemplate = Instantiate(sampleBtnSource);
            _itemButtonTemplate.name = "CustomKit_ModelButtonTemplate";
            _itemButtonTemplate.transform.SetParent(_customModelBlock.transform, false);
            _itemButtonTemplate.gameObject.SetActive(false);
        }
        else
        {
            _listContainer = _customModelBlock.transform;
            CustomKit.LogWarning("Could not find sampleVoiceButton template; model list buttons will not render.");
        }

        // Configure status label so it wraps cleanly below the buttons without pushing the layout upward
        if (_statusLabel != null)
        {
            _statusLabel.enableWordWrapping = true;
            _statusLabel.fontSize = Mathf.Min(_statusLabel.fontSize > 0 ? _statusLabel.fontSize : 15f, 14f);
            _statusLabel.alignment = TextAlignmentOptions.TopLeft;
            var le = _statusLabel.GetComponent<LayoutElement>() ?? _statusLabel.gameObject.AddComponent<LayoutElement>();
            le.minHeight = 56f;
            le.preferredHeight = 72f;
            le.flexibleHeight = 0f;
        }

        // Log container hierarchy & layout components for diagnostics
        var layoutInfo = new System.Text.StringBuilder();
        layoutInfo.Append($"CustomModelBlock built: listContainer='{_listContainer?.name}', hasButtonTemplate={_itemButtonTemplate != null}, hasStatusLabel={_statusLabel != null}. Hierarchy:");
        AppendUiTree(_customModelBlock.transform, 0, layoutInfo);
        CustomKit.Log(layoutInfo.ToString());

        // Create static action buttons (Vanilla, Refresh, Open Folder)
        _vanillaButton = CreateActionButton("Vanilla (Default)", OnSelectVanillaClicked);
        _refreshButton = CreateActionButton("[Refresh Models]", OnRefreshClicked);
        _openFolderButton = CreateActionButton("[Open Models Folder]", OnOpenFolderClicked);

        UpdateStatusText();
    }

    private static void AppendUiTree(Transform t, int depth, System.Text.StringBuilder sb)
    {
        if (t == null || depth > 4) return;
        sb.AppendLine();
        sb.Append(new string(' ', (depth + 1) * 2));
        var rt = t as RectTransform;
        sb.Append($"{t.name} (active={t.gameObject.activeSelf}");
        if (rt != null) sb.Append($", size={rt.sizeDelta}, pos={rt.anchoredPosition}");
        var lg = t.GetComponent<LayoutGroup>();
        if (lg != null) sb.Append($", layout={lg.GetType().Name}");
        if (t.GetComponent<ScrollRect>() != null) sb.Append(", ScrollRect");
        if (t.GetComponent<Button>() != null) sb.Append(", Button");
        if (t.GetComponent<TextMeshProUGUI>() != null) sb.Append(", TMP");
        sb.Append(")");
        for (int i = 0; i < t.childCount; i++)
        {
            AppendUiTree(t.GetChild(i), depth + 1, sb);
        }
    }

    private Button CreateActionButton(string label, Action onClick)
    {
        if (_itemButtonTemplate == null || _listContainer == null) return null;

        var btn = Instantiate(_itemButtonTemplate);
        btn.name = "CustomKit_Btn_" + label;
        btn.transform.SetParent(_listContainer, false);
        btn.onClick = new Button.ButtonClickedEvent();
        btn.onClick.AddListener(() => onClick?.Invoke());
        SetButtonLabel(btn, label);
        btn.gameObject.SetActive(true);
        return btn;
    }

    public void RebuildModelButtons()
    {
        if (_itemButtonTemplate == null || _listContainer == null) return;

        // Destroy previous dynamic model buttons
        for (int i = 0; i < _modelButtons.Count; i++)
        {
            if (_modelButtons[i] != null)
            {
                Destroy(_modelButtons[i].gameObject);
            }
        }
        _modelButtons.Clear();
        _modelButtonIds.Clear();

        var models = CustomKitManager.ModelLibrary != null
            ? CustomKitManager.ModelLibrary.GetAllSelectableModels()
            : new List<CustomModelDescriptor>();

        if (_vanillaButton != null)
        {
            _vanillaButton.transform.SetAsLastSibling();
        }

        for (int i = 0; i < models.Count; i++)
        {
            var desc = models[i];
            var btn = Instantiate(_itemButtonTemplate);
            btn.name = $"CustomKit_Model_{i}_{desc.DisplayName}";
            btn.transform.SetParent(_listContainer, false);
            btn.onClick = new Button.ButtonClickedEvent();

            var captured = desc;
            btn.onClick.AddListener(() => OnSelectModelClicked(captured));

            var originTag = desc.Source == CustomModelSource.Local ? "Local" : "Server";
            var labelText = $"{desc.DisplayName}  [{originTag} - {desc.GetFormatLabel()}]";
            SetButtonLabel(btn, labelText);
            btn.gameObject.SetActive(true);
            btn.transform.SetAsLastSibling();

            _modelButtons.Add(btn);
            _modelButtonIds.Add(desc.ModelId);
        }

        if (_refreshButton != null) _refreshButton.transform.SetAsLastSibling();
        if (_openFolderButton != null) _openFolderButton.transform.SetAsLastSibling();
        if (_statusLabel != null) _statusLabel.transform.SetAsLastSibling();

        var containerRect = _listContainer as RectTransform;
        if (containerRect != null)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(containerRect);
        }

        HighlightEquippedButton();
        UpdateStatusText();
    }

    private void HighlightEquippedButton()
    {
        var activeId = CustomKitManager.SyncService?.LocalEquippedModelId;
        bool isVanilla = CustomKit.IsNullOrWhiteSpace(activeId);

        if (_vanillaButton != null)
        {
            UIExtensions.KeepPressed(_vanillaButton, isVanilla);
        }

        for (int i = 0; i < _modelButtons.Count; i++)
        {
            var btn = _modelButtons[i];
            if (btn == null) continue;
            bool isSelected = !isVanilla &&
                              i < _modelButtonIds.Count &&
                              string.Equals(_modelButtonIds[i], activeId, StringComparison.OrdinalIgnoreCase);
            UIExtensions.KeepPressed(btn, isSelected);
        }
    }

    private void UpdateStatusText()
    {
        if (_statusLabel == null) return;

        var syncStatus = CustomKitManager.SyncService?.LastSyncStatus ?? "Ready";
        var localCount = CustomKitManager.ModelLibrary?.GetLocalModels().Count ?? 0;
        var catalogCount = CustomKitManager.ModelLibrary?.GetCatalogModels().Count ?? 0;

        _statusLabel.text =
            $"CustomKit v{PluginInfo.PLUGIN_VERSION} | {syncStatus}\n" +
            $"Local: {localCount} | Server: {catalogCount}  (.glb, .assetbundle, .obj)";
    }

    private void OnCustomModelTabClicked()
    {
        if (_screen == null || !_screen.editable) return;

        // Ensure we are out of Loadout mode so appearanceMenu stays visible
        _suppressResetFlag = true;
        try
        {
            if (_screen.currentMode == UICharacterCustomizationScreen.Mode.Loadout)
            {
                _screen.SetMode(UICharacterCustomizationScreen.Mode.Costume);
            }
            IsTabActive = true;
            _screen.PaintBlocks();
        }
        finally
        {
            _suppressResetFlag = false;
        }

        SubscribeEvents();
        RebuildModelButtons();
        ApplyPreviewAvatarModel();
    }

    private void OnSelectVanillaClicked()
    {
        if (CustomKitManager.SyncService == null) return;

        CustomKitManager.SyncService.ClearLocalModel((ok, msg) =>
        {
            HighlightEquippedButton();
            UpdateStatusText();
            if (ok && _screen != null)
            {
                _screen.IndicateChangesSaved();
            }
        });

        if (_screen != null && _screen.graphics != null)
        {
            var ctrl = CustomModelController.GetOrAdd(_screen.graphics);
            ctrl.ClearCustomModel(clearPending: true);
        }

        HighlightEquippedButton();
        UpdateStatusText();
    }

    private void OnSelectModelClicked(CustomModelDescriptor descriptor)
    {
        if (descriptor == null || CustomKitManager.SyncService == null) return;

        // Immediately preview on the turntable if locally available
        if (_screen != null && _screen.graphics != null)
        {
            var ctrl = CustomModelController.GetOrAdd(_screen.graphics);
            var localId = CustomKitManager.SyncService.GetLocalUserId();
            ctrl.BindUser(localId > 0 ? localId : _screen.displayedUserId, isPreview: true);
            if (!CustomKit.IsNullOrWhiteSpace(descriptor.LocalPath))
            {
                ctrl.ApplyModel(descriptor);
            }
        }

        CustomKitManager.SyncService.EquipLocalModel(descriptor, uploadToServer: true, onComplete: (ok, msg) =>
        {
            HighlightEquippedButton();
            UpdateStatusText();
            if (ok && _screen != null)
            {
                _screen.IndicateChangesSaved();
            }
        });

        HighlightEquippedButton();
        UpdateStatusText();
    }

    private void OnRefreshClicked()
    {
        CustomKitManager.ModelLibrary?.ScanLocalModels();
        CustomKitManager.SyncService?.RefreshCatalog();
        CustomKitManager.SyncService?.PollOnlinePlayers();
        RebuildModelButtons();
        UpdateStatusText();
    }

    private void OnOpenFolderClicked()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = CustomKit.ModelsDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            CustomKit.LogWarning($"Could not open Models folder via shell: {ex.Message}");
            Application.OpenURL("file:///" + CustomKit.ModelsDirectory.Replace('\\', '/'));
        }
    }

    public void OnVanillaSetMode()
    {
        if (!_suppressResetFlag)
        {
            IsTabActive = false;
        }
    }

    public void OnPaintBlocks()
    {
        if (_screen == null) return;

        if (_tabButton != null)
        {
            _tabButton.gameObject.SetActive(_screen.editable);
        }

        bool showCustom = IsTabActive &&
                          _screen.editable &&
                          _screen.currentMode != UICharacterCustomizationScreen.Mode.Loadout;

        if (_customModelBlock != null)
        {
            _customModelBlock.SetActive(showCustom);
        }

        if (_tabButton != null)
        {
            UIExtensions.KeepPressed(_tabButton, showCustom);
        }

        if (showCustom)
        {
            if (_screen.costumeBlock != null) _screen.costumeBlock.SetActive(false);
            if (_screen.appearanceBlock != null) _screen.appearanceBlock.SetActive(false);
            if (_screen.voiceBlock != null) _screen.voiceBlock.SetActive(false);
            if (_screen.victoryPoseBlock != null) _screen.victoryPoseBlock.SetActive(false);

            if (_screen.editCostumeButton != null) UIExtensions.KeepPressed(_screen.editCostumeButton, false);
            if (_screen.editPhysicalAppearanceButton != null) UIExtensions.KeepPressed(_screen.editPhysicalAppearanceButton, false);
            if (_screen.editVoiceButton != null) UIExtensions.KeepPressed(_screen.editVoiceButton, false);
            if (_screen.editPoseButton != null) UIExtensions.KeepPressed(_screen.editPoseButton, false);

            HighlightEquippedButton();
            UpdateStatusText();
        }
    }

    public void ApplyPreviewAvatarModel()
    {
        if (_screen == null || _screen.graphics == null) return;

        var sync = CustomKitManager.SyncService;
        if (sync == null) return;

        int targetUserId = _screen.displayedUserId > 0 ? _screen.displayedUserId : sync.GetLocalUserId();
        var ctrl = CustomModelController.GetOrAdd(_screen.graphics);
        ctrl.BindUser(targetUserId, isPreview: true);

        if (targetUserId > 0)
        {
            sync.ApplyCachedOrFetchForUser(targetUserId, ctrl);
        }
    }

    private static void SetButtonLabel(Button btn, string text)
    {
        if (btn == null) return;
        var tmp = btn.GetComponentInChildren<TextMeshProUGUI>(true);
        if (tmp != null)
        {
            tmp.text = text;
            return;
        }
        var legacy = btn.GetComponentInChildren<Text>(true);
        if (legacy != null)
        {
            legacy.text = text;
        }
    }
}

[HarmonyPatch]
internal static class CustomizationScreenPatches
{
    [HarmonyPatch(typeof(UICharacterCustomizationScreen), nameof(UICharacterCustomizationScreen.Awake))]
    [HarmonyPostfix]
    private static void OnScreenAwake(UICharacterCustomizationScreen __instance)
    {
        if (__instance == null) return;
        var tabView = __instance.GetComponent<CustomModelTabView>();
        if (tabView == null)
        {
            tabView = __instance.gameObject.AddComponent<CustomModelTabView>();
            tabView.Initialize(__instance);
        }
    }

    [HarmonyPatch(typeof(UICharacterCustomizationScreen), nameof(UICharacterCustomizationScreen.SetMode))]
    [HarmonyPrefix]
    private static void OnSetMode(UICharacterCustomizationScreen __instance)
    {
        var tabView = __instance?.GetComponent<CustomModelTabView>();
        if (tabView != null)
        {
            tabView.OnVanillaSetMode();
        }
    }

    [HarmonyPatch(typeof(UICharacterCustomizationScreen), nameof(UICharacterCustomizationScreen.PaintBlocks))]
    [HarmonyPostfix]
    private static void OnPaintBlocks(UICharacterCustomizationScreen __instance)
    {
        var tabView = __instance?.GetComponent<CustomModelTabView>();
        if (tabView != null)
        {
            tabView.OnPaintBlocks();
        }
    }

    [HarmonyPatch(typeof(UICharacterCustomizationScreen), nameof(UICharacterCustomizationScreen.Activated), MethodType.Setter)]
    [HarmonyPostfix]
    private static void OnActivatedSet(UICharacterCustomizationScreen __instance, bool value)
    {
        if (!value || __instance == null) return;
        var tabView = __instance.GetComponent<CustomModelTabView>();
        if (tabView != null)
        {
            tabView.ApplyPreviewAvatarModel();
        }
    }

    [HarmonyPatch(typeof(UICharacterCustomizationScreen), nameof(UICharacterCustomizationScreen.SetUserId))]
    [HarmonyPostfix]
    private static void OnSetUserId(UICharacterCustomizationScreen __instance)
    {
        if (__instance == null) return;
        var tabView = __instance.GetComponent<CustomModelTabView>();
        if (tabView != null)
        {
            tabView.ApplyPreviewAvatarModel();
        }
    }
}
