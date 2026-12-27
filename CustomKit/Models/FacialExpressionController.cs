using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;

namespace CustomKit.Models;

/// <summary>
/// Drives real-time facial expressions and organic auto-blinking on custom player models,
/// supporting both detailed bone-driven facial rigs (e.g. Uma Musume and generic facial skeletons)
/// and glTF/Unity BlendShape morph targets.
/// All bone offsets are pre-projected into each bone's parent local space relative to character-upright
/// Head coordinates so expressions work identically regardless of exporter bone axis conventions.
/// </summary>
public class FacialExpressionController : MonoBehaviour
{
    public enum ExpressionPreset
    {
        Neutral,
        Smile,
        Happy,
        Grin,
        Sad,
        Angry,
        Surprised,
        Wink,
        Smug,
        Sleepy
    }

    private struct ExpressionWeights
    {
        public float Smile;        // -1 (frown) .. +1 (smile)
        public float MouthOpen;    //  0 .. 1
        public float MouthWidth;   // -1 (round O) .. +1 (wide grin)
        public float BlinkL;       //  0 .. 1 (full blink: upper + lower lid)
        public float BlinkR;       //  0 .. 1
        public float UpperDroop;   //  0 .. 1 (relaxed upper-lid-only droop for Sleepy/Smug/Angry)
        public float HappyEyes;    //  0 .. 1 (lifts lower eyelids into ^_^ crescent)
        public float BrowRaiseL;   // -1 .. +1
        public float BrowRaiseR;   // -1 .. +1
        public float BrowTiltL;    // -1 (angry inner-down) .. +1 (sad inner-up)
        public float BrowTiltR;    // -1 (angry inner-down) .. +1 (sad inner-up)
        public float EyeWide;      //  0 .. 1 (lifts upper lids slightly for surprise)
    }

    private enum FaceBoneRole
    {
        UpperLidL,
        UpperLidR,
        LowerLidL,
        LowerLidR,
        BrowL,
        BrowR,
        MouthCornerL,
        MouthCornerR,
        MouthUpperLip,
        MouthLowerLip,
        MouthToothBottom,
        MouthInner,
        CheekL,
        CheekR
    }

    private class FaceBoneEntry
    {
        public Transform Bone;
        public FaceBoneRole Role;
        public Vector3 RestLocalPos;
        public Quaternion RestLocalRot;
        public Vector3 LocalRightPerMeter;
        public Vector3 LocalUpPerMeter;
        public Vector3 LocalFwdPerMeter;

        // Calibrated eyelid displacement vectors in Bone.parent local space:
        // - LidBlinkDeltaLocal: moves lid cleanly to the shared horizontal closed-eye seam (blink = 1)
        // - LidHappyDeltaLocal: moves lid to form a smooth curved ^_^ happy crescent (happyEyes = 1)
        public Vector3 LidBlinkDeltaLocal;
        public Vector3 LidHappyDeltaLocal;
        public float Weight;         // 0..1 contribution weight
        public float InnerToOuterT;  // 0 = near nose/center, 1 = outer corner/temple
        public float SideSign;       // -1 = left, +1 = right, 0 = center
        public bool IsSubLidBone;    // True for Eye_sub_* fallback bones (only enabled when core Eye_up_01..15 has hidden bones)
    }

    private enum BlendShapeChannel
    {
        BlinkAll,
        BlinkL,
        BlinkR,
        MouthOpen,
        Smile,
        Sad,
        Angry,
        Surprised,
        HappyEyes
    }

    private struct BlendShapeBinding
    {
        public SkinnedMeshRenderer Renderer;
        public int Index;
        public BlendShapeChannel Channel;
    }

    private static readonly Regex TrailingSideIndexRegex = new Regex(@"^(.+_[lr])_\d+$", RegexOptions.IgnoreCase);
    private static readonly Regex TrailingZeroIndexRegex = new Regex(@"^(.+)_0\d+$", RegexOptions.IgnoreCase);

    // Event fired whenever expression settings change (from UI or chat command) so UI stays in sync
    public static event Action OnExpressionSettingsChanged;

    public static readonly ExpressionPreset[] AllPresets =
    {
        ExpressionPreset.Neutral,
        ExpressionPreset.Smile,
        ExpressionPreset.Happy,
        ExpressionPreset.Sad,
        ExpressionPreset.Angry,
        ExpressionPreset.Surprised,
        ExpressionPreset.Smug,
        ExpressionPreset.Sleepy
    };

    public static void NotifySettingsChanged()
    {
        OnExpressionSettingsChanged?.Invoke();
    }

    private PlayerRig _playerRig;
    private PlayerGraphics _playerGraphics;
    private Transform _customRoot;
    private bool _drivenByRetargeter;

    private readonly List<FaceBoneEntry> _faceBones = new List<FaceBoneEntry>();
    private readonly List<BlendShapeBinding> _blendShapes = new List<BlendShapeBinding>();

    private float _faceScale = 1f;
    private bool _wasEnabled = true;

    // Smooth blended state
    private ExpressionWeights _current;
    private ExpressionPreset _overridePreset = ExpressionPreset.Neutral;
    private bool _hasOverridePreset;
    private bool _hasPreviewOverride;
    private bool _previewFaceEnabled = true;
    private bool _previewBlinkEnabled = true;
    private ExpressionPreset _previewPreset = ExpressionPreset.Neutral;

    // Synced facial state received from the backend for remote players
    private bool _hasRemoteSyncedFace;
    private bool _remoteFaceEnabled = true;
    private bool _remoteBlinkEnabled = true;
    private ExpressionPreset _remotePreset = ExpressionPreset.Neutral;

    // Organic auto-blink timer
    private float _nextBlinkTime;
    private float _blinkTimer = -1f;
    private bool _pendingDoubleBlink;

    public int FaceBoneCount => _faceBones.Count;
    public int BlendShapeBindingCount => _blendShapes.Count;
    public bool HasFacialRig => _faceBones.Count > 0 || _blendShapes.Count > 0;

    public static bool TryParsePreset(string text, out ExpressionPreset preset)
    {
        preset = ExpressionPreset.Neutral;
        if (CustomKit.IsNullOrWhiteSpace(text)) return false;

        switch (text.Trim().ToLowerInvariant())
        {
            case "neutral":
            case "default":
            case "normal":
            case "none":
                preset = ExpressionPreset.Neutral;
                return true;
            case "smile":
                preset = ExpressionPreset.Smile;
                return true;
            case "happy":
            case "joy":
                preset = ExpressionPreset.Happy;
                return true;
            case "grin":
            case "laugh":
            case "cheer":
                preset = ExpressionPreset.Grin;
                return true;
            case "sad":
            case "worried":
            case "sorrow":
            case "frown":
                preset = ExpressionPreset.Sad;
                return true;
            case "angry":
            case "mad":
            case "determined":
            case "serious":
                preset = ExpressionPreset.Angry;
                return true;
            case "surprised":
            case "shock":
            case "shocked":
            case "wow":
                preset = ExpressionPreset.Surprised;
                return true;
            case "wink":
                preset = ExpressionPreset.Wink;
                return true;
            case "smug":
            case "smirk":
                preset = ExpressionPreset.Smug;
                return true;
            case "sleepy":
            case "tired":
            case "bored":
                preset = ExpressionPreset.Sleepy;
                return true;
            default:
                return false;
        }
    }

    public static string GetPresetListText()
    {
        return "neutral, smile, happy, sad, angry, surprised, smug, sleepy";
    }

    public void SetOverridePreset(ExpressionPreset preset)
    {
        _overridePreset = preset;
        _hasOverridePreset = true;
    }

    public void ClearOverridePreset()
    {
        _hasOverridePreset = false;
    }

    /// <summary>
    /// Temporarily previews unsaved customization-screen facial settings on this avatar without modifying saved config.
    /// </summary>
    public void SetPreviewOverride(bool faceEnabled, bool blinkEnabled, ExpressionPreset preset)
    {
        _hasPreviewOverride = true;
        _previewFaceEnabled = faceEnabled;
        _previewBlinkEnabled = blinkEnabled;
        _previewPreset = preset;
    }

    public void ClearPreviewOverride()
    {
        _hasPreviewOverride = false;
    }

    /// <summary>
    /// Applies a remote player's synced facial expression settings fetched from the backend.
    /// </summary>
    public void SetRemoteSyncedFace(bool faceEnabled, bool blinkEnabled, ExpressionPreset preset)
    {
        _hasRemoteSyncedFace = true;
        _remoteFaceEnabled = faceEnabled;
        _remoteBlinkEnabled = blinkEnabled;
        _remotePreset = preset;
    }

    public void ClearRemoteSyncedFace()
    {
        _hasRemoteSyncedFace = false;
    }

    public int Initialize(
        PlayerRig playerRig,
        PlayerGraphics playerGraphics,
        GameObject customInstance,
        Dictionary<string, Transform> matchedHumanoidBones,
        Dictionary<string, Transform> goiBonesByName,
        Dictionary<string, Quaternion> goiBindRotInRig,
        bool drivenByRetargeter)
    {
        _playerRig = playerRig;
        _playerGraphics = playerGraphics;
        _customRoot = customInstance != null ? customInstance.transform : null;
        _drivenByRetargeter = drivenByRetargeter;
        _faceBones.Clear();
        _blendShapes.Clear();
        _current = default(ExpressionWeights);
        _nextBlinkTime = Time.time + UnityEngine.Random.Range(1.5f, 4.0f);
        _blinkTimer = -1f;
        _pendingDoubleBlink = false;

        if (_customRoot == null) return 0;

        Transform customHead = null;
        if (matchedHumanoidBones != null)
        {
            matchedHumanoidBones.TryGetValue("Head", out customHead);
        }

        Transform refFrame = (_playerRig != null)
            ? _playerRig.transform
            : (_customRoot.parent != null ? _customRoot.parent : _customRoot);

        // 1. Discover bone-driven facial rig under Head (or entire custom model if unmapped)
        DiscoverFacialBones(customInstance, customHead, refFrame);

        // 2. Discover BlendShape morph target bindings (for VRM/VRoid/Blender models)
        DiscoverBlendShapes(customInstance);

        if (HasFacialRig)
        {
            CustomKit.LogDebug($"FacialExpressionController initialized on '{_customRoot.name}': {_faceBones.Count} face bone(s), {_blendShapes.Count} blendshape binding(s), faceScale={_faceScale:0.00}.");
        }

        return _faceBones.Count + _blendShapes.Count;
    }

    private void LateUpdate()
    {
        if (!_drivenByRetargeter)
        {
            StepExpressions(Time.deltaTime);
        }
    }

    public void StepExpressions(float deltaTime)
    {
        if (!HasFacialRig || _customRoot == null) return;

        bool isLocalOrPreview = IsLocalOrPreviewAvatar();
        bool enabledNow;
        if (_hasPreviewOverride)
        {
            enabledNow = _previewFaceEnabled;
        }
        else if (!isLocalOrPreview && _hasRemoteSyncedFace)
        {
            enabledNow = _remoteFaceEnabled;
        }
        else
        {
            enabledNow = CustomKit.EnableFacialExpressions == null || CustomKit.EnableFacialExpressions.Value;
        }

        if (!enabledNow)
        {
            if (_wasEnabled)
            {
                ResetToNeutral();
                _wasEnabled = false;
            }
            return;
        }
        _wasEnabled = true;

        // Skip while hidden in first-person
        if (_playerGraphics != null && _playerGraphics.firstPerson &&
            (CustomKit.HideLocalModelInFirstPerson == null || CustomKit.HideLocalModelInFirstPerson.Value))
        {
            return;
        }

        float dt = Mathf.Clamp(deltaTime, 0.001f, 0.05f);

        // Determine active expression preset (preview override -> explicit override -> local config / remote synced)
        ExpressionPreset activePreset = ExpressionPreset.Neutral;
        if (_hasPreviewOverride)
        {
            activePreset = _previewPreset;
        }
        else if (_hasOverridePreset)
        {
            activePreset = _overridePreset;
        }
        else if (isLocalOrPreview && CustomKit.DefaultExpression != null)
        {
            TryParsePreset(CustomKit.DefaultExpression.Value, out activePreset);
        }
        else if (!isLocalOrPreview && _hasRemoteSyncedFace)
        {
            activePreset = _remotePreset;
        }

        ExpressionWeights target = GetPresetWeights(activePreset);

        // Smoothly interpolate expression weights so mood switches feel natural
        float exprRate = dt * 9.0f;
        _current.Smile = Mathf.MoveTowards(_current.Smile, target.Smile, exprRate);
        _current.MouthOpen = Mathf.MoveTowards(_current.MouthOpen, target.MouthOpen, dt * 14.0f);
        _current.MouthWidth = Mathf.MoveTowards(_current.MouthWidth, target.MouthWidth, exprRate);
        _current.UpperDroop = Mathf.MoveTowards(_current.UpperDroop, target.UpperDroop, exprRate);
        _current.HappyEyes = Mathf.MoveTowards(_current.HappyEyes, target.HappyEyes, exprRate);
        _current.BrowRaiseL = Mathf.MoveTowards(_current.BrowRaiseL, target.BrowRaiseL, exprRate);
        _current.BrowRaiseR = Mathf.MoveTowards(_current.BrowRaiseR, target.BrowRaiseR, exprRate);
        _current.BrowTiltL = Mathf.MoveTowards(_current.BrowTiltL, target.BrowTiltL, exprRate);
        _current.BrowTiltR = Mathf.MoveTowards(_current.BrowTiltR, target.BrowTiltR, exprRate);
        _current.EyeWide = Mathf.MoveTowards(_current.EyeWide, target.EyeWide, exprRate);

        // Organic procedural auto-blink (runs smoothly unless the active preset already closes/squints eyes)
        float procBlink = 0f;
        bool blinkConfigOn;
        if (_hasPreviewOverride)
        {
            blinkConfigOn = _previewBlinkEnabled;
        }
        else if (!isLocalOrPreview && _hasRemoteSyncedFace)
        {
            blinkConfigOn = _remoteBlinkEnabled;
        }
        else
        {
            blinkConfigOn = CustomKit.EnableAutoBlink == null || CustomKit.EnableAutoBlink.Value;
        }
        bool allowAutoBlink = blinkConfigOn &&
                              target.HappyEyes < 0.5f &&
                              target.BlinkL < 0.4f &&
                              target.BlinkR < 0.4f;
        if (allowAutoBlink)
        {
            procBlink = StepProceduralBlink(dt);
        }
        else
        {
            _blinkTimer = -1f;
        }

        float desiredBlinkL = Mathf.Clamp01(Mathf.Max(target.BlinkL, procBlink));
        float desiredBlinkR = Mathf.Clamp01(Mathf.Max(target.BlinkR, procBlink));
        float blinkSpeed = (desiredBlinkL > _current.BlinkL || desiredBlinkR > _current.BlinkR) ? 24.0f : 15.0f;
        _current.BlinkL = Mathf.MoveTowards(_current.BlinkL, desiredBlinkL, dt * blinkSpeed);
        _current.BlinkR = Mathf.MoveTowards(_current.BlinkR, desiredBlinkR, dt * blinkSpeed);

        ApplyBoneExpressions(_current);
        ApplyBlendShapeExpressions(_current);
    }

    public void ResetToNeutral()
    {
        _current = default(ExpressionWeights);
        for (int i = 0; i < _faceBones.Count; i++)
        {
            var e = _faceBones[i];
            if (e.Bone != null)
            {
                e.Bone.localPosition = e.RestLocalPos;
                e.Bone.localRotation = e.RestLocalRot;
            }
        }
        for (int i = 0; i < _blendShapes.Count; i++)
        {
            var b = _blendShapes[i];
            if (b.Renderer != null && b.Renderer.sharedMesh != null && b.Index < b.Renderer.sharedMesh.blendShapeCount)
            {
                b.Renderer.SetBlendShapeWeight(b.Index, 0f);
            }
        }
    }

    private bool IsLocalOrPreviewAvatar()
    {
        if (_playerGraphics == null) return true;
        if (_playerGraphics.Player == null) return true; // Customization screen / profile preview
        if (_playerGraphics.Player == NetworkedPlayer.Local) return true;
        return CustomKit.ApplyLocalModelToAi != null &&
               CustomKit.ApplyLocalModelToAi.Value &&
               CustomModelController.IsAiPlayer(_playerGraphics.Player);
    }

    private float StepProceduralBlink(float dt)
    {
        const float closeDuration = 0.055f;
        const float holdDuration = 0.025f;
        const float openDuration = 0.085f;
        const float totalDuration = closeDuration + holdDuration + openDuration;

        if (_blinkTimer >= 0f)
        {
            _blinkTimer += dt;
            if (_blinkTimer < closeDuration)
            {
                return Mathf.SmoothStep(0f, 1f, _blinkTimer / closeDuration);
            }
            if (_blinkTimer < closeDuration + holdDuration)
            {
                return 1f;
            }
            if (_blinkTimer < totalDuration)
            {
                float t = (_blinkTimer - closeDuration - holdDuration) / openDuration;
                return Mathf.SmoothStep(1f, 0f, t);
            }

            _blinkTimer = -1f;
            if (_pendingDoubleBlink)
            {
                _pendingDoubleBlink = false;
                _nextBlinkTime = Time.time + 0.14f;
            }
            else
            {
                _nextBlinkTime = Time.time + UnityEngine.Random.Range(2.8f, 5.8f);
                _pendingDoubleBlink = UnityEngine.Random.value < 0.12f;
            }
            return 0f;
        }

        if (Time.time >= _nextBlinkTime)
        {
            _blinkTimer = 0f;
        }
        return 0f;
    }

    private void ApplyBoneExpressions(ExpressionWeights w)
    {
        if (_faceBones.Count == 0) return;

        float s = _faceScale;
        for (int i = 0; i < _faceBones.Count; i++)
        {
            var e = _faceBones[i];
            if (e.Bone == null) continue;

            Vector3 localDelta = Vector3.zero;
            float dx = 0f, dy = 0f, dz = 0f;

            switch (e.Role)
            {
                case FaceBoneRole.UpperLidL:
                case FaceBoneRole.UpperLidR:
                {
                    float blink = (e.Role == FaceBoneRole.UpperLidL) ? w.BlinkL : w.BlinkR;
                    float closeAmt = Mathf.Clamp01(Mathf.Max(blink, w.UpperDroop));
                    // Blend cleanly between full-blink/droop horizontal seam and curved ^_^ happy crescent
                    // Note: Keep dz = 0 (strictly vertical along the flat anime eye plane) so inner white sclera
                    // meshes weighted to upper-lid bones NEVER push forward in front of or Z-fight with the iris!
                    if (w.HappyEyes > 0.001f)
                    {
                        Vector3 blinkPart = e.LidBlinkDeltaLocal * closeAmt;
                        Vector3 happyPart = e.LidHappyDeltaLocal * w.HappyEyes;
                        localDelta += Vector3.Lerp(blinkPart, happyPart, w.HappyEyes);
                    }
                    else
                    {
                        localDelta += e.LidBlinkDeltaLocal * closeAmt;
                    }
                    // Surprised widens upper lid slightly upward
                    if (w.EyeWide > 0.001f && closeAmt < 0.3f && w.HappyEyes < 0.3f)
                    {
                        dy += 0.0032f * s * w.EyeWide * e.Weight * (1f - closeAmt);
                    }
                    break;
                }

                case FaceBoneRole.LowerLidL:
                case FaceBoneRole.LowerLidR:
                {
                    float blink = (e.Role == FaceBoneRole.LowerLidL) ? w.BlinkL : w.BlinkR;
                    if (w.HappyEyes > 0.001f)
                    {
                        Vector3 blinkPart = e.LidBlinkDeltaLocal * blink;
                        Vector3 happyPart = e.LidHappyDeltaLocal * w.HappyEyes;
                        localDelta += Vector3.Lerp(blinkPart, happyPart, w.HappyEyes);
                    }
                    else
                    {
                        float smileWarmth = Mathf.Max(0f, w.Smile) * 0.22f;
                        localDelta += e.LidBlinkDeltaLocal * blink + e.LidHappyDeltaLocal * (smileWarmth * (1f - blink));
                    }
                    break;
                }

                case FaceBoneRole.BrowL:
                case FaceBoneRole.BrowR:
                {
                    bool isLeft = (e.Role == FaceBoneRole.BrowL);
                    float raise = isLeft ? w.BrowRaiseL : w.BrowRaiseR;
                    float tilt = isLeft ? w.BrowTiltL : w.BrowTiltR;

                    // t = 0 is inner brow (near nose), t = 1 is outer brow (near temple)
                    float innerW = 1f - e.InnerToOuterT;
                    float outerW = e.InnerToOuterT;

                    dy += 0.0046f * s * raise;
                    if (tilt >= 0f)
                    {
                        // Sad / worried: inner brow up, outer brow down
                        dy += (0.0044f * innerW - 0.0028f * outerW) * s * tilt;
                    }
                    else
                    {
                        // Angry / determined: inner brow angled down & gently inward, outer brow up
                        float ang = -tilt;
                        dy += (-0.0042f * innerW + 0.0024f * outerW) * s * ang;
                        dx += -e.SideSign * (0.0012f * innerW) * s * ang;
                    }

                    // Lift displaced eyebrow slightly forward (+Z) so the stretched brow ribbon clears the curved
                    // forehead skin and never Z-fights / flickers during Angry or Smug!
                    float browMove = Mathf.Clamp01(Mathf.Abs(raise) + Mathf.Abs(tilt));
                    dz += 0.0024f * s * browMove;
                    break;
                }

                case FaceBoneRole.MouthCornerL:
                case FaceBoneRole.MouthCornerR:
                {
                    float side = e.SideSign; // -1 = left, +1 = right
                    float t = e.InnerToOuterT; // ~1.0 at corners
                    float t2 = t * t;

                    // Gentle natural anime smile/frown curve at corners (never Joker-exaggerated)
                    if (w.Smile >= 0f)
                    {
                        // When mouth is open (Happy/Grin), keep corners flatter so top lip stays a clean anime 'D' instead of a U
                        float cornerLift = Mathf.Lerp(0.0036f, 0.0022f, w.MouthOpen);
                        dy += (-0.15f + 1.15f * t2) * cornerLift * s * w.Smile;
                        dx += side * t * 0.0026f * s * w.Smile;
                        dz -= 0.0010f * s * w.Smile * t2;
                    }
                    else
                    {
                        float frown = -w.Smile;
                        dy += (0.20f - 1.20f * t2) * 0.0030f * s * frown;
                        dx -= side * t * 0.0010f * s * frown;
                    }

                    // Width shaping: gentle wide grin (+1) or soft round O (-1) without pinching
                    dx += side * t * 0.0024f * s * w.MouthWidth;
                    dy -= 0.0012f * s * w.MouthOpen * (1f - Mathf.Max(0f, w.Smile) * 0.9f);
                    break;
                }

                case FaceBoneRole.MouthLowerLip:
                {
                    float t = e.InnerToOuterT; // 0 = center, ~0.82 = outer lower lip
                    float t2 = t * t;
                    // Broad cosine curve so Surprised/Happy/Grin open smoothly across the whole lip width (not a narrow slit!)
                    float openCurve = Mathf.Cos(t * (Mathf.PI * 0.40f));

                    if (w.Smile >= 0f)
                    {
                        // Closed smile gets a gentle curve; open smile flattens curve into a clean anime cup
                        float curveScale = Mathf.Lerp(0.0034f, 0.0016f, w.MouthOpen);
                        dy += (-0.15f + 1.15f * t2) * curveScale * s * w.Smile;
                        dx += e.SideSign * t * 0.0022f * s * w.Smile;
                    }
                    else
                    {
                        float frown = -w.Smile;
                        dy += (0.20f - 1.20f * t2) * 0.0028f * s * frown;
                    }

                    // Clean anime mouth opening (~10-12mm max instead of giant cavern)
                    dy -= 0.0115f * s * w.MouthOpen * openCurve;
                    dz -= 0.0022f * s * w.MouthOpen * openCurve;
                    dx += e.SideSign * t * 0.0022f * s * w.MouthWidth;
                    break;
                }

                case FaceBoneRole.MouthUpperLip:
                {
                    float t = e.InnerToOuterT; // 0 = center, ~0.82 = outer upper lip
                    float t2 = t * t;
                    float openCurve = Mathf.Cos(t * (Mathf.PI * 0.42f));

                    if (w.Smile >= 0f)
                    {
                        // Closed smile matches lower lip so lips seal cleanly; open smile keeps upper lip gently flat/arched ('D' shape!)
                        float curveScale = Mathf.Lerp(0.0034f, 0.0010f, w.MouthOpen);
                        dy += (-0.15f + 1.15f * t2) * curveScale * s * w.Smile;
                        dx += e.SideSign * t * 0.0022f * s * w.Smile;
                    }
                    else
                    {
                        float frown = -w.Smile;
                        dy += (0.20f - 1.20f * t2) * 0.0028f * s * frown;
                    }

                    // Gentle upper-lip arch on open mouth (slightly higher on neutral/surprised 'o', sleek on smiling 'D')
                    float upLift = Mathf.Lerp(0.0028f, 0.0014f, Mathf.Max(0f, w.Smile));
                    dy += upLift * s * w.MouthOpen * openCurve;
                    dx += e.SideSign * t * 0.0022f * s * w.MouthWidth;
                    break;
                }

                case FaceBoneRole.MouthToothBottom:
                {
                    dy -= 0.0095f * s * w.MouthOpen;
                    dz -= 0.0018f * s * w.MouthOpen;
                    break;
                }

                case FaceBoneRole.MouthInner:
                {
                    dy -= 0.0060f * s * w.MouthOpen;
                    break;
                }

                case FaceBoneRole.CheekL:
                case FaceBoneRole.CheekR:
                {
                    float cheer = Mathf.Clamp01(Mathf.Max(0f, w.Smile) * 0.65f + w.HappyEyes * 0.65f);
                    dy += 0.0022f * s * cheer;
                    break;
                }
            }

            localDelta += e.LocalRightPerMeter * dx
                        + e.LocalUpPerMeter * dy
                        + e.LocalFwdPerMeter * dz;

            e.Bone.localPosition = e.RestLocalPos + localDelta;
        }
    }

    private void ApplyBlendShapeExpressions(ExpressionWeights w)
    {
        if (_blendShapes.Count == 0) return;

        for (int i = 0; i < _blendShapes.Count; i++)
        {
            var b = _blendShapes[i];
            if (b.Renderer == null || b.Renderer.sharedMesh == null || b.Index >= b.Renderer.sharedMesh.blendShapeCount)
            {
                continue;
            }

            float val = 0f;
            switch (b.Channel)
            {
                case BlendShapeChannel.BlinkAll:
                    val = Mathf.Max(Mathf.Min(w.BlinkL, w.BlinkR), w.UpperDroop * 0.75f);
                    break;
                case BlendShapeChannel.BlinkL:
                    val = Mathf.Max(w.BlinkL, w.UpperDroop * 0.75f);
                    break;
                case BlendShapeChannel.BlinkR:
                    val = Mathf.Max(w.BlinkR, w.UpperDroop * 0.75f);
                    break;
                case BlendShapeChannel.MouthOpen:
                    val = w.MouthOpen;
                    break;
                case BlendShapeChannel.Smile:
                    val = Mathf.Max(0f, w.Smile);
                    break;
                case BlendShapeChannel.Sad:
                    val = Mathf.Max(0f, (w.BrowTiltL + w.BrowTiltR) * 0.5f);
                    break;
                case BlendShapeChannel.Angry:
                    val = Mathf.Max(0f, -(w.BrowTiltL + w.BrowTiltR) * 0.5f);
                    break;
                case BlendShapeChannel.Surprised:
                    val = w.EyeWide;
                    break;
                case BlendShapeChannel.HappyEyes:
                    val = w.HappyEyes;
                    break;
            }

            b.Renderer.SetBlendShapeWeight(b.Index, Mathf.Clamp(val * 100f, 0f, 100f));
        }
    }

    private void DiscoverFacialBones(GameObject customInstance, Transform customHead, Transform refFrame)
    {
        // Collect only actual skinned deform bones (skip *_Handle / *_end helpers)
        var skinnedBones = new List<Transform>();
        var seen = new HashSet<Transform>();
        foreach (var smr in customInstance.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (smr == null || smr.bones == null) continue;
            for (int i = 0; i < smr.bones.Length; i++)
            {
                var b = smr.bones[i];
                if (b != null && seen.Add(b) && !IsHelperBone(b.name))
                {
                    if (customHead == null || b.IsChildOf(customHead))
                    {
                        skinnedBones.Add(b);
                    }
                }
            }
        }

        if (skinnedBones.Count == 0) return;

        Vector3 refRight = refFrame.right;
        Vector3 refUp = refFrame.up;
        Vector3 refFwd = refFrame.forward;
        Vector3 headCenter = customHead != null ? customHead.position : _customRoot.position;

        // Estimate proportional face scale from eye-to-eye spacing (fallback 1.0)
        Transform eyeL = null, eyeR = null;
        var eyeSearchPool = customHead != null ? customHead.GetComponentsInChildren<Transform>(true) : skinnedBones.ToArray();
        for (int i = 0; i < eyeSearchPool.Length; i++)
        {
            if (IsHelperBone(eyeSearchPool[i].name)) continue;
            var norm = StripNumericSuffix(eyeSearchPool[i].name);
            if (eyeL == null && (norm == "eye_l" || norm == "skn_l_eye" || norm == "lefteye")) eyeL = eyeSearchPool[i];
            else if (eyeR == null && (norm == "eye_r" || norm == "skn_r_eye" || norm == "righteye")) eyeR = eyeSearchPool[i];
        }
        if (eyeL != null && eyeR != null)
        {
            float span = Vector3.Distance(eyeL.position, eyeR.position);
            if (span > 0.02f && span < 0.30f)
            {
                _faceScale = Mathf.Clamp(span / 0.080f, 0.50f, 1.80f);
            }
        }

        // Check whether detailed Uma-style child mouth/brow bones exist so we don't double-move container parents
        bool hasDetailedMouthChildren = false;
        bool hasDetailedBrowChildren = false;
        for (int i = 0; i < skinnedBones.Count; i++)
        {
            var norm = StripNumericSuffix(skinnedBones[i].name);
            if (norm.StartsWith("mouth_middle_") || norm.StartsWith("mouth_up_0") || norm.StartsWith("mouth_bottom_0"))
                hasDetailedMouthChildren = true;
            if (norm.StartsWith("eyebrow_0") || norm.Contains("_eyebrow_0"))
                hasDetailedBrowChildren = true;
        }

        var upperLidsL = new List<FaceBoneEntry>();
        var upperLidsR = new List<FaceBoneEntry>();
        var lowerLidsL = new List<FaceBoneEntry>();
        var lowerLidsR = new List<FaceBoneEntry>();
        var browsL = new List<FaceBoneEntry>();
        var browsR = new List<FaceBoneEntry>();

        for (int i = 0; i < skinnedBones.Count; i++)
        {
            var b = skinnedBones[i];
            if (b.parent == null) continue;
            var norm = StripNumericSuffix(b.name);

            FaceBoneRole? role = null;
            float weight = 1f;
            float sideSign = 0f;
            float innerToOuterT = 0f;
            bool isSubLid = false;

            // --- Upper Eyelids, Eyelashes, and Fallback Eye_sub_* Bones ---
            // (Eye_sub_* is only activated in CalibrateEyelidArcs on rigs like Winning Ticket where core Eye_up_02/03/13 are hidden!)
            if (norm.StartsWith("eye_up_") || norm.StartsWith("eyelashes_") || norm.StartsWith("eye_sub_"))
            {
                bool? isL = DetectSide(norm, b.position, headCenter, refRight);
                if (isL.HasValue)
                {
                    role = isL.Value ? FaceBoneRole.UpperLidL : FaceBoneRole.UpperLidR;
                    sideSign = isL.Value ? -1f : 1f;
                    weight = 1.0f;
                    isSubLid = norm.StartsWith("eye_sub_");
                }
            }
            // --- Lower Eyelids ---
            else if (norm.StartsWith("eye_bottom_"))
            {
                bool? isL = DetectSide(norm, b.position, headCenter, refRight);
                if (isL.HasValue)
                {
                    role = isL.Value ? FaceBoneRole.LowerLidL : FaceBoneRole.LowerLidR;
                    sideSign = isL.Value ? -1f : 1f;
                }
            }
            // --- Eyebrows (Uma Musume Eyebrow_01..04_L/R, Ctr_L/R_Eyebrow_01..03, generic) ---
            else if (norm.Contains("eyebrow") || norm.Contains("mayu"))
            {
                if (hasDetailedBrowChildren && (norm.Contains("offset") || norm.Contains("sub")))
                {
                    continue;
                }
                bool? isL = DetectSide(norm, b.position, headCenter, refRight);
                if (isL.HasValue)
                {
                    role = isL.Value ? FaceBoneRole.BrowL : FaceBoneRole.BrowR;
                    sideSign = isL.Value ? -1f : 1f;
                }
            }
            // --- Mouth Corners (t = 1.0) ---
            else if (norm.StartsWith("mouth_middle_") || norm == "skn_l_mouth" || norm == "skn_r_mouth" ||
                     (!hasDetailedMouthChildren && (norm == "mouth_l" || norm == "mouth_r")))
            {
                bool? isL = DetectSide(norm, b.position, headCenter, refRight);
                if (isL.HasValue)
                {
                    role = isL.Value ? FaceBoneRole.MouthCornerL : FaceBoneRole.MouthCornerR;
                    sideSign = isL.Value ? -1f : 1f;
                    innerToOuterT = 1.0f;
                }
            }
            // --- Lower Lip (smooth parabolic t: 0.0 center -> 0.28 inner -> 0.56 mid -> 0.82 outer) ---
            else if (norm.StartsWith("mouth_bottom_01_c") || norm == "skn_m_mouth")
            {
                role = FaceBoneRole.MouthLowerLip;
                innerToOuterT = 0.0f;
                sideSign = 0f;
            }
            else if (norm.StartsWith("mouth_bottom_01_"))
            {
                bool? isL = DetectSide(norm, b.position, headCenter, refRight);
                role = FaceBoneRole.MouthLowerLip;
                innerToOuterT = 0.28f;
                sideSign = isL.HasValue ? (isL.Value ? -1f : 1f) : 0f;
            }
            else if (norm.StartsWith("mouth_bottom_02_"))
            {
                bool? isL = DetectSide(norm, b.position, headCenter, refRight);
                role = FaceBoneRole.MouthLowerLip;
                innerToOuterT = 0.56f;
                sideSign = isL.HasValue ? (isL.Value ? -1f : 1f) : 0f;
            }
            else if (norm.StartsWith("mouth_bottom_03_"))
            {
                bool? isL = DetectSide(norm, b.position, headCenter, refRight);
                role = FaceBoneRole.MouthLowerLip;
                innerToOuterT = 0.82f;
                sideSign = isL.HasValue ? (isL.Value ? -1f : 1f) : 0f;
            }
            // --- Upper Lip (smooth parabolic t: 0.0 center -> 0.28 inner -> 0.56 mid -> 0.82 outer) ---
            else if (norm.StartsWith("mouth_up_01_c"))
            {
                role = FaceBoneRole.MouthUpperLip;
                innerToOuterT = 0.0f;
                sideSign = 0f;
            }
            else if (norm.StartsWith("mouth_up_01_"))
            {
                bool? isL = DetectSide(norm, b.position, headCenter, refRight);
                role = FaceBoneRole.MouthUpperLip;
                innerToOuterT = 0.28f;
                sideSign = isL.HasValue ? (isL.Value ? -1f : 1f) : 0f;
            }
            else if (norm.StartsWith("mouth_up_02_"))
            {
                bool? isL = DetectSide(norm, b.position, headCenter, refRight);
                role = FaceBoneRole.MouthUpperLip;
                innerToOuterT = 0.56f;
                sideSign = isL.HasValue ? (isL.Value ? -1f : 1f) : 0f;
            }
            else if (norm.StartsWith("mouth_up_03_"))
            {
                bool? isL = DetectSide(norm, b.position, headCenter, refRight);
                role = FaceBoneRole.MouthUpperLip;
                innerToOuterT = 0.82f;
                sideSign = isL.HasValue ? (isL.Value ? -1f : 1f) : 0f;
            }
            // --- Teeth & Inner Mouth ---
            else if (norm == "tooth_bottom")
            {
                role = FaceBoneRole.MouthToothBottom;
            }
            else if (norm == "mouth_in")
            {
                role = FaceBoneRole.MouthInner;
            }
            // --- Cheeks ---
            else if (norm == "cheek_l" || norm == "cheek_r")
            {
                bool isL = norm == "cheek_l";
                role = isL ? FaceBoneRole.CheekL : FaceBoneRole.CheekR;
                sideSign = isL ? -1f : 1f;
            }

            if (!role.HasValue) continue;

            var entry = new FaceBoneEntry
            {
                Bone = b,
                Role = role.Value,
                RestLocalPos = b.localPosition,
                RestLocalRot = b.localRotation,
                LocalRightPerMeter = b.parent.InverseTransformVector(refRight),
                LocalUpPerMeter = b.parent.InverseTransformVector(refUp),
                LocalFwdPerMeter = b.parent.InverseTransformVector(refFwd),
                Weight = weight,
                InnerToOuterT = innerToOuterT,
                SideSign = sideSign,
                IsSubLidBone = isSubLid
            };
            _faceBones.Add(entry);

            switch (role.Value)
            {
                case FaceBoneRole.UpperLidL: upperLidsL.Add(entry); break;
                case FaceBoneRole.UpperLidR: upperLidsR.Add(entry); break;
                case FaceBoneRole.LowerLidL: lowerLidsL.Add(entry); break;
                case FaceBoneRole.LowerLidR: lowerLidsR.Add(entry); break;
                case FaceBoneRole.BrowL: browsL.Add(entry); break;
                case FaceBoneRole.BrowR: browsR.Add(entry); break;
            }
        }

        // Calibrate outlier-filtered horizontal closing line & curved ^_^ happy eye arcs per eye!
        CalibrateEyelidArcs(upperLidsL, lowerLidsL, eyeL, refRight, refUp, refFwd);
        CalibrateEyelidArcs(upperLidsR, lowerLidsR, eyeR, refRight, refUp, refFwd);

        // Calibrate spatial inner-to-outer parameter t in [0..1] for each eyebrow chain (works on any numbering!)
        CalibrateBrowSpan(browsL, headCenter, refRight);
        CalibrateBrowSpan(browsR, headCenter, refRight);
    }

    private void CalibrateEyelidArcs(
        List<FaceBoneEntry> uppers,
        List<FaceBoneEntry> lowers,
        Transform eyeBone,
        Vector3 refRight,
        Vector3 refUp,
        Vector3 refFwd)
    {
        if (uppers.Count == 0 && lowers.Count == 0) return;

        // Establish eyeball reference center (filters out outlier bones placed at upper corners or deep inside the skull,
        // such as Nice Nature's Eye_bottom_01 at the upper corner and Eye_bottom_04 3cm behind the eye!)
        Vector3 eyePos;
        if (eyeBone != null)
        {
            eyePos = eyeBone.position;
        }
        else
        {
            Vector3 sum = Vector3.zero;
            int cnt = 0;
            for (int i = 0; i < uppers.Count; i++) { sum += uppers[i].Bone.position; cnt++; }
            for (int i = 0; i < lowers.Count; i++) { sum += lowers[i].Bone.position; cnt++; }
            eyePos = cnt > 0 ? (sum / cnt) : Vector3.zero;
        }

        float eyeCenterY = Vector3.Dot(eyePos, refUp);
        float eyeCenterZ = Vector3.Dot(eyePos, refFwd);

        // Step 1: Collect strictly valid FRONT lower lids (below eye center & near front surface) first
        // so we know eyeBottomY & blinkLineY before filtering upper lids!
        float lowerYSum = 0f;
        int validLowerCount = 0;
        var validLowerMask = new bool[lowers.Count];
        for (int i = 0; i < lowers.Count; i++)
        {
            Vector3 p = lowers[i].Bone.position;
            float y = Vector3.Dot(p, refUp);
            float z = Vector3.Dot(p, refFwd);
            bool valid = (y < eyeCenterY - 0.002f) && (Mathf.Abs(z - eyeCenterZ) < 0.015f * _faceScale);
            validLowerMask[i] = valid;
            if (valid)
            {
                lowerYSum += y;
                validLowerCount++;
            }
        }

        // Step 2: Count core front Eye_up/Eyelashes bones FIRST so we only activate Eye_sub_* fallback bones
        // on rigs where core Eye_up bones are missing/hidden behind the skull (e.g. Winning Ticket has Eye_up_02/03/13 at z=-0.045;
        // Satono Diamond / Wonder Acute have 10+ front Eye_up bones and use Eye_sub_01 for inner white sclera!).
        float maxAllowedUpperY = eyeCenterY + 0.028f * _faceScale;
        int frontCoreUpperCount = 0;
        for (int i = 0; i < uppers.Count; i++)
        {
            if (uppers[i].IsSubLidBone) continue;
            Vector3 p = uppers[i].Bone.position;
            float y = Vector3.Dot(p, refUp);
            float z = Vector3.Dot(p, refFwd);
            if (Mathf.Abs(z - eyeCenterZ) < 0.018f * _faceScale && y <= maxAllowedUpperY && y > eyeCenterY - 0.004f)
            {
                frontCoreUpperCount++;
            }
        }
        bool allowSubLidFallback = frontCoreUpperCount <= 8;

        float maxUpperY = eyeCenterY + 0.014f * _faceScale;
        float minX = float.MaxValue, maxX = float.MinValue;
        bool hasValidUpper = false;
        var frontUpperMask = new bool[uppers.Count];
        for (int i = 0; i < uppers.Count; i++)
        {
            Vector3 p = uppers[i].Bone.position;
            float y = Vector3.Dot(p, refUp);
            float z = Vector3.Dot(p, refFwd);
            bool isFront = (Mathf.Abs(z - eyeCenterZ) < 0.018f * _faceScale) && (y <= maxAllowedUpperY);
            if (uppers[i].IsSubLidBone)
            {
                isFront = isFront && allowSubLidFallback && (y > eyeCenterY + 0.010f * _faceScale);
            }
            frontUpperMask[i] = isFront;
            if (isFront && y > eyeCenterY - 0.002f)
            {
                if (!hasValidUpper || y > maxUpperY) maxUpperY = y;
                hasValidUpper = true;
                float x = Vector3.Dot(p, refRight);
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
            }
        }

        float eyeBottomY = validLowerCount > 0 ? (lowerYSum / validLowerCount) : (eyeCenterY - 0.013f * _faceScale);
        float eyeHeight = Mathf.Clamp(maxUpperY - eyeBottomY, 0.015f * _faceScale, 0.042f * _faceScale);
        float centerX = hasValidUpper ? ((minX + maxX) * 0.5f) : Vector3.Dot(eyePos, refRight);
        float halfW = hasValidUpper ? Mathf.Max(0.006f, (maxX - minX) * 0.5f) : (0.018f * _faceScale);

        // Shared smooth horizontal seam line where upper and lower eyelids meet cleanly during a blink
        float blinkLineY = eyeBottomY + eyeHeight * 0.22f;

        // Include ALL front upper-lid bones above blinkLineY (including Eye_sub/Eye_double on Winning Ticket
        // and outer curved lids Eye_up_04/05/14 on Rice Shower / Satono Diamond / Special Week!)
        for (int i = 0; i < uppers.Count; i++)
        {
            var u = uppers[i];
            Vector3 p = u.Bone.position;
            float uY = Vector3.Dot(p, refUp);
            if (!frontUpperMask[i] || uY <= blinkLineY + 0.001f)
            {
                u.Weight = 0f;
                u.LidBlinkDeltaLocal = Vector3.zero;
                u.LidHappyDeltaLocal = Vector3.zero;
                continue;
            }

            float uX = Vector3.Dot(p, refRight);
            float normFromCenter = Mathf.Clamp01(Mathf.Abs(uX - centerX) / halfW);
            float arch = 1f - (normFromCenter * normFromCenter); // 1.0 at eye center, 0.0 at corners
            u.Weight = Mathf.Lerp(0.45f, 1.0f, arch);

            // Blink / UpperDroop: strictly vertical drop to unified blinkLineY (zero +Z push so white sclera never pops in front of iris!)
            float blinkDrop = Mathf.Max(0f, uY - blinkLineY) * 1.06f;
            Vector3 blinkWorld = -refUp * blinkDrop;
            u.LidBlinkDeltaLocal = u.Bone.parent.InverseTransformVector(blinkWorld);

            // Happy ^_^ crescent: center meets high (~56% up eye), corners meet low (~18% up eye) -> smooth curved ^ arch!
            float happyLineY = eyeBottomY + eyeHeight * Mathf.Lerp(0.18f, 0.56f, arch);
            float happyDrop = Mathf.Max(0f, uY - happyLineY) * 1.03f;
            Vector3 happyWorld = -refUp * happyDrop;
            u.LidHappyDeltaLocal = u.Bone.parent.InverseTransformVector(happyWorld);
        }

        for (int i = 0; i < lowers.Count; i++)
        {
            var l = lowers[i];
            if (!validLowerMask[i])
            {
                l.Weight = 0f;
                l.LidBlinkDeltaLocal = Vector3.zero;
                l.LidHappyDeltaLocal = Vector3.zero;
                continue;
            }

            Vector3 p = l.Bone.position;
            float lY = Vector3.Dot(p, refUp);
            float lX = Vector3.Dot(p, refRight);
            float normFromCenter = Mathf.Clamp01(Mathf.Abs(lX - centerX) / halfW);
            float arch = 1f - (normFromCenter * normFromCenter);
            l.Weight = Mathf.Lerp(0.35f, 1.0f, arch);

            // Blink: strictly vertical lift to unified blinkLineY (zero +Z push so sclera never Z-fights with iris!)
            float blinkRise = Mathf.Max(0f, blinkLineY - lY) * 1.04f;
            Vector3 blinkWorld = refUp * blinkRise;
            l.LidBlinkDeltaLocal = l.Bone.parent.InverseTransformVector(blinkWorld);

            // Happy ^_^ crescent: rises to meet the arched upper lid cleanly along the exact same happyLineY curve!
            float happyLineY = eyeBottomY + eyeHeight * Mathf.Lerp(0.18f, 0.56f, arch);
            float happyRise = Mathf.Max(0f, happyLineY - lY) * 1.05f;
            Vector3 happyWorld = refUp * happyRise;
            l.LidHappyDeltaLocal = l.Bone.parent.InverseTransformVector(happyWorld);
        }
    }

    private static void CalibrateBrowSpan(List<FaceBoneEntry> brows, Vector3 headCenter, Vector3 refRight)
    {
        if (brows.Count == 0) return;
        if (brows.Count == 1)
        {
            brows[0].InnerToOuterT = 0.5f;
            return;
        }

        float minAbsX = float.MaxValue, maxAbsX = float.MinValue;
        for (int i = 0; i < brows.Count; i++)
        {
            float ax = Mathf.Abs(Vector3.Dot(brows[i].Bone.position - headCenter, refRight));
            if (ax < minAbsX) minAbsX = ax;
            if (ax > maxAbsX) maxAbsX = ax;
        }

        float span = Mathf.Max(0.001f, maxAbsX - minAbsX);
        for (int i = 0; i < brows.Count; i++)
        {
            float ax = Mathf.Abs(Vector3.Dot(brows[i].Bone.position - headCenter, refRight));
            brows[i].InnerToOuterT = Mathf.Clamp01((ax - minAbsX) / span);
        }
    }

    private void DiscoverBlendShapes(GameObject customInstance)
    {
        foreach (var smr in customInstance.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (smr == null || smr.sharedMesh == null || smr.sharedMesh.blendShapeCount <= 0) continue;
            var mesh = smr.sharedMesh;
            int count = mesh.blendShapeCount;
            for (int i = 0; i < count; i++)
            {
                string rawName = mesh.GetBlendShapeName(i);
                if (string.IsNullOrEmpty(rawName)) continue;
                var lower = rawName.ToLowerInvariant();

                BlendShapeChannel? ch = null;
                if (lower == "blink" || lower == "fcl_eye_close" || lower == "eye_close" || lower.Contains("まばたき"))
                    ch = BlendShapeChannel.BlinkAll;
                else if (lower == "blink_l" || lower == "eyeblinkleft" || lower == "fcl_eye_close_l")
                    ch = BlendShapeChannel.BlinkL;
                else if (lower == "blink_r" || lower == "eyeblinkright" || lower == "fcl_eye_close_r")
                    ch = BlendShapeChannel.BlinkR;
                else if (lower == "aa" || lower == "a" || lower == "jawopen" || lower == "mouthopen" || lower == "fcl_mth_a" || lower == "あ")
                    ch = BlendShapeChannel.MouthOpen;
                else if (lower == "joy" || lower == "happy" || lower == "smile" || lower == "fcl_all_joy" || lower == "fcl_mth_joy" || lower.Contains("にっこり"))
                    ch = BlendShapeChannel.Smile;
                else if (lower == "fcl_eye_joy" || lower == "eye_joy" || lower == "笑い")
                    ch = BlendShapeChannel.HappyEyes;
                else if (lower == "sorrow" || lower == "sad" || lower == "fcl_all_sorrow" || lower == "困る")
                    ch = BlendShapeChannel.Sad;
                else if (lower == "angry" || lower == "fcl_all_angry" || lower == "怒り")
                    ch = BlendShapeChannel.Angry;
                else if (lower == "surprised" || lower == "shock" || lower == "fcl_all_surprised" || lower == "驚き")
                    ch = BlendShapeChannel.Surprised;

                if (ch.HasValue)
                {
                    _blendShapes.Add(new BlendShapeBinding
                    {
                        Renderer = smr,
                        Index = i,
                        Channel = ch.Value
                    });
                }
            }
        }
    }

    private static ExpressionWeights GetPresetWeights(ExpressionPreset preset)
    {
        switch (preset)
        {
            case ExpressionPreset.Smile:
                return new ExpressionWeights
                {
                    Smile = 0.85f,
                    MouthWidth = 0.25f,
                    BrowRaiseL = 0.16f,
                    BrowRaiseR = 0.16f
                };
            case ExpressionPreset.Happy:
                return new ExpressionWeights
                {
                    Smile = 0.90f,
                    MouthOpen = 0.62f,
                    MouthWidth = 0.45f,
                    BrowRaiseL = 0.34f,
                    BrowRaiseR = 0.34f
                };
            case ExpressionPreset.Grin:
                return new ExpressionWeights
                {
                    Smile = 1.0f,
                    MouthOpen = 0.80f,
                    MouthWidth = 0.55f,
                    HappyEyes = 1.0f,
                    BrowRaiseL = 0.42f,
                    BrowRaiseR = 0.42f
                };
            case ExpressionPreset.Sad:
                return new ExpressionWeights
                {
                    Smile = -0.85f,
                    BrowRaiseL = -0.05f,
                    BrowRaiseR = -0.05f,
                    BrowTiltL = 1.0f,
                    BrowTiltR = 1.0f
                };
            case ExpressionPreset.Angry:
                return new ExpressionWeights
                {
                    Smile = -0.85f,
                    UpperDroop = 0.14f,
                    BrowRaiseL = -0.22f,
                    BrowRaiseR = -0.22f,
                    BrowTiltL = -1.0f,
                    BrowTiltR = -1.0f
                };
            case ExpressionPreset.Surprised:
                return new ExpressionWeights
                {
                    MouthOpen = 0.72f,
                    MouthWidth = -0.15f,
                    EyeWide = 1.0f,
                    BrowRaiseL = 1.0f,
                    BrowRaiseR = 1.0f
                };
            case ExpressionPreset.Wink:
                return new ExpressionWeights
                {
                    Smile = 0.85f,
                    MouthOpen = 0.35f,
                    MouthWidth = 0.30f,
                    BlinkL = 1.0f,
                    BlinkR = 0.0f,
                    BrowRaiseL = -0.10f,
                    BrowRaiseR = 0.45f
                };
            case ExpressionPreset.Smug:
                return new ExpressionWeights
                {
                    Smile = 0.90f,
                    MouthWidth = 0.25f,
                    UpperDroop = 0.20f,
                    BrowRaiseL = 0.48f,
                    BrowRaiseR = -0.24f,
                    BrowTiltR = -0.50f
                };
            case ExpressionPreset.Sleepy:
                return new ExpressionWeights
                {
                    MouthOpen = 0.14f,
                    MouthWidth = -0.18f,
                    UpperDroop = 0.42f,
                    BrowRaiseL = -0.14f,
                    BrowRaiseR = -0.14f,
                    BrowTiltL = 0.0f,
                    BrowTiltR = 0.0f
                };
            case ExpressionPreset.Neutral:
            default:
                return default(ExpressionWeights);
        }
    }

    private static bool? DetectSide(string normName, Vector3 boneWorldPos, Vector3 headCenter, Vector3 refRight)
    {
        if (normName.EndsWith("_l") || normName.Contains("_l_")) return true;
        if (normName.EndsWith("_r") || normName.Contains("_r_")) return false;
        float sideDot = Vector3.Dot(boneWorldPos - headCenter, refRight);
        if (Mathf.Abs(sideDot) > 0.002f) return sideDot < 0f; // -refRight is character's Left
        return null;
    }

    private static bool IsHelperBone(string name)
    {
        if (string.IsNullOrEmpty(name)) return true;
        var lower = name.ToLowerInvariant();
        return lower.EndsWith("_end") ||
               lower.Contains("_end_") ||
               lower.Contains("handle") ||
               lower.Contains("locator") ||
               lower.Contains("target") ||
               lower.Contains("attach") ||
               lower.Contains("tear");
    }

    private static string StripNumericSuffix(string name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        var s = name.Trim().ToLowerInvariant();
        if (s.EndsWith(".l")) s = s.Substring(0, s.Length - 2) + "_l";
        else if (s.EndsWith(".r")) s = s.Substring(0, s.Length - 2) + "_r";

        var mSide = TrailingSideIndexRegex.Match(s);
        if (mSide.Success) return mSide.Groups[1].Value;

        var mZero = TrailingZeroIndexRegex.Match(s);
        if (mZero.Success)
        {
            var stem = mZero.Groups[1].Value;
            // Don't strip valid numbered face parts like eyebrow_01, eye_up_02, mouth_up_01
            if (stem != "eyebrow" && stem != "eye_up" && stem != "eye_bottom" &&
                stem != "mouth_up" && stem != "mouth_bottom" &&
                !stem.EndsWith("_eyebrow"))
            {
                return stem;
            }
        }
        return s;
    }
}
