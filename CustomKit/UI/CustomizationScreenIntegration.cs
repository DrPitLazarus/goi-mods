using CustomKit.Models;
using HarmonyLib;
using System;
using System.Collections;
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
    private Transform _outerContainer;
    private Transform _scrollContent;
    private ScrollRect _scrollRect;
    private GameObject _scrollViewObject;
    private TextMeshProUGUI _statusLabel;

    private readonly List<Button> _modelButtons = new List<Button>();
    private readonly List<string> _modelButtonIds = new List<string>();
    private Button _vanillaButton;
    private GameObject _expressionRow;
    private Button _exprPrevButton;
    private Button _exprCurrentButton;
    private Button _exprNextButton;
    private GameObject _expressionToggleRow;
    private Button _blinkToggleButton;
    private Button _faceToggleButton;
    private GameObject _actionRow;
    private Button _refreshButton;
    private Button _openFolderButton;

    public bool IsTabActive { get; private set; }
    private bool _suppressResetFlag;

    // Staged preview state (matching vanilla Costume/Appearance/Voice/Victory Pose behavior:
    // clicking models or emotes previews immediately, and pressing SAVE CHANGES applies & syncs!)
    private bool _hasPendingModelChange;
    private CustomModelDescriptor _pendingModel; // null when staging Vanilla
    private bool _hasPendingFaceChange;
    private FacialExpressionController.ExpressionPreset _pendingExpression = FacialExpressionController.ExpressionPreset.Neutral;
    private bool _pendingBlink = true;
    private bool _pendingFaceEnabled = true;
    private bool HasPendingChanges => _hasPendingModelChange || _hasPendingFaceChange;

    public void Initialize(UICharacterCustomizationScreen screen)
    {
        _screen = screen;

        try
        {
            BuildTabButton();
            BuildCustomModelBlock();
            SubscribeEvents();
            RebuildModelButtons();
            CustomKit.LogDebug("CustomModelTabView injected into UICharacterCustomizationScreen.");
        }
        catch (Exception ex)
        {
            CustomKit.LogError($"Failed to initialize CustomModelTabView: {ex}");
        }
    }

    private void OnDestroy()
    {
        if (_screen != null)
        {
            _screen.SaveAllChanges -= OnSaveAllChangesClicked;
        }
        if (CustomKitManager.ModelLibrary != null)
        {
            CustomKitManager.ModelLibrary.OnLibraryChanged -= HandleLibraryOrSyncChanged;
        }
        if (CustomKitManager.SyncService != null)
        {
            CustomKitManager.SyncService.OnSyncStateChanged -= HandleLibraryOrSyncChanged;
        }
        CustomModelController.OnModelChanged -= HandleControllerModelChanged;
        FacialExpressionController.OnExpressionSettingsChanged -= HandleExternalExpressionSettingsChanged;
    }

    private void SubscribeEvents()
    {
        if (_screen != null)
        {
            _screen.SaveAllChanges -= OnSaveAllChangesClicked;
            _screen.SaveAllChanges += OnSaveAllChangesClicked;
        }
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
        CustomModelController.OnModelChanged -= HandleControllerModelChanged;
        CustomModelController.OnModelChanged += HandleControllerModelChanged;
        FacialExpressionController.OnExpressionSettingsChanged -= HandleExternalExpressionSettingsChanged;
        FacialExpressionController.OnExpressionSettingsChanged += HandleExternalExpressionSettingsChanged;
    }

    private void HandleControllerModelChanged(CustomModelController ctrl)
    {
        if (_screen != null && ctrl != null && ctrl.PlayerGraphics == _screen.graphics)
        {
            ApplyPendingFacePreviewToTurntable();
            SchedulePortraitCameraUpdate();
        }
    }

    private void HandleExternalExpressionSettingsChanged()
    {
        if (!_hasPendingFaceChange)
        {
            SyncPendingFaceFromSaved();
        }
        UpdateExpressionButtons();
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
            _outerContainer = foundSampleBtn.transform.parent;
            // Keep the cloned sample button inactive as our template (do NOT destroy header/spacer/background siblings!)
            _itemButtonTemplate = foundSampleBtn;
            _itemButtonTemplate.name = "CustomKit_ModelButtonTemplate";
            _itemButtonTemplate.gameObject.SetActive(false);

            // Only remove any OTHER pre-existing Button siblings inside _outerContainer (leaving headers/labels/spacers intact)
            var toDestroy = new List<GameObject>();
            for (int i = 0; i < _outerContainer.childCount; i++)
            {
                var child = _outerContainer.GetChild(i);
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
            _outerContainer = _statusLabel != null ? _statusLabel.transform.parent : _customModelBlock.transform;
            _itemButtonTemplate = Instantiate(sampleBtnSource);
            _itemButtonTemplate.name = "CustomKit_ModelButtonTemplate";
            _itemButtonTemplate.transform.SetParent(_customModelBlock.transform, false);
            _itemButtonTemplate.gameObject.SetActive(false);
        }
        else
        {
            _outerContainer = _customModelBlock.transform;
            CustomKit.LogWarning("Could not find sampleVoiceButton template; model list buttons will not render.");
        }

        // Build a scrollable viewport + scrollbar inside _outerContainer sized to match GoI's native button column width
        float scrollWidth = BuildScrollableModelList();

        // Configure status label so it fits cleanly inside the column above SAVE CHANGES
        if (_statusLabel != null)
        {
            _statusLabel.enableWordWrapping = true;
            _statusLabel.fontSize = Mathf.Min(_statusLabel.fontSize > 0 ? _statusLabel.fontSize : 14f, 13f);
            _statusLabel.alignment = TextAlignmentOptions.TopLeft;
            var le = _statusLabel.GetComponent<LayoutElement>() ?? _statusLabel.gameObject.AddComponent<LayoutElement>();
            le.minWidth = scrollWidth;
            le.preferredWidth = scrollWidth;
            le.flexibleWidth = 0f;
            le.minHeight = 34f;
            le.preferredHeight = 42f;
            le.flexibleHeight = 0f;
        }

        if (CustomKit.IsDebugLoggingEnabled)
        {
            var layoutInfo = new System.Text.StringBuilder();
            layoutInfo.Append($"CustomModelBlock built: outerContainer='{_outerContainer?.name}', hasScroll={_scrollRect != null}, hasButtonTemplate={_itemButtonTemplate != null}, hasStatusLabel={_statusLabel != null}. Hierarchy:");
            AppendUiTree(_customModelBlock.transform, 0, layoutInfo);
            CustomKit.LogDebug(layoutInfo.ToString());
        }

        // Create static buttons: Vanilla lives inside the scroll list; Expression controls & Model actions stay pinned below
        _vanillaButton = CreateActionButton("Vanilla (Default)", OnSelectVanillaClicked, _scrollContent);
        BuildExpressionControls(scrollWidth);

        _actionRow = CreateHorizontalRow("CustomKit_ActionRow", scrollWidth, 30f, forceExpandWidth: true);
        _refreshButton = CreateCompactButton("[Refresh]", OnRefreshClicked, _actionRow.transform, width: 0f, height: 30f, centerText: true);
        _openFolderButton = CreateCompactButton("[Models Folder]", OnOpenFolderClicked, _actionRow.transform, width: 0f, height: 30f, centerText: true);

        UpdateExpressionButtons();
        UpdateStatusText();
    }

    private void BuildExpressionControls(float rowWidth)
    {
        if (_outerContainer == null || _itemButtonTemplate == null) return;

        // Row 1: [ < ]  [ FACE: NEUTRAL ]  [ > ]
        _expressionRow = CreateHorizontalRow("CustomKit_ExpressionRow", rowWidth, 32f, forceExpandWidth: false);
        _exprPrevButton = CreateCompactButton("<", () => StepExpressionPreset(-1), _expressionRow.transform, width: 38f, height: 32f, centerText: true);
        _exprCurrentButton = CreateCompactButton("FACE: NEUTRAL", () => StepExpressionPreset(1), _expressionRow.transform, width: 0f, height: 32f, centerText: true, flexibleWidth: 1f);
        _exprNextButton = CreateCompactButton(">", () => StepExpressionPreset(1), _expressionRow.transform, width: 38f, height: 32f, centerText: true);

        // Row 2: [ BLINK: ON ]  [ EMOTE: ON ]
        _expressionToggleRow = CreateHorizontalRow("CustomKit_ExpressionToggleRow", rowWidth, 30f, forceExpandWidth: true);
        _blinkToggleButton = CreateCompactButton("BLINK: ON", OnToggleBlinkClicked, _expressionToggleRow.transform, width: 0f, height: 30f, centerText: true);
        _faceToggleButton = CreateCompactButton("EMOTE: ON", OnToggleFaceClicked, _expressionToggleRow.transform, width: 0f, height: 30f, centerText: true);
    }

    private GameObject CreateHorizontalRow(string name, float rowWidth, float rowHeight, bool forceExpandWidth)
    {
        var row = new GameObject(name, typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
        row.transform.SetParent(_outerContainer, false);

        var rt = row.GetComponent<RectTransform>();
        if (_itemButtonTemplate != null && _itemButtonTemplate.GetComponent<RectTransform>() is RectTransform tplRect)
        {
            rt.pivot = tplRect.pivot;
        }
        rt.sizeDelta = new Vector2(rowWidth, rowHeight);

        var le = row.GetComponent<LayoutElement>();
        le.minWidth = rowWidth;
        le.preferredWidth = rowWidth;
        le.flexibleWidth = 0f;
        le.minHeight = rowHeight;
        le.preferredHeight = rowHeight;
        le.flexibleHeight = 0f;

        var hlg = row.GetComponent<HorizontalLayoutGroup>();
        hlg.spacing = 4f;
        hlg.padding = new RectOffset(0, 0, 0, 0);
        hlg.childAlignment = TextAnchor.MiddleLeft;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;
        hlg.childForceExpandWidth = forceExpandWidth;
        hlg.childForceExpandHeight = true;

        return row;
    }

    private Button CreateCompactButton(string label, Action onClick, Transform parent, float width, float height, bool centerText, float flexibleWidth = 0f)
    {
        var btn = CreateActionButton(label, onClick, parent);
        if (btn == null) return null;

        var le = btn.GetComponent<LayoutElement>() ?? btn.gameObject.AddComponent<LayoutElement>();
        if (width > 0f)
        {
            le.minWidth = width;
            le.preferredWidth = width;
            le.flexibleWidth = 0f;
        }
        else
        {
            le.minWidth = 40f;
            le.preferredWidth = -1f;
            le.flexibleWidth = flexibleWidth > 0f ? flexibleWidth : 1f;
        }
        le.minHeight = height;
        le.preferredHeight = height;
        le.flexibleHeight = 0f;

        if (centerText)
        {
            // Clear any asymmetric left padding cloned from GoI's left-aligned voice button template
            var btnLayout = btn.GetComponent<LayoutGroup>();
            if (btnLayout != null)
            {
                btnLayout.padding = new RectOffset(0, 0, 0, 0);
                btnLayout.childAlignment = TextAnchor.MiddleCenter;
            }

            var tmp = btn.GetComponentInChildren<TextMeshProUGUI>(true);
            if (tmp != null)
            {
                tmp.alignment = TextAlignmentOptions.Center;
                tmp.margin = Vector4.zero;

                var trt = tmp.rectTransform;
                if (trt != null)
                {
                    trt.anchorMin = Vector2.zero;
                    trt.anchorMax = Vector2.one;
                    trt.pivot = new Vector2(0.5f, 0.5f);
                    float padX = width > 0f && width <= 44f ? 0f : 4f;
                    trt.offsetMin = new Vector2(padX, 0f);
                    trt.offsetMax = new Vector2(-padX, 0f);
                }
            }

            var legacy = btn.GetComponentInChildren<Text>(true);
            if (legacy != null)
            {
                legacy.alignment = TextAnchor.MiddleCenter;
                var lrt = legacy.rectTransform;
                if (lrt != null)
                {
                    lrt.anchorMin = Vector2.zero;
                    lrt.anchorMax = Vector2.one;
                    lrt.pivot = new Vector2(0.5f, 0.5f);
                    lrt.offsetMin = Vector2.zero;
                    lrt.offsetMax = Vector2.zero;
                }
            }
        }

        return btn;
    }

    private void SyncPendingFaceFromSaved()
    {
        _pendingFaceEnabled = CustomKit.EnableFacialExpressions == null || CustomKit.EnableFacialExpressions.Value;
        _pendingBlink = CustomKit.EnableAutoBlink == null || CustomKit.EnableAutoBlink.Value;
        string savedExpr = CustomKit.DefaultExpression != null ? CustomKit.DefaultExpression.Value : "neutral";
        if (!FacialExpressionController.TryParsePreset(savedExpr, out _pendingExpression))
        {
            _pendingExpression = FacialExpressionController.ExpressionPreset.Neutral;
        }
    }

    private bool IsPendingFaceDifferentFromSaved()
    {
        bool savedFace = CustomKit.EnableFacialExpressions == null || CustomKit.EnableFacialExpressions.Value;
        bool savedBlink = CustomKit.EnableAutoBlink == null || CustomKit.EnableAutoBlink.Value;
        string savedExprStr = CustomKit.DefaultExpression != null ? CustomKit.DefaultExpression.Value : "neutral";
        if (!FacialExpressionController.TryParsePreset(savedExprStr, out var savedExpr))
        {
            savedExpr = FacialExpressionController.ExpressionPreset.Neutral;
        }
        return _pendingFaceEnabled != savedFace || _pendingBlink != savedBlink || _pendingExpression != savedExpr;
    }

    private void ApplyPendingFacePreviewToTurntable()
    {
        if (_screen == null || _screen.graphics == null) return;
        var faceCtrls = _screen.graphics.GetComponentsInChildren<FacialExpressionController>(true);
        if (faceCtrls == null) return;
        for (int i = 0; i < faceCtrls.Length; i++)
        {
            if (faceCtrls[i] == null) continue;
            if (_hasPendingFaceChange)
            {
                faceCtrls[i].SetPreviewOverride(_pendingFaceEnabled, _pendingBlink, _pendingExpression);
            }
            else
            {
                faceCtrls[i].ClearPreviewOverride();
            }
        }
    }

    private void StepExpressionPreset(int delta)
    {
        if (!_hasPendingFaceChange) SyncPendingFaceFromSaved();

        var presets = FacialExpressionController.AllPresets;
        int idx = Array.IndexOf(presets, _pendingExpression);
        if (idx < 0) idx = 0;
        int nextIdx = (idx + delta + presets.Length) % presets.Length;

        _pendingFaceEnabled = true;
        _pendingExpression = presets[nextIdx];
        _hasPendingFaceChange = IsPendingFaceDifferentFromSaved();

        ApplyPendingFacePreviewToTurntable();
        UpdateExpressionButtons();
        UpdateStatusText();
    }

    private void OnToggleBlinkClicked()
    {
        if (!_hasPendingFaceChange) SyncPendingFaceFromSaved();

        _pendingBlink = !_pendingBlink;
        _hasPendingFaceChange = IsPendingFaceDifferentFromSaved();

        ApplyPendingFacePreviewToTurntable();
        UpdateExpressionButtons();
        UpdateStatusText();
    }

    private void OnToggleFaceClicked()
    {
        if (!_hasPendingFaceChange) SyncPendingFaceFromSaved();

        _pendingFaceEnabled = !_pendingFaceEnabled;
        _hasPendingFaceChange = IsPendingFaceDifferentFromSaved();

        ApplyPendingFacePreviewToTurntable();
        UpdateExpressionButtons();
        UpdateStatusText();
    }

    private void UpdateExpressionButtons()
    {
        if (!_hasPendingFaceChange) SyncPendingFaceFromSaved();

        bool faceOn = _pendingFaceEnabled;
        bool blinkOn = _pendingBlink;
        string exprName = _pendingExpression.ToString();

        if (_exprCurrentButton != null)
        {
            SetButtonLabel(_exprCurrentButton, $"FACE: {exprName.ToUpperInvariant()}");
            UIExtensions.KeepPressed(_exprCurrentButton, faceOn && _pendingExpression != FacialExpressionController.ExpressionPreset.Neutral);
        }
        if (_blinkToggleButton != null)
        {
            SetButtonLabel(_blinkToggleButton, blinkOn ? "BLINK: ON" : "BLINK: OFF");
            UIExtensions.KeepPressed(_blinkToggleButton, blinkOn);
        }
        if (_faceToggleButton != null)
        {
            SetButtonLabel(_faceToggleButton, faceOn ? "EMOTE: ON" : "EMOTE: OFF");
            UIExtensions.KeepPressed(_faceToggleButton, faceOn);
        }
    }

    private float BuildScrollableModelList()
    {
        if (_outerContainer == null) return 300f;

        // Match GoI's native button width EXACTLY (300px) so the left & right edges align flush with footer buttons,
        // and dock the 8px brass scrollbar neatly outside the right edge!
        float buttonWidth = 300f;
        if (_itemButtonTemplate != null)
        {
            var tplLe = _itemButtonTemplate.GetComponent<LayoutElement>();
            var tplRt = _itemButtonTemplate.GetComponent<RectTransform>();
            if (tplLe != null && tplLe.preferredWidth > 50f) buttonWidth = tplLe.preferredWidth;
            else if (tplRt != null && tplRt.sizeDelta.x > 50f) buttonWidth = tplRt.sizeDelta.x;
            else if (tplRt != null && tplRt.rect.width > 50f) buttonWidth = tplRt.rect.width;
        }
        float scrollWidth = Mathf.Clamp(buttonWidth, 240f, 380f);
        const float scrollHeight = 220f;

        // ScrollView container (exact button width & pivot so left edge matches [REFRESH MODELS] pixel-for-pixel)
        _scrollViewObject = new GameObject("CustomKit_ModelScrollView", typeof(RectTransform), typeof(Image), typeof(ScrollRect), typeof(LayoutElement));
        _scrollViewObject.transform.SetParent(_outerContainer, false);

        var scrollBg = _scrollViewObject.GetComponent<Image>();
        scrollBg.color = new Color(0f, 0f, 0f, 0f);
        scrollBg.raycastTarget = true;

        var scrollLe = _scrollViewObject.GetComponent<LayoutElement>();
        scrollLe.minWidth = scrollWidth;
        scrollLe.preferredWidth = scrollWidth;
        scrollLe.flexibleWidth = 0f;
        scrollLe.minHeight = 180f;
        scrollLe.preferredHeight = scrollHeight;
        scrollLe.flexibleHeight = 0f;

        var scrollRt = _scrollViewObject.GetComponent<RectTransform>();
        if (_itemButtonTemplate != null && _itemButtonTemplate.GetComponent<RectTransform>() is RectTransform tplRect)
        {
            scrollRt.pivot = tplRect.pivot;
        }
        scrollRt.sizeDelta = new Vector2(scrollWidth, scrollHeight);

        // Viewport with RectMask2D: full [0..scrollWidth] with zero offsets so buttons never indent
        var viewportObj = new GameObject("Viewport", typeof(RectTransform), typeof(RectMask2D), typeof(Image));
        viewportObj.transform.SetParent(_scrollViewObject.transform, false);
        var viewportRt = viewportObj.GetComponent<RectTransform>();
        viewportRt.anchorMin = Vector2.zero;
        viewportRt.anchorMax = Vector2.one;
        viewportRt.offsetMin = Vector2.zero;
        viewportRt.offsetMax = Vector2.zero;

        var viewportImg = viewportObj.GetComponent<Image>();
        viewportImg.color = new Color(0f, 0f, 0f, 0f);
        viewportImg.raycastTarget = true;

        // Content container (grows vertically to fit any number of models)
        var contentObj = new GameObject("Content", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(ContentSizeFitter));
        contentObj.transform.SetParent(viewportObj.transform, false);
        var contentRt = contentObj.GetComponent<RectTransform>();
        contentRt.anchorMin = new Vector2(0f, 1f);
        contentRt.anchorMax = new Vector2(1f, 1f);
        contentRt.pivot = new Vector2(0.5f, 1f);
        contentRt.anchoredPosition = Vector2.zero;
        contentRt.sizeDelta = Vector2.zero;

        var vlg = contentObj.GetComponent<VerticalLayoutGroup>();
        vlg.childAlignment = TextAnchor.UpperLeft;
        vlg.spacing = 4f;
        vlg.padding = new RectOffset(0, 0, 0, 0);
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        var fitter = contentObj.GetComponent<ContentSizeFitter>();
        fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        // Vertical Scrollbar docked outside the right edge of the 300px column (4px gap) so it never squeezes or shifts buttons
        var sbObj = new GameObject("ScrollbarVertical", typeof(RectTransform), typeof(Image), typeof(Scrollbar));
        sbObj.transform.SetParent(_scrollViewObject.transform, false);
        var sbRt = sbObj.GetComponent<RectTransform>();
        sbRt.anchorMin = new Vector2(1f, 0f);
        sbRt.anchorMax = new Vector2(1f, 1f);
        sbRt.pivot = new Vector2(0f, 0.5f);
        sbRt.sizeDelta = new Vector2(8f, 0f);
        sbRt.anchoredPosition = new Vector2(4f, 0f);

        var sbBg = sbObj.GetComponent<Image>();
        sbBg.color = new Color(0.08f, 0.08f, 0.08f, 0.65f);

        var slideArea = new GameObject("SlidingArea", typeof(RectTransform));
        slideArea.transform.SetParent(sbObj.transform, false);
        var slideRt = slideArea.GetComponent<RectTransform>();
        slideRt.anchorMin = Vector2.zero;
        slideRt.anchorMax = Vector2.one;
        slideRt.offsetMin = new Vector2(1f, 2f);
        slideRt.offsetMax = new Vector2(-1f, -2f);

        var handleObj = new GameObject("Handle", typeof(RectTransform), typeof(Image));
        handleObj.transform.SetParent(slideArea.transform, false);
        var handleRt = handleObj.GetComponent<RectTransform>();
        handleRt.anchorMin = Vector2.zero;
        handleRt.anchorMax = Vector2.one;
        handleRt.offsetMin = Vector2.zero;
        handleRt.offsetMax = Vector2.zero;

        var handleImg = handleObj.GetComponent<Image>();
        handleImg.color = new Color(0.76f, 0.62f, 0.36f, 0.9f);

        var scrollbar = sbObj.GetComponent<Scrollbar>();
        scrollbar.direction = Scrollbar.Direction.BottomToTop;
        scrollbar.handleRect = handleRt;
        scrollbar.targetGraphic = handleImg;

        // Wire ScrollRect
        _scrollRect = _scrollViewObject.GetComponent<ScrollRect>();
        _scrollRect.horizontal = false;
        _scrollRect.vertical = true;
        _scrollRect.movementType = ScrollRect.MovementType.Clamped;
        _scrollRect.inertia = true;
        _scrollRect.decelerationRate = 0.135f;
        _scrollRect.scrollSensitivity = 32f;
        _scrollRect.viewport = viewportRt;
        _scrollRect.content = contentRt;
        _scrollRect.verticalScrollbar = scrollbar;
        _scrollRect.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;
        _scrollRect.verticalScrollbarSpacing = 0f;

        _scrollContent = contentObj.transform;
        return scrollWidth;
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

    private Button CreateActionButton(string label, Action onClick, Transform parent)
    {
        if (_itemButtonTemplate == null || parent == null) return null;

        var btn = Instantiate(_itemButtonTemplate);
        btn.name = "CustomKit_Btn_" + label;
        btn.transform.SetParent(parent, false);
        btn.onClick = new Button.ButtonClickedEvent();
        btn.onClick.AddListener(() => onClick?.Invoke());
        SetButtonLabel(btn, label);
        EnsureButtonLayoutHeight(btn, 32f);
        btn.gameObject.SetActive(true);
        return btn;
    }

    private static void EnsureButtonLayoutHeight(Button btn, float height)
    {
        if (btn == null) return;
        var le = btn.GetComponent<LayoutElement>() ?? btn.gameObject.AddComponent<LayoutElement>();
        le.minHeight = height;
        le.preferredHeight = height;
        le.flexibleHeight = 0f;
    }

    public void RebuildModelButtons()
    {
        if (_itemButtonTemplate == null || _scrollContent == null) return;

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
            _vanillaButton.transform.SetParent(_scrollContent, false);
            _vanillaButton.transform.SetAsFirstSibling();
        }

        for (int i = 0; i < models.Count; i++)
        {
            var desc = models[i];
            var btn = Instantiate(_itemButtonTemplate);
            btn.name = $"CustomKit_Model_{i}_{desc.DisplayName}";
            btn.transform.SetParent(_scrollContent, false);
            btn.onClick = new Button.ButtonClickedEvent();

            var captured = desc;
            btn.onClick.AddListener(() => OnSelectModelClicked(captured));

            var originTag = desc.Source == CustomModelSource.Local ? "Local" : "Server";
            var labelText = $"{desc.DisplayName}  [{originTag} - {desc.GetFormatLabel()}]";
            SetButtonLabel(btn, labelText);
            EnsureButtonLayoutHeight(btn, 32f);
            btn.gameObject.SetActive(true);
            btn.transform.SetAsLastSibling();

            _modelButtons.Add(btn);
            _modelButtonIds.Add(desc.ModelId);
        }

        // Order outer panel: Header -> ScrollView -> Expression Controls -> Action Row -> Status
        if (_scrollViewObject != null) _scrollViewObject.transform.SetAsLastSibling();
        if (_expressionRow != null) _expressionRow.transform.SetAsLastSibling();
        if (_expressionToggleRow != null) _expressionToggleRow.transform.SetAsLastSibling();
        if (_actionRow != null) _actionRow.transform.SetAsLastSibling();
        if (_statusLabel != null) _statusLabel.transform.SetAsLastSibling();

        if (_scrollContent is RectTransform contentRect)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(contentRect);
        }
        if (_outerContainer is RectTransform outerRect)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(outerRect);
        }

        HighlightEquippedButton();
        UpdateStatusText();
    }

    private void HighlightEquippedButton()
    {
        var activeId = _hasPendingModelChange
            ? _pendingModel?.ModelId
            : CustomKitManager.SyncService?.LocalEquippedModelId;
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

        var syncStatus = HasPendingChanges
            ? "Previewing (click SAVE CHANGES to apply & sync)"
            : (CustomKitManager.SyncService?.LastSyncStatus ?? "Ready");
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
        if (!HasPendingChanges)
        {
            ApplyPreviewAvatarModel();
        }
    }

    private bool IsSameAsSavedModel(CustomModelDescriptor candidate)
    {
        var savedId = CustomKitManager.SyncService?.LocalEquippedModelId;
        var candId = candidate?.ModelId;
        if (CustomKit.IsNullOrWhiteSpace(savedId) && CustomKit.IsNullOrWhiteSpace(candId)) return true;
        return string.Equals(savedId, candId, StringComparison.OrdinalIgnoreCase);
    }

    private void OnSelectVanillaClicked()
    {
        _pendingModel = null;
        _hasPendingModelChange = !IsSameAsSavedModel(null);

        if (_screen != null && _screen.graphics != null)
        {
            var ctrl = CustomModelController.GetOrAdd(_screen.graphics);
            ctrl.ClearCustomModel(clearPending: true);
            SchedulePortraitCameraUpdate();
        }

        HighlightEquippedButton();
        UpdateStatusText();
    }

    private void OnSelectModelClicked(CustomModelDescriptor descriptor)
    {
        if (descriptor == null) return;

        _pendingModel = descriptor;
        _hasPendingModelChange = !IsSameAsSavedModel(descriptor);

        // Preview on the turntable ONLY — wait for SAVE CHANGES before equipping, saving config, or syncing to server!
        if (_screen != null && _screen.graphics != null)
        {
            var ctrl = CustomModelController.GetOrAdd(_screen.graphics);
            var localId = CustomKitManager.SyncService != null ? CustomKitManager.SyncService.GetLocalUserId() : -1;
            ctrl.BindUser(localId > 0 ? localId : _screen.displayedUserId, isPreview: true);

            if (!CustomKit.IsNullOrWhiteSpace(descriptor.LocalPath))
            {
                ctrl.ApplyModel(descriptor);
                ApplyPendingFacePreviewToTurntable();
                SchedulePortraitCameraUpdate();
            }
            else if (CustomKitManager.SyncService != null)
            {
                var targetModelId = descriptor.ModelId;
                CustomKitManager.SyncService.DownloadForPreview(descriptor, downloaded =>
                {
                    if (this == null || downloaded == null || _screen == null || _screen.graphics == null) return;
                    if (_hasPendingModelChange && _pendingModel != null &&
                        string.Equals(_pendingModel.ModelId, targetModelId, StringComparison.OrdinalIgnoreCase))
                    {
                        var previewCtrl = CustomModelController.GetOrAdd(_screen.graphics);
                        previewCtrl.ApplyModel(downloaded);
                        ApplyPendingFacePreviewToTurntable();
                        SchedulePortraitCameraUpdate();
                    }
                });
            }
        }

        HighlightEquippedButton();
        UpdateStatusText();
    }

    private void OnSaveAllChangesClicked()
    {
        if (!HasPendingChanges) return;

        bool faceSaved = _hasPendingFaceChange;
        if (_hasPendingFaceChange)
        {
            if (CustomKit.EnableFacialExpressions != null) CustomKit.EnableFacialExpressions.Value = _pendingFaceEnabled;
            if (CustomKit.EnableAutoBlink != null) CustomKit.EnableAutoBlink.Value = _pendingBlink;
            if (CustomKit.DefaultExpression != null) CustomKit.DefaultExpression.Value = _pendingExpression.ToString().ToLowerInvariant();
            var localId = CustomKitManager.SyncService != null ? CustomKitManager.SyncService.GetLocalUserId() : -1;
            if (localId > 0) CustomKit.SaveCurrentFaceSettingsForUser(localId);
            _hasPendingFaceChange = false;
            ApplyPendingFacePreviewToTurntable();
            FacialExpressionController.NotifySettingsChanged();
        }

        if (_hasPendingModelChange && CustomKitManager.SyncService != null)
        {
            var modelToCommit = _pendingModel;
            _hasPendingModelChange = false;
            _pendingModel = null;

            if (modelToCommit == null)
            {
                CustomKitManager.SyncService.ClearLocalModel((ok, msg) =>
                {
                    HighlightEquippedButton();
                    UpdateStatusText();
                });
            }
            else
            {
                bool upload = CustomKit.AutoUploadOnEquip == null || CustomKit.AutoUploadOnEquip.Value;
                CustomKitManager.SyncService.EquipLocalModel(modelToCommit, uploadToServer: upload, onComplete: (ok, msg) =>
                {
                    HighlightEquippedButton();
                    UpdateStatusText();
                });
            }
        }
        else if (faceSaved && CustomKitManager.SyncService != null)
        {
            CustomKitManager.SyncService.SyncLocalFaceSettings((ok, msg) =>
            {
                UpdateStatusText();
            });
        }

        if (_screen != null)
        {
            _screen.IndicateChangesSaved();
        }
        HighlightEquippedButton();
        UpdateExpressionButtons();
        UpdateStatusText();
    }

    public void DiscardPendingChangesAndRestore(bool restoreTurntable)
    {
        bool hadChanges = HasPendingChanges;
        _hasPendingModelChange = false;
        _pendingModel = null;
        _hasPendingFaceChange = false;
        SyncPendingFaceFromSaved();
        ApplyPendingFacePreviewToTurntable();

        if (hadChanges && restoreTurntable)
        {
            ApplyPreviewAvatarModel();
        }

        HighlightEquippedButton();
        UpdateExpressionButtons();
        UpdateStatusText();
    }

    public void OnScreenActivated()
    {
        SubscribeEvents();
        DiscardPendingChangesAndRestore(restoreTurntable: false);
        if (_screen != null && _screen.graphics != null)
        {
            var ctrl = CustomModelController.GetOrAdd(_screen.graphics);
            ctrl.DeferRevealForTransition(frames: 4);
        }
        ApplyPreviewAvatarModel();
    }

    public void OnScreenDeactivated()
    {
        DiscardPendingChangesAndRestore(restoreTurntable: true);
    }

    private void OnRefreshClicked()
    {
        var pendingId = _pendingModel?.ModelId;
        var pendingName = _pendingModel?.DisplayName;

        CustomKitManager.ModelLibrary?.ScanLocalModels();
        CustomKitManager.SyncService?.RefreshCatalog();
        CustomKitManager.SyncService?.PollOnlinePlayers();

        if (_hasPendingModelChange && _pendingModel != null && CustomKitManager.ModelLibrary != null)
        {
            var refreshed = CustomKitManager.ModelLibrary.GetDescriptor(pendingId)
                            ?? (!CustomKit.IsNullOrWhiteSpace(pendingName)
                                ? CustomKitManager.ModelLibrary.FindByNameOrId(pendingName)
                                : null);
            _pendingModel = refreshed;
            if (refreshed == null)
            {
                _hasPendingModelChange = !IsSameAsSavedModel(null);
            }
        }

        ApplyPendingFacePreviewToTurntable();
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
            UpdateExpressionButtons();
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
        SchedulePortraitCameraUpdate();
    }

    /// <summary>
    /// Adjusts the bust/portrait close-up camera height to match the active custom model's actual head height
    /// (preserving short/tall characters without stretching them).
    /// </summary>
    public void SchedulePortraitCameraUpdate()
    {
        if (_screen == null || !_screen.Activated || _screen.isFullView) return;
        StartCoroutine(ApplyPortraitCameraHeightCoroutine());
    }

    private IEnumerator ApplyPortraitCameraHeightCoroutine()
    {
        // Wait for vanilla ZoomCameraIn's WaitForEndOfFrame() to finish setting CameraControl.TargetPosition
        yield return new WaitForEndOfFrame();
        yield return null;

        if (_screen == null || !_screen.Activated || _screen.isFullView || _screen.avatar == null || _screen.graphics == null)
        {
            yield break;
        }

        var ctrl = _screen.graphics.GetComponent<CustomModelController>();
        float yOffset = (ctrl != null && ctrl.HasActiveCustomModel) ? ctrl.GetPortraitCameraYOffset() : 0f;
        float targetY = Mathf.Clamp(1.54f + yOffset, 0.35f, 2.80f);

        CameraControl.TargetPosition = _screen.avatar.transform.TransformPoint(new Vector3(-0.6f, targetY, 1.6f));
        CameraControl.Rotation = _screen.avatar.transform.rotation * Quaternion.AngleAxis(152f, Vector3.up);
    }

    private static void SetButtonLabel(Button btn, string text)
    {
        if (btn == null) return;
        var tmp = btn.GetComponentInChildren<TextMeshProUGUI>(true);
        if (tmp != null)
        {
            tmp.enableWordWrapping = false;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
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
        if (__instance == null) return;
        var tabView = __instance.GetComponent<CustomModelTabView>();
        if (tabView != null)
        {
            if (value) tabView.OnScreenActivated();
            else tabView.OnScreenDeactivated();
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
            tabView.DiscardPendingChangesAndRestore(restoreTurntable: false);
            if (__instance.graphics != null)
            {
                var ctrl = CustomModelController.GetOrAdd(__instance.graphics);
                ctrl.DeferRevealForTransition(frames: 4);
            }
            tabView.ApplyPreviewAvatarModel();
        }
    }

    [HarmonyPatch(typeof(UICharacterCustomizationScreen), nameof(UICharacterCustomizationScreen.OnViewPortrait))]
    [HarmonyPostfix]
    private static void OnViewPortrait(UICharacterCustomizationScreen __instance)
    {
        if (__instance == null) return;
        var tabView = __instance.GetComponent<CustomModelTabView>();
        if (tabView != null)
        {
            tabView.SchedulePortraitCameraUpdate();
        }
    }
}
