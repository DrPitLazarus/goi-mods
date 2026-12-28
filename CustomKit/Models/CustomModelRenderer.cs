using HarmonyLib;
using Muse.Goi2.Entity;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace CustomKit.Models;

/// <summary>
/// Attached to each PlayerGraphics instance (in-match players and customization turntable)
/// to render a custom model in place of GoI's vanilla PlayerRig meshes.
/// </summary>
public class CustomModelController : MonoBehaviour
{
    private static readonly List<CustomModelController> ActiveControllers = new List<CustomModelController>();
    public static event Action<CustomModelController> OnModelChanged;

    public PlayerGraphics PlayerGraphics { get; private set; }
    public int BoundUserId { get; private set; } = -1;
    public bool IsPreviewAvatar { get; set; } = false;
    public bool IsAiPreviewController => PlayerGraphics != null && IsAiPlayer(PlayerGraphics.Player);
    public string ActiveModelId => _activeDescriptor?.ModelId;
    public bool HasActiveCustomModel => _activeDescriptor != null && _customInstance != null;

    public static bool IsAiPlayer(NetworkedPlayer player)
    {
        if (player == null || player.IsLocalPlayer) return false;
        return (player.PlayerType & Muse.Icarus.Common.AvatarType.AI) != 0 ||
               (!player.IsHuman && player.UserId <= 0);
    }

    public static int RefreshAllAiPlayers()
    {
        bool enabled = CustomKit.ApplyLocalModelToAi != null && CustomKit.ApplyLocalModelToAi.Value;
        var localDesc = enabled ? CustomKitManager.SyncService?.GetLocalEquippedDescriptor() : null;

        // Discover any already-spawned AI PlayerGraphics in the active scene that do not have a controller yet
        var allGraphics = UnityEngine.Object.FindObjectsOfType<PlayerGraphics>();
        if (allGraphics != null)
        {
            for (int i = 0; i < allGraphics.Length; i++)
            {
                var pg = allGraphics[i];
                if (pg == null || !IsAiPlayer(pg.Player)) continue;
                var ctrl = GetOrAdd(pg);
                if (ctrl != null && ctrl.BoundUserId < 0)
                {
                    ctrl.BindUser(pg.Player.UserId, isPreview: false);
                }
            }
        }

        int updated = 0;
        for (int i = ActiveControllers.Count - 1; i >= 0; i--)
        {
            var ctrl = ActiveControllers[i];
            if (ctrl == null)
            {
                ActiveControllers.RemoveAt(i);
                continue;
            }

            if (!ctrl.IsAiPreviewController) continue;

            if (enabled && localDesc != null)
            {
                ctrl.ApplyModel(localDesc);
            }
            else
            {
                ctrl.ClearCustomModel(clearPending: true);
            }
            updated++;
        }

        return updated;
    }

    /// <summary>
    /// Returns the vertical camera Y offset (relative to vanilla GoI's 1.54m portrait camera height)
    /// needed to center the bust/portrait camera on this custom model's head, or 0f if vanilla.
    /// </summary>
    public float GetPortraitCameraYOffset()
    {
        if (!HasActiveCustomModel || PlayerGraphics == null) return 0f;

        var retargeter = _customInstance.GetComponent<SkeletonRetargeter>();
        if (retargeter != null && retargeter.CustomHeadBindHeight > 0.1f)
        {
            return retargeter.CustomHeadBindHeight - retargeter.GoiHeadBindHeight;
        }

        // Fallback for static OBJ / non-retargeted models: estimate head height from renderer bounds
        if (_customRenderers != null && _customRenderers.Length > 0)
        {
            bool hasBounds = false;
            var worldBounds = new Bounds();
            for (int i = 0; i < _customRenderers.Length; i++)
            {
                var r = _customRenderers[i];
                if (r == null) continue;
                if (!hasBounds) { worldBounds = r.bounds; hasBounds = true; }
                else worldBounds.Encapsulate(r.bounds);
            }
            if (hasBounds)
            {
                float topLocalY = PlayerGraphics.transform.InverseTransformPoint(worldBounds.max).y;
                float estHeadY = topLocalY * 0.88f;
                return estHeadY - 1.54f;
            }
        }

        return 0f;
    }

    private CustomModelDescriptor _activeDescriptor;
    private GameObject _customInstance;
    private Renderer[] _customRenderers = new Renderer[0];
    private Animator _customAnimator;
    private bool _hasSpeedParam;
    private bool _lastVanillaRendered = true;
    private PlayerRig _boundRig;

    public static IList<CustomModelController> All => ActiveControllers;

    public static CustomModelController GetOrAdd(PlayerGraphics graphics)
    {
        if (graphics == null) return null;
        var ctrl = graphics.GetComponent<CustomModelController>();
        if (ctrl == null)
        {
            ctrl = graphics.gameObject.AddComponent<CustomModelController>();
        }
        ctrl.PlayerGraphics = graphics;
        return ctrl;
    }

    public static void RefreshAllForUser(int userId, CustomModelDescriptor descriptor)
    {
        for (int i = ActiveControllers.Count - 1; i >= 0; i--)
        {
            var ctrl = ActiveControllers[i];
            if (ctrl == null)
            {
                ActiveControllers.RemoveAt(i);
                continue;
            }

            if (ctrl.BoundUserId == userId)
            {
                ctrl.ApplyModel(descriptor);
            }
        }
    }

    public static void RefreshFaceForUser(int userId, PlayerModelAssignment assignment)
    {
        for (int i = ActiveControllers.Count - 1; i >= 0; i--)
        {
            var ctrl = ActiveControllers[i];
            if (ctrl == null)
            {
                ActiveControllers.RemoveAt(i);
                continue;
            }

            if (ctrl.BoundUserId == userId)
            {
                ctrl.ApplySyncedFaceState(assignment);
            }
        }
    }

    public void ApplySyncedFaceState(PlayerModelAssignment assignment = null)
    {
        if (_customInstance == null || IsPreviewAvatar || IsLocalPlayerController || IsAiPreviewController)
        {
            return;
        }

        var face = _customInstance.GetComponent<FacialExpressionController>();
        if (face == null) return;

        if (assignment == null && BoundUserId > 0)
        {
            assignment = CustomKitManager.SyncService?.GetAssignment(BoundUserId);
        }

        if (assignment == null || !assignment.HasFaceMetadata)
        {
            face.ClearRemoteSyncedFace();
            return;
        }

        bool faceEnabled = assignment.FaceEnabled ?? true;
        bool blinkEnabled = assignment.FaceBlink ?? true;
        FacialExpressionController.ExpressionPreset preset = FacialExpressionController.ExpressionPreset.Neutral;
        if (!CustomKit.IsNullOrWhiteSpace(assignment.FaceExpression))
        {
            FacialExpressionController.TryParsePreset(assignment.FaceExpression, out preset);
        }

        face.SetRemoteSyncedFace(faceEnabled, blinkEnabled, preset);
    }

    public bool IsLocalPlayerController
    {
        get
        {
            if (PlayerGraphics != null && PlayerGraphics.Player != null)
            {
                return PlayerGraphics.Player.IsLocalPlayer;
            }
            int localId = CustomKitManager.SyncService != null ? CustomKitManager.SyncService.GetLocalUserId() : -1;
            return localId > 0 && BoundUserId == localId;
        }
    }

    public bool ShouldRenderCustomModel()
    {
        if (CustomKit.EnableCustomModels != null && !CustomKit.EnableCustomModels.Value)
        {
            return false;
        }

        if (IsLocalPlayerController)
        {
            return CustomKit.ShowLocalPlayerCustomModel == null || CustomKit.ShowLocalPlayerCustomModel.Value;
        }

        return CustomKit.ShowOtherPlayersCustomModels == null || CustomKit.ShowOtherPlayersCustomModels.Value;
    }

    public static void RefreshAllVisibility()
    {
        for (int i = ActiveControllers.Count - 1; i >= 0; i--)
        {
            var ctrl = ActiveControllers[i];
            if (ctrl == null)
            {
                ActiveControllers.RemoveAt(i);
                continue;
            }

            if (!ctrl.ShouldRenderCustomModel())
            {
                ctrl.ClearCustomModel(clearPending: false);
            }
            else if (ctrl._activeDescriptor != null)
            {
                if (ctrl._customInstance == null)
                {
                    ctrl.RebuildInstance();
                }
                else
                {
                    ctrl.SyncVisibilityAndLayer();
                }
            }
        }
    }

    public static bool IsModelInUse(string modelId)
    {
        if (CustomKit.IsNullOrWhiteSpace(modelId)) return false;
        for (int i = ActiveControllers.Count - 1; i >= 0; i--)
        {
            var ctrl = ActiveControllers[i];
            if (ctrl == null)
            {
                ActiveControllers.RemoveAt(i);
                continue;
            }
            if (ctrl._activeDescriptor != null &&
                string.Equals(ctrl._activeDescriptor.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Rebuilds active controllers whose loaded template assets were unloaded during a local library rescan
    /// (for example when a model file or its sidecar .json was edited or deleted on disk).
    /// </summary>
    public static void ReloadActiveModelsForUnloadedTemplates(ModelLibrary library, ICollection<string> unloadedModelIds)
    {
        if (unloadedModelIds == null || unloadedModelIds.Count == 0) return;

        for (int i = ActiveControllers.Count - 1; i >= 0; i--)
        {
            var ctrl = ActiveControllers[i];
            if (ctrl == null)
            {
                ActiveControllers.RemoveAt(i);
                continue;
            }

            if (ctrl._activeDescriptor == null) continue;
            var oldDesc = ctrl._activeDescriptor;
            if (!unloadedModelIds.Contains(oldDesc.ModelId)) continue;

            CustomModelDescriptor freshDesc = null;
            if (library != null)
            {
                freshDesc = library.GetDescriptor(oldDesc.ModelId);
                if (freshDesc == null && !CustomKit.IsNullOrWhiteSpace(oldDesc.DisplayName))
                {
                    freshDesc = library.FindByNameOrId(oldDesc.DisplayName);
                }
            }

            if (freshDesc != null)
            {
                ctrl.ClearCustomModel(clearPending: false);
                ctrl.ApplyModel(freshDesc);
            }
            else if (oldDesc.Source == CustomModelSource.Local)
            {
                ctrl.ClearCustomModel(clearPending: true);
            }
        }
    }

    public static void ClearPreviewPoolForModel(string modelId)
    {
        for (int i = ActiveControllers.Count - 1; i >= 0; i--)
        {
            var ctrl = ActiveControllers[i];
            if (ctrl != null) ctrl.EvictFromPreviewPool(modelId);
        }
    }

    public static void ClearAllPreviewPools()
    {
        for (int i = ActiveControllers.Count - 1; i >= 0; i--)
        {
            var ctrl = ActiveControllers[i];
            if (ctrl != null) ctrl.DestroyPreviewPool();
        }
    }

    private void Awake()
    {
        PlayerGraphics = GetComponent<PlayerGraphics>();
        if (!ActiveControllers.Contains(this))
        {
            ActiveControllers.Add(this);
        }
    }

    private void OnDestroy()
    {
        ActiveControllers.Remove(this);
        DestroyCustomInstance();
        DestroyPreviewPool();
    }

    private void LateUpdate()
    {
        if (_pendingPoseReveal && _customInstance != null)
        {
            var retargeter = _customInstance.GetComponent<SkeletonRetargeter>();
            bool poseReady = retargeter == null || retargeter.RetargetedFrameCount >= 1;
            if (poseReady && Time.frameCount >= _minRevealFrame)
            {
                _pendingPoseReveal = false;
                SyncVisibilityAndLayer();
            }
        }

        if (_customAnimator == null || !_hasSpeedParam || PlayerGraphics == null || PlayerGraphics.Player == null)
        {
            return;
        }

        try
        {
            var speed = PlayerGraphics.Player.PositionVelocity.magnitude;
            _customAnimator.SetFloat("Speed", speed);
        }
        catch
        {
            _hasSpeedParam = false;
        }
    }

    /// <summary>
    /// Temporarily keeps custom renderers hidden for a few frames during screen transitions
    /// (e.g. entering Character Customization while GoI's ZoomCameraOut moves the camera off-center
    /// and the rig's initial pose settles) so the model appears cleanly in its final spot and pose.
    /// </summary>
    public void DeferRevealForTransition(int frames = 4)
    {
        _pendingPoseReveal = true;
        _minRevealFrame = Mathf.Max(_minRevealFrame, Time.frameCount + Mathf.Max(1, frames));
        if (_customInstance != null)
        {
            var retargeter = _customInstance.GetComponent<SkeletonRetargeter>();
            if (retargeter != null) retargeter.ResetRetargetedFrameCount();
            SyncVisibilityAndLayer();
        }
    }

    public void BindUser(int userId, bool isPreview = false)
    {
        BoundUserId = userId;
        IsPreviewAvatar = isPreview;
    }

    public void ApplyModel(CustomModelDescriptor descriptor)
    {
        if (descriptor == null)
        {
            ClearCustomModel(clearPending: true);
            return;
        }

        if (!ShouldRenderCustomModel())
        {
            _activeDescriptor = descriptor;
            ClearCustomModel(clearPending: false);
            return;
        }

        var rig = PlayerGraphics != null ? PlayerGraphics.playerRig : null;
        if (_activeDescriptor != null &&
            string.Equals(_activeDescriptor.ModelId, descriptor.ModelId, StringComparison.OrdinalIgnoreCase) &&
            _customInstance != null &&
            _boundRig == rig &&
            rig != null)
        {
            SyncVisibilityAndLayer();
            return;
        }

        _activeDescriptor = descriptor;
        RebuildInstance();
    }

    public void ClearCustomModel(bool clearPending = true)
    {
        _loadGeneration++;
        _waitingForBindPoses = false;
        _bindPoseWaitTimedOut = false;
        if (clearPending)
        {
            _activeDescriptor = null;
            _pendingPoseReveal = false;
        }

        if (!clearPending)
        {
            // Explicit reload (brightness/shading change): destroy active & pooled instances cleanly
            DestroyCustomInstance();
            DestroyPreviewPool();
        }
        else if (IsPreviewAvatar && _customInstance != null && !CustomKit.IsNullOrWhiteSpace(_activeInstanceModelId))
        {
            ParkActiveInstanceInPreviewPool();
        }
        else
        {
            DestroyCustomInstance();
        }

        RestoreVanillaRenderers();
        OnModelChanged?.Invoke(this);
    }

    internal void OnRigLoaded()
    {
        _bindPoseWaitTimedOut = false;
        if (_activeDescriptor != null && ShouldRenderCustomModel())
        {
            RebuildInstance();
        }
    }

    internal void OnVanillaAssetLoaded()
    {
        if (_waitingForBindPoses && _activeDescriptor != null && ShouldRenderCustomModel())
        {
            SuppressVanillaRenderers();
            if (HasRigBindPoses(PlayerGraphics?.playerRig))
            {
                _waitingForBindPoses = false;
                RebuildInstance();
            }
            return;
        }

        if (HasActiveCustomModel)
        {
            // If SkeletonRetargeter initialized before GoI's body mesh bindposes finished loading,
            // rebuild once bindposes are available so T-pose / arm angles calibrate accurately!
            var retargeter = _customInstance != null ? _customInstance.GetComponent<SkeletonRetargeter>() : null;
            if (retargeter != null &&
                !retargeter.UsedBindPoses &&
                HasRigBindPoses(PlayerGraphics?.playerRig))
            {
                RebuildInstance();
                return;
            }

            SuppressVanillaRenderers();
            SyncVisibilityAndLayer();
        }
    }

    internal void OnFirstOrThirdPersonChanged()
    {
        if (HasActiveCustomModel)
        {
            SuppressVanillaRenderers();
            SyncVisibilityAndLayer();
        }
    }

    internal void OnVanillaIsRenderedSet(bool rendered)
    {
        _lastVanillaRendered = rendered;
        if (HasActiveCustomModel)
        {
            SuppressVanillaRenderers();
            SyncVisibilityAndLayer();
        }
    }

    private const int MaxPreviewPoolSize = 8;
    private readonly Dictionary<string, GameObject> _previewPool = new Dictionary<string, GameObject>(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _previewPoolOrder = new List<string>();
    private PlayerRig _previewPoolRig;
    private string _activeInstanceModelId;
    private int _loadGeneration;
    private bool _waitingForBindPoses;
    private bool _bindPoseWaitTimedOut;
    private bool _pendingPoseReveal;
    private int _minRevealFrame;

    private static bool HasRigBindPoses(PlayerRig rig)
    {
        return rig != null &&
               rig.body != null &&
               rig.body.sharedMesh != null &&
               rig.body.sharedMesh.bindposes != null &&
               rig.body.sharedMesh.bindposes.Length > 0;
    }

    private static bool NeedsRigBindPoses(CustomModelDescriptor descriptor)
    {
        if (descriptor == null) return false;
        var config = descriptor.TransformConfig ?? ModelTransformConfig.Default();
        if (!config.RebindSkeleton) return false;
        return descriptor.Format == CustomModelFormat.Glb || descriptor.Format == CustomModelFormat.AssetBundle;
    }

    private IEnumerator WaitForBindPosesFallbackCoroutine(int expectedGen)
    {
        yield return new WaitForSeconds(1.5f);
        if (this == null || _loadGeneration != expectedGen || !_waitingForBindPoses) yield break;
        _waitingForBindPoses = false;
        _bindPoseWaitTimedOut = true;
        if (_activeDescriptor != null && ShouldRenderCustomModel())
        {
            RebuildInstance();
        }
    }

    private void RebuildInstance()
    {
        int myGen = ++_loadGeneration;

        if (_activeDescriptor == null || PlayerGraphics == null || PlayerGraphics.playerRig == null)
        {
            _waitingForBindPoses = false;
            DestroyCustomInstance();
            return;
        }

        if (CustomKitManager.ModelLibrary == null)
        {
            _waitingForBindPoses = false;
            DestroyCustomInstance();
            return;
        }

        var currentRig = PlayerGraphics.playerRig;
        if (_previewPoolRig != null && _previewPoolRig != currentRig)
        {
            DestroyPreviewPool();
        }

        // Wait for GoI's body mesh bindposes to finish loading before instantiating a retargeted model
        // so it never appears briefly in A-pose before snapping to the live pose.
        if (NeedsRigBindPoses(_activeDescriptor) && !HasRigBindPoses(currentRig) && !_bindPoseWaitTimedOut)
        {
            _waitingForBindPoses = true;
            DestroyCustomInstance();
            SuppressVanillaRenderers();

            // Pre-warm the GLB template in the background so instantiation is instant once OnBodyLoaded fires
            if (_activeDescriptor.Format == CustomModelFormat.Glb &&
                CustomKitManager.ModelLibrary.TryGetCachedTemplate(_activeDescriptor.ModelId) == null)
            {
                CustomKitManager.ModelLibrary.GetOrLoadTemplateAsync(_activeDescriptor, null);
            }

            StartCoroutine(WaitForBindPosesFallbackCoroutine(myGen));
            return;
        }

        _waitingForBindPoses = false;

        // Ultra-fast path (<0.2ms!): reuse already-built inactive instance on the customization turntable!
        if (IsPreviewAvatar && TryActivateFromPreviewPool(_activeDescriptor.ModelId, currentRig))
        {
            return;
        }

        // Fast path: already cached in memory -> build from template
        var cached = CustomKitManager.ModelLibrary.TryGetCachedTemplate(_activeDescriptor.ModelId);
        if (cached != null && cached.TemplatePrefab != null)
        {
            InstantiateFromTemplate(cached);
            return;
        }

        // Non-blocking async path for uncached GLBs: keep previous visual alive until ready (zero freeze, zero flicker!)
        if (_activeDescriptor.Format == CustomModelFormat.Glb)
        {
            var expectedDesc = _activeDescriptor;
            CustomKitManager.ModelLibrary.GetOrLoadTemplateAsync(expectedDesc, loaded =>
            {
                if (this == null || _loadGeneration != myGen || _activeDescriptor != expectedDesc) return;
                if (PlayerGraphics == null || PlayerGraphics.playerRig == null) return;
                if (loaded == null || loaded.TemplatePrefab == null) return;
                InstantiateFromTemplate(loaded);
            });
            return;
        }

        var template = CustomKitManager.ModelLibrary.GetOrLoadTemplate(_activeDescriptor);
        if (template == null || template.TemplatePrefab == null)
        {
            DestroyCustomInstance();
            return;
        }

        InstantiateFromTemplate(template);
    }

    private void InstantiateFromTemplate(ModelLibrary.LoadedModelTemplate template)
    {
        if (IsPreviewAvatar && _customInstance != null && !CustomKit.IsNullOrWhiteSpace(_activeInstanceModelId) &&
            PlayerGraphics != null && _boundRig == PlayerGraphics.playerRig)
        {
            ParkActiveInstanceInPreviewPool();
        }
        else
        {
            DestroyCustomInstance();
        }

        if (_activeDescriptor == null || PlayerGraphics == null || PlayerGraphics.playerRig == null || template == null || template.TemplatePrefab == null)
        {
            return;
        }

        var playerRig = PlayerGraphics.playerRig;
        _boundRig = playerRig;
        _activeInstanceModelId = _activeDescriptor.ModelId;

        var config = _activeDescriptor.TransformConfig ?? ModelTransformConfig.Default();
        Transform attachParent = ResolveAttachParent(playerRig, config.AttachBone);

        _customInstance = Instantiate(template.TemplatePrefab);
        _customInstance.name = $"CustomKitModel_{_activeDescriptor.DisplayName}";
        _customInstance.transform.SetParent(attachParent, false);
        _customInstance.transform.localPosition = config.PositionOffset;
        _customInstance.transform.localEulerAngles = config.RotationOffset;
        _customInstance.transform.localScale = config.Scale == Vector3.zero ? Vector3.one : config.Scale;

        // Strip any colliders or audio listeners from custom models so they cannot affect gameplay physics or audio
        StripUnsafeComponents(_customInstance);

        bool reboundSkeleton = false;
        if (config.RebindSkeleton)
        {
            // For GLB models (or any humanoid rig with different bind-pose orientations),
            // use delta-rotation SkeletonRetargeter so proportions, bindposes, and extra hair/cloth bones stay intact!
            if (_activeDescriptor.Format == CustomModelFormat.Glb)
            {
                var retargeter = _customInstance.AddComponent<SkeletonRetargeter>();
                reboundSkeleton = retargeter.Initialize(playerRig, _customInstance, config);
                if (!reboundSkeleton)
                {
                    Destroy(retargeter);
                }
            }
            else
            {
                // For Unity AssetBundles: try direct bone rebinding if exact GoI bones match,
                // otherwise fall back to SkeletonRetargeter for Mixamo/Humanoid/custom rigs!
                reboundSkeleton = TryRebindSkeletonToPlayerRig(_customInstance, playerRig);
                if (reboundSkeleton && config.EnablePhysics)
                {
                    var spring = _customInstance.AddComponent<SpringBoneSimulator>();
                    if (spring.Initialize(PlayerGraphics, _customInstance, null, null, drivenByRetargeter: false) == 0)
                    {
                        Destroy(spring);
                    }
                }
                else if (!reboundSkeleton && _customInstance.GetComponentInChildren<SkinnedMeshRenderer>(true) != null)
                {
                    var retargeter = _customInstance.AddComponent<SkeletonRetargeter>();
                    reboundSkeleton = retargeter.Initialize(playerRig, _customInstance, config);
                    if (!reboundSkeleton)
                    {
                        Destroy(retargeter);
                    }
                }
            }
        }

        if (reboundSkeleton)
        {
            // GoI's AnimationLogic drives the PlayerRig skeleton; disable custom Animators so they don't conflict
            foreach (var anim in _customInstance.GetComponentsInChildren<Animator>(true))
            {
                anim.enabled = false;
            }
            foreach (var legacyAnim in _customInstance.GetComponentsInChildren<Animation>(true))
            {
                legacyAnim.enabled = false;
            }
        }
        else
        {
            _customAnimator = _customInstance.GetComponentInChildren<Animator>(true);
            _hasSpeedParam = HasFloatParameter(_customAnimator, "Speed");
        }

        FixupShaders(_customInstance, playerRig);
        _customRenderers = _customInstance.GetComponentsInChildren<Renderer>(true);
        _customInstance.SetActive(true);

        // Keep renderers hidden until SkeletonRetargeter has applied at least one pose pass
        // (and any screen-transition camera delay has elapsed) so the model never flashes in A-pose.
        if (reboundSkeleton && _customInstance.GetComponent<SkeletonRetargeter>() != null)
        {
            _pendingPoseReveal = true;
            _minRevealFrame = Mathf.Max(_minRevealFrame, Time.frameCount + 1);
        }

        SuppressVanillaRenderers();
        SyncVisibilityAndLayer();
        ApplySyncedFaceState();
        OnModelChanged?.Invoke(this);
    }

    private bool TryActivateFromPreviewPool(string modelId, PlayerRig currentRig)
    {
        if (CustomKit.IsNullOrWhiteSpace(modelId) || _previewPoolRig != currentRig) return false;

        GameObject pooled;
        if (!_previewPool.TryGetValue(modelId, out pooled) || pooled == null) return false;

        _previewPool.Remove(modelId);
        _previewPoolOrder.RemoveAll(id => string.Equals(id, modelId, StringComparison.OrdinalIgnoreCase));

        if (_customInstance != null && _customInstance != pooled && !CustomKit.IsNullOrWhiteSpace(_activeInstanceModelId))
        {
            ParkActiveInstanceInPreviewPool();
        }
        else if (_customInstance != pooled)
        {
            DestroyCustomInstance();
        }

        _customInstance = pooled;
        _boundRig = currentRig;
        _activeInstanceModelId = modelId;
        _customRenderers = _customInstance.GetComponentsInChildren<Renderer>(true);
        _customAnimator = _customInstance.GetComponentInChildren<Animator>(true);
        _hasSpeedParam = HasFloatParameter(_customAnimator, "Speed");
        _customInstance.SetActive(true);

        var pooledRetargeter = _customInstance.GetComponent<SkeletonRetargeter>();
        if (pooledRetargeter != null)
        {
            pooledRetargeter.ResetRetargetedFrameCount();
            _pendingPoseReveal = true;
            _minRevealFrame = Mathf.Max(_minRevealFrame, Time.frameCount + 1);
        }

        SuppressVanillaRenderers();
        SyncVisibilityAndLayer();
        ApplySyncedFaceState();
        OnModelChanged?.Invoke(this);
        return true;
    }

    private void ParkActiveInstanceInPreviewPool()
    {
        if (_customInstance == null) return;

        var id = _activeInstanceModelId;
        var rig = _boundRig;
        var inst = _customInstance;

        var retargeter = inst.GetComponent<SkeletonRetargeter>();
        if (retargeter != null) retargeter.RestoreEquipmentOffset();

        inst.SetActive(false);
        _customInstance = null;
        _customRenderers = new Renderer[0];
        _customAnimator = null;
        _hasSpeedParam = false;
        _activeInstanceModelId = null;

        if (CustomKit.IsNullOrWhiteSpace(id) || rig == null)
        {
            Destroy(inst);
            return;
        }

        if (_previewPoolRig != null && _previewPoolRig != rig)
        {
            DestroyPreviewPool();
        }
        _previewPoolRig = rig;

        GameObject existing;
        if (_previewPool.TryGetValue(id, out existing) && existing != null && existing != inst)
        {
            Destroy(existing);
        }
        _previewPool[id] = inst;
        _previewPoolOrder.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        _previewPoolOrder.Add(id);

        while (_previewPoolOrder.Count > MaxPreviewPoolSize)
        {
            var oldest = _previewPoolOrder[0];
            _previewPoolOrder.RemoveAt(0);
            if (_previewPool.TryGetValue(oldest, out var oldGo))
            {
                if (oldGo != null) Destroy(oldGo);
                _previewPool.Remove(oldest);
            }
        }
    }

    private void EvictFromPreviewPool(string modelId)
    {
        if (CustomKit.IsNullOrWhiteSpace(modelId)) return;
        if (_previewPool.TryGetValue(modelId, out var go))
        {
            if (go != null) Destroy(go);
            _previewPool.Remove(modelId);
        }
        _previewPoolOrder.RemoveAll(x => string.Equals(x, modelId, StringComparison.OrdinalIgnoreCase));
    }

    private void DestroyPreviewPool()
    {
        foreach (var kv in _previewPool)
        {
            if (kv.Value != null) Destroy(kv.Value);
        }
        _previewPool.Clear();
        _previewPoolOrder.Clear();
        _previewPoolRig = null;
    }

    private void DestroyCustomInstance()
    {
        if (_customInstance != null)
        {
            var retargeter = _customInstance.GetComponent<SkeletonRetargeter>();
            if (retargeter != null)
            {
                retargeter.RestoreEquipmentOffset();
            }
            Destroy(_customInstance);
            _customInstance = null;
        }
        _customRenderers = new Renderer[0];
        _customAnimator = null;
        _hasSpeedParam = false;
        _boundRig = null;
        _activeInstanceModelId = null;
    }

    private void SuppressVanillaRenderers()
    {
        if (PlayerGraphics == null) return;

        var rig = PlayerGraphics.playerRig;
        if (rig != null)
        {
            if (rig.body != null) rig.body.enabled = false;
            if (rig.hairRenderer != null) rig.hairRenderer.enabled = false;
            if (rig.hatRenderer != null) rig.hatRenderer.enabled = false;
            if (rig.gogglesRenderer != null) rig.gogglesRenderer.enabled = false;
            rig.StopHatEffects();
            rig.StopGogglesEffects();

            // Prevent Unity from culling GoI's Animation/Animator when vanilla renderers are disabled
            // (e.g. during bust close-up portrait view or when playing victory poses)
            foreach (var anim in rig.GetComponentsInChildren<Animation>(true))
            {
                if (anim != null) anim.cullingType = AnimationCullingType.AlwaysAnimate;
            }
            foreach (var animator in rig.GetComponentsInChildren<Animator>(true))
            {
                if (animator != null) animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            }
        }

        if (PlayerGraphics.medalInstance != null)
        {
            PlayerGraphics.medalInstance.SetActive(false);
            foreach (var mr in PlayerGraphics.medalInstance.GetComponentsInChildren<Renderer>(true))
            {
                mr.enabled = false;
            }
        }
    }

    private void RestoreVanillaRenderers()
    {
        if (PlayerGraphics == null) return;

        var rig = PlayerGraphics.playerRig;
        if (rig != null)
        {
            if (rig.body != null) rig.body.enabled = _lastVanillaRendered;
            if (rig.hairRenderer != null) rig.hairRenderer.enabled = _lastVanillaRendered;
            if (rig.hatRenderer != null) rig.hatRenderer.enabled = _lastVanillaRendered;
            if (rig.gogglesRenderer != null) rig.gogglesRenderer.enabled = _lastVanillaRendered;

            if (_lastVanillaRendered && rig.isThirdPerson)
            {
                rig.StartHatEffects();
                rig.StartGogglesEffects();
            }
        }

        if (PlayerGraphics.medalInstance != null && !PlayerGraphics.firstPerson)
        {
            PlayerGraphics.medalInstance.SetActive(_lastVanillaRendered);
            foreach (var mr in PlayerGraphics.medalInstance.GetComponentsInChildren<Renderer>(true))
            {
                mr.enabled = _lastVanillaRendered;
            }
        }
    }

    private void SyncVisibilityAndLayer()
    {
        if (_customInstance == null || PlayerGraphics == null) return;

        bool hideForFirstPerson = !IsPreviewAvatar &&
                                  PlayerGraphics.firstPerson &&
                                  (CustomKit.HideLocalModelInFirstPerson == null || CustomKit.HideLocalModelInFirstPerson.Value);

        bool shouldShow = !_pendingPoseReveal && (IsPreviewAvatar || (_lastVanillaRendered && !hideForFirstPerson));

        int targetLayer = LayerMask.NameToLayer("Default");
        if (IsPreviewAvatar && PlayerGraphics.gameObject.layer != 0)
        {
            // Match render-texture camera layers used by screens like UIProfilePanel
            targetLayer = PlayerGraphics.gameObject.layer;
        }
        else if (PlayerGraphics.playerRig != null && PlayerGraphics.playerRig.body != null && !hideForFirstPerson)
        {
            targetLayer = PlayerGraphics.playerRig.body.gameObject.layer;
        }
        if (targetLayer < 0) targetLayer = 0;

        SetLayerRecursive(_customInstance.transform, targetLayer);
        for (int i = 0; i < _customRenderers.Length; i++)
        {
            var r = _customRenderers[i];
            if (r == null) continue;
            r.enabled = shouldShow;
            r.gameObject.layer = targetLayer;
        }
    }

    private static void SetLayerRecursive(Transform t, int layer)
    {
        if (t == null) return;
        t.gameObject.layer = layer;
        for (int i = 0; i < t.childCount; i++)
        {
            SetLayerRecursive(t.GetChild(i), layer);
        }
    }

    private static Transform ResolveAttachParent(PlayerRig rig, string attachBone)
    {
        if (rig == null) return null;
        if (CustomKit.IsNullOrWhiteSpace(attachBone)) return rig.transform;

        var direct = rig.transform.Find(attachBone);
        if (direct != null) return direct;

        var found = FindChildRecursiveIgnoreCase(rig.transform, attachBone);
        return found != null ? found : rig.transform;
    }

    private static Transform FindChildRecursiveIgnoreCase(Transform root, string targetName)
    {
        if (root == null) return null;
        for (int i = 0; i < root.childCount; i++)
        {
            var child = root.GetChild(i);
            if (string.Equals(child.name, targetName, StringComparison.OrdinalIgnoreCase))
            {
                return child;
            }
            var deeper = FindChildRecursiveIgnoreCase(child, targetName);
            if (deeper != null) return deeper;
        }
        return null;
    }

    /// <summary>
    /// If a custom AssetBundle contains SkinnedMeshRenderers rigged to GoI's skeleton bone names,
    /// rebinds their bones to the live animated PlayerRig skeleton so all GoI animations play natively.
    /// </summary>
    private static bool TryRebindSkeletonToPlayerRig(GameObject customInstance, PlayerRig playerRig)
    {
        var skinnedMeshes = customInstance.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        if (skinnedMeshes == null || skinnedMeshes.Length == 0)
        {
            return false;
        }

        // Build map of GoI PlayerRig bones
        var rigBones = new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);
        CollectBoneTransforms(playerRig.transform, rigBones);
        if (playerRig.body != null && playerRig.body.bones != null)
        {
            for (int i = 0; i < playerRig.body.bones.Length; i++)
            {
                var b = playerRig.body.bones[i];
                if (b != null && !rigBones.ContainsKey(b.name))
                {
                    rigBones[b.name] = b;
                }
            }
        }

        bool anyRebound = false;
        for (int s = 0; s < skinnedMeshes.Length; s++)
        {
            var smr = skinnedMeshes[s];
            if (smr == null || smr.bones == null || smr.bones.Length == 0) continue;

            int matchCount = 0;
            var newBones = new Transform[smr.bones.Length];
            for (int i = 0; i < smr.bones.Length; i++)
            {
                var srcBone = smr.bones[i];
                if (srcBone == null) continue;

                Transform targetBone;
                if (TryMatchBone(rigBones, srcBone.name, out targetBone))
                {
                    newBones[i] = targetBone;
                    matchCount++;
                }
                else
                {
                    newBones[i] = srcBone;
                }
            }

            if (matchCount >= 3)
            {
                smr.bones = newBones;
                if (smr.rootBone != null)
                {
                    Transform matchedRoot;
                    if (TryMatchBone(rigBones, smr.rootBone.name, out matchedRoot))
                    {
                        smr.rootBone = matchedRoot;
                    }
                }
                else if (playerRig.body != null && playerRig.body.rootBone != null)
                {
                    smr.rootBone = playerRig.body.rootBone;
                }

                smr.updateWhenOffscreen = true;
                anyRebound = true;
                CustomKit.LogDebug($"Rebound SkinnedMeshRenderer '{smr.name}' ({matchCount}/{smr.bones.Length} bones matched GoI skeleton).");
            }
        }

        return anyRebound;
    }

    private static bool TryMatchBone(Dictionary<string, Transform> rigBones, string boneName, out Transform match)
    {
        if (rigBones.TryGetValue(boneName, out match)) return true;

        // Strip common exporter prefixes (e.g. "mixamorig:", "Armature|", "Bip01_")
        int colon = boneName.LastIndexOf(':');
        if (colon >= 0 && colon + 1 < boneName.Length)
        {
            if (rigBones.TryGetValue(boneName.Substring(colon + 1), out match)) return true;
        }

        int pipe = boneName.LastIndexOf('|');
        if (pipe >= 0 && pipe + 1 < boneName.Length)
        {
            if (rigBones.TryGetValue(boneName.Substring(pipe + 1), out match)) return true;
        }

        match = null;
        return false;
    }

    private static void CollectBoneTransforms(Transform current, Dictionary<string, Transform> map)
    {
        if (current == null) return;
        if (!map.ContainsKey(current.name))
        {
            map[current.name] = current;
        }
        for (int i = 0; i < current.childCount; i++)
        {
            CollectBoneTransforms(current.GetChild(i), map);
        }
    }

    private static void StripUnsafeComponents(GameObject root)
    {
        foreach (var col in root.GetComponentsInChildren<Collider>(true)) Destroy(col);
        foreach (var rb in root.GetComponentsInChildren<Rigidbody>(true)) Destroy(rb);
        foreach (var cam in root.GetComponentsInChildren<Camera>(true)) Destroy(cam);
        foreach (var al in root.GetComponentsInChildren<AudioListener>(true)) Destroy(al);
        foreach (var light in root.GetComponentsInChildren<Light>(true)) Destroy(light);
    }

    private static void FixupShaders(GameObject root, PlayerRig rig)
    {
        var fallbackShader = Shader.Find("Standard");
        if (fallbackShader == null && rig != null) fallbackShader = rig.thirdPersonShader;
        if (fallbackShader == null) fallbackShader = Shader.Find("Diffuse");
        if (fallbackShader == null) return;

        foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
        {
            var mats = renderer.materials;
            bool changed = false;
            for (int i = 0; i < mats.Length; i++)
            {
                var mat = mats[i];
                if (mat == null)
                {
                    mats[i] = new Material(fallbackShader);
                    changed = true;
                }
                else if (mat.shader == null ||
                         !mat.shader.isSupported ||
                         string.Equals(mat.shader.name, "Hidden/InternalErrorShader", StringComparison.OrdinalIgnoreCase))
                {
                    mat.shader = fallbackShader;
                    changed = true;
                }
            }
            if (changed)
            {
                renderer.materials = mats;
            }
        }
    }

    private static bool HasFloatParameter(Animator animator, string name)
    {
        if (animator == null || animator.runtimeAnimatorController == null) return false;
        try
        {
            foreach (var p in animator.parameters)
            {
                if (p.name == name && p.type == AnimatorControllerParameterType.Float)
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore uninitialized animator
        }
        return false;
    }

    public string DumpActiveCustomModelBones()
    {
        if (_customInstance == null) return "No active custom model instance on this character.";
        var sb = new StringBuilder();
        sb.AppendLine($"Custom model instance '{_customInstance.name}':");

        var retargeter = _customInstance.GetComponent<SkeletonRetargeter>();
        if (retargeter != null)
        {
            sb.Append(retargeter.DumpMappingSummary());
        }

        var smrs = _customInstance.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        sb.AppendLine($"SkinnedMeshRenderers ({smrs.Length}):");
        var seen = new HashSet<string>();
        foreach (var smr in smrs)
        {
            sb.AppendLine($"  SMR '{smr.name}' ({smr.bones?.Length ?? 0} bones):");
            if (smr.bones != null)
            {
                for (int i = 0; i < smr.bones.Length; i++)
                {
                    var b = smr.bones[i];
                    if (b != null && seen.Add(b.name))
                    {
                        sb.AppendLine($"    - {b.name}");
                    }
                }
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Diagnostic helper for model authors: dumps the GoI PlayerRig bone hierarchy to the log.
    /// </summary>
    public static string DumpRigBones(PlayerRig rig)
    {
        if (rig == null) return "No active PlayerRig found.";
        var sb = new StringBuilder();
        sb.AppendLine($"PlayerRig bone hierarchy ({rig.name}):");
        AppendTransformTree(rig.transform, 0, sb);

        if (rig.body != null && rig.body.bones != null)
        {
            sb.AppendLine($"SkinnedMeshRenderer.body bones ({rig.body.bones.Length}):");
            for (int i = 0; i < rig.body.bones.Length; i++)
            {
                var b = rig.body.bones[i];
                sb.AppendLine($"  [{i}] {(b != null ? b.name : "<null>")}");
            }
        }
        return sb.ToString();
    }

    private static void AppendTransformTree(Transform t, int depth, StringBuilder sb)
    {
        sb.Append(new string(' ', depth * 2));
        sb.AppendLine(t.name);
        for (int i = 0; i < t.childCount; i++)
        {
            AppendTransformTree(t.GetChild(i), depth + 1, sb);
        }
    }
}

[HarmonyPatch]
internal static class CustomModelRendererPatches
{
    [HarmonyPatch(typeof(NetworkedPlayer), nameof(NetworkedPlayer.RegisterNetworkedPlayer))]
    [HarmonyPostfix]
    private static void OnPlayerRegistered(NetworkedPlayer __instance)
    {
        if (__instance == null || __instance.UserId <= 0 || CustomModelController.IsAiPlayer(__instance)) return;

        if (CustomKitManager.SyncService != null)
        {
            CustomKitManager.SyncService.OnPlayerDiscovered(__instance.UserId, __instance.IsLocalPlayer);
        }
    }

    [HarmonyPatch(typeof(NetworkedPlayer), nameof(NetworkedPlayer.CreateGraphics))]
    [HarmonyPostfix]
    private static void OnPlayerCreateGraphics(NetworkedPlayer __instance)
    {
        if (__instance == null || __instance.Graphics == null) return;

        var ctrl = CustomModelController.GetOrAdd(__instance.Graphics);
        ctrl.BindUser(__instance.UserId, isPreview: false);

        if (CustomModelController.IsAiPlayer(__instance))
        {
            if (CustomKit.ApplyLocalModelToAi != null && CustomKit.ApplyLocalModelToAi.Value)
            {
                var localDesc = CustomKitManager.SyncService?.GetLocalEquippedDescriptor();
                if (localDesc != null)
                {
                    ctrl.ApplyModel(localDesc);
                }
            }
            return;
        }

        if (CustomKitManager.SyncService != null)
        {
            CustomKitManager.SyncService.ApplyCachedOrFetchForUser(__instance.UserId, ctrl);
        }
    }

    [HarmonyPatch(typeof(NetworkedPlayer), nameof(NetworkedPlayer.PlayerType), MethodType.Setter)]
    [HarmonyPostfix]
    private static void OnPlayerTypeSet(NetworkedPlayer __instance)
    {
        if (__instance == null || __instance.Graphics == null) return;
        if (CustomKit.ApplyLocalModelToAi == null || !CustomKit.ApplyLocalModelToAi.Value) return;
        if (!CustomModelController.IsAiPlayer(__instance)) return;

        var localDesc = CustomKitManager.SyncService?.GetLocalEquippedDescriptor();
        if (localDesc == null) return;

        var ctrl = CustomModelController.GetOrAdd(__instance.Graphics);
        if (ctrl != null && !ctrl.HasActiveCustomModel)
        {
            ctrl.BindUser(__instance.UserId, isPreview: false);
            ctrl.ApplyModel(localDesc);
        }
    }

    [HarmonyPatch(typeof(PlayerGraphics), nameof(PlayerGraphics.LoadRig))]
    [HarmonyPostfix]
    private static void OnPlayerGraphicsLoadRig(PlayerGraphics __instance)
    {
        if (__instance == null) return;

        var ctrl = CustomModelController.GetOrAdd(__instance);
        if (__instance.Player != null && CustomModelController.IsAiPlayer(__instance.Player))
        {
            if (CustomKit.ApplyLocalModelToAi != null && CustomKit.ApplyLocalModelToAi.Value)
            {
                var localDesc = CustomKitManager.SyncService?.GetLocalEquippedDescriptor();
                if (localDesc != null)
                {
                    ctrl.BindUser(__instance.Player.UserId, isPreview: false);
                    ctrl.ApplyModel(localDesc);
                    return;
                }
            }
            ctrl.OnRigLoaded();
            return;
        }

        if (ctrl.BoundUserId <= 0 && __instance.Player != null && __instance.Player.UserId > 0)
        {
            ctrl.BindUser(__instance.Player.UserId, isPreview: false);
            if (CustomKitManager.SyncService != null)
            {
                CustomKitManager.SyncService.ApplyCachedOrFetchForUser(__instance.Player.UserId, ctrl);
            }
        }
        else
        {
            ctrl.OnRigLoaded();
        }
    }

    [HarmonyPatch(typeof(PlayerGraphics), nameof(PlayerGraphics.OnBodyLoaded))]
    [HarmonyPostfix]
    private static void OnBodyLoaded(PlayerGraphics __instance) => NotifyVanillaAssetLoaded(__instance);

    [HarmonyPatch(typeof(PlayerGraphics), nameof(PlayerGraphics.OnHairLoaded))]
    [HarmonyPostfix]
    private static void OnHairLoaded(PlayerGraphics __instance) => NotifyVanillaAssetLoaded(__instance);

    [HarmonyPatch(typeof(PlayerGraphics), nameof(PlayerGraphics.OnHatLoaded))]
    [HarmonyPostfix]
    private static void OnHatLoaded(PlayerGraphics __instance) => NotifyVanillaAssetLoaded(__instance);

    [HarmonyPatch(typeof(PlayerGraphics), nameof(PlayerGraphics.OnGogglesLoaded))]
    [HarmonyPostfix]
    private static void OnGogglesLoaded(PlayerGraphics __instance) => NotifyVanillaAssetLoaded(__instance);

    [HarmonyPatch(typeof(PlayerGraphics), nameof(PlayerGraphics.SetMedal))]
    [HarmonyPostfix]
    private static void OnSetMedal(PlayerGraphics __instance) => NotifyVanillaAssetLoaded(__instance);

    [HarmonyPatch(typeof(PlayerGraphics), nameof(PlayerGraphics.UpdateMedal))]
    [HarmonyPostfix]
    private static void OnUpdateMedal(PlayerGraphics __instance) => NotifyVanillaAssetLoaded(__instance);

    private static void NotifyVanillaAssetLoaded(PlayerGraphics graphics)
    {
        if (graphics == null) return;
        var ctrl = graphics.GetComponent<CustomModelController>();
        if (ctrl != null)
        {
            ctrl.OnVanillaAssetLoaded();
        }
    }

    [HarmonyPatch(typeof(PlayerGraphics), nameof(PlayerGraphics.SetFirstPerson))]
    [HarmonyPostfix]
    private static void OnSetFirstPerson(PlayerGraphics __instance)
    {
        var ctrl = __instance?.GetComponent<CustomModelController>();
        if (ctrl != null) ctrl.OnFirstOrThirdPersonChanged();
    }

    [HarmonyPatch(typeof(PlayerGraphics), nameof(PlayerGraphics.SetThirdPerson))]
    [HarmonyPostfix]
    private static void OnSetThirdPerson(PlayerGraphics __instance)
    {
        var ctrl = __instance?.GetComponent<CustomModelController>();
        if (ctrl != null) ctrl.OnFirstOrThirdPersonChanged();
    }

    [HarmonyPatch(typeof(PlayerGraphics), nameof(PlayerGraphics.DestroyAvatar))]
    [HarmonyPrefix]
    private static void OnDestroyAvatar(PlayerGraphics __instance)
    {
        var ctrl = __instance?.GetComponent<CustomModelController>();
        if (ctrl != null) ctrl.ClearCustomModel(clearPending: false);
    }

    [HarmonyPatch(typeof(PlayerRig), nameof(PlayerRig.IsRendered), MethodType.Setter)]
    [HarmonyPostfix]
    private static void OnRigIsRenderedSet(PlayerRig __instance, bool value)
    {
        if (__instance == null) return;
        var ctrl = __instance.GetComponentInParent<CustomModelController>();
        if (ctrl != null)
        {
            ctrl.OnVanillaIsRenderedSet(value);
        }
    }

    [HarmonyPatch(typeof(UIProfilePanel), nameof(UIProfilePanel.ShowAvatar))]
    [HarmonyPostfix]
    private static void OnProfileShowAvatar(UIProfilePanel __instance)
    {
        if (__instance == null || __instance.graphics == null || CustomKitManager.SyncService == null) return;

        int userId = (__instance.currentUser != null && __instance.currentUser.Id > 0)
            ? __instance.currentUser.Id
            : CustomKitManager.SyncService.GetLocalUserId();

        if (userId <= 0) return;

        var ctrl = CustomModelController.GetOrAdd(__instance.graphics);
        ctrl.BindUser(userId, isPreview: true);
        CustomKitManager.SyncService.ApplyCachedOrFetchForUser(userId, ctrl);
    }

    [HarmonyPatch(typeof(UIStatsScreen), nameof(UIStatsScreen.Activate))]
    [HarmonyPostfix]
    private static void OnStatsScreenActivate(UIStatsScreen __instance)
    {
        ApplyLocalStatsAvatar(__instance);
    }

    [HarmonyPatch(typeof(UIStatsScreen), nameof(UIStatsScreen.ViewClassPanel))]
    [HarmonyPostfix]
    private static void OnStatsScreenViewClass(UIStatsScreen __instance)
    {
        ApplyLocalStatsAvatar(__instance);
    }

    private static void ApplyLocalStatsAvatar(UIStatsScreen screen)
    {
        if (screen == null || screen.graphics == null || CustomKitManager.SyncService == null) return;

        int userId = CustomKitManager.SyncService.GetLocalUserId();
        if (userId <= 0) return;

        var ctrl = CustomModelController.GetOrAdd(screen.graphics);
        ctrl.BindUser(userId, isPreview: true);
        CustomKitManager.SyncService.ApplyCachedOrFetchForUser(userId, ctrl);
    }

    /// <summary>
    /// Hooks PlayerGraphics.BuildAvatar(AvatarEntityImpl, Vector3), used by BOTH PvP (UIMatchCompleteState)
    /// and PvE/Coop (UICoopMatchCompleteState) Match End victory podiums to spawn winning crew avatars!
    /// </summary>
    [HarmonyPatch(typeof(PlayerGraphics), nameof(PlayerGraphics.BuildAvatar), new Type[] { typeof(AvatarEntityImpl), typeof(Vector3) })]
    [HarmonyPostfix]
    private static void OnBuildAvatar(AvatarEntityImpl fromEntity, PlayerGraphics __result)
    {
        if (__result == null || fromEntity == null || fromEntity.Id <= 0 || CustomKitManager.SyncService == null)
        {
            return;
        }

        var ctrl = CustomModelController.GetOrAdd(__result);
        ctrl.BindUser(fromEntity.Id, isPreview: true);
        CustomKitManager.SyncService.ApplyCachedOrFetchForUser(fromEntity.Id, ctrl);
    }

    [HarmonyPatch(typeof(UIPublicProfilePopup), nameof(UIPublicProfilePopup.SetAvatar))]
    [HarmonyPostfix]
    private static void OnPublicProfileSetAvatar(UIPublicProfilePopup __instance, PlayerGraphics graphics)
    {
        if (__instance == null || graphics == null || CustomKitManager.SyncService == null) return;

        int userId = (__instance.currentUser != null && __instance.currentUser.Id > 0)
            ? __instance.currentUser.Id
            : CustomKitManager.SyncService.GetLocalUserId();

        if (userId <= 0) return;

        var ctrl = CustomModelController.GetOrAdd(graphics);
        ctrl.BindUser(userId, isPreview: true);
        CustomKitManager.SyncService.ApplyCachedOrFetchForUser(userId, ctrl);
    }
}
