using System;
using System.Collections.Generic;
using UnityEngine;

namespace CustomKit.Models;

/// <summary>
/// Lightweight Verlet spring-bone physics simulator for custom player models (hair, skirts, dresses,
/// ribbons, ties, sleeves, capes, tails, ears).
/// Runs in ship-local space while aboard an airship (so ship speed doesn't yank hair backward),
/// reacts to running, turning, jumping, victory poses, and subtle airship breeze, and resolves
/// sphere/capsule body & leg collisions so skirts and hair don't clip through thighs or torso.
/// </summary>
public class SpringBoneSimulator : MonoBehaviour
{
    public enum SpringCategory
    {
        Hair,
        Skirt,
        Cloth,
        Ribbon,
        Tail,
        Ear,
        Bust
    }

    private struct CategoryTuning
    {
        public float Stiffness;
        public float Drag;
        public float Gravity;
        public float WindWeight;
        public float MaxAngleDeg;
        public float MaxCollisionAngleDeg;
        public float NodeRadius;
        public int ColliderMask; // bit 0 = Head, bit 1 = Torso, bit 2 = Hips, bit 3 = Legs
    }

    private const int MaskHead = 1 << 0;
    private const int MaskTorso = 1 << 1;
    private const int MaskHips = 1 << 2;
    private const int MaskLegs = 1 << 3;

    private struct BodyCollider
    {
        public Transform BoneA;
        public Transform BoneB; // null = sphere at BoneA + LocalOffsetA
        public Vector3 LocalOffsetA;
        public float Radius;
        public int LayerBit;
        public Transform MotionRefBone;
        public Vector3 RestDirInRef;
        public bool ExpandOnMove;
    }

    private class SpringNode
    {
        public Transform Bone;
        public Transform AnchorBone; // Nearest humanoid ancestor (Hips/Head/Chest) so outward direction rotates with poses!
        public Quaternion InitialLocalRotation;
        public Vector3 LocalTipOffset;
        public SpringCategory Category;
        public CategoryTuning Tuning;
        public float PhaseOffset;

        // Per-collider rest-pose minimum distances (strictly <= rest distance so idle never jitters or balloons)
        public float[] RestMinDistTip;
        public float[] RestMinDistMid;

        // Outward direction from body centerline in AnchorBone local space
        public Vector3 RestOutwardInAnchor;

        // True for upper skirt bones that have a child skirt bone below them (enables smooth waist-level lift over raised thighs)
        public bool HasSkirtChild;

        public Vector3 PrevTipSim;
        public Vector3 CurrTipSim;
        public bool Initialized;
    }

    private PlayerGraphics _playerGraphics;
    private Transform _customRoot;
    private bool _drivenByRetargeter;

    private readonly List<SpringNode> _nodes = new List<SpringNode>();
    private readonly List<BodyCollider> _colliders = new List<BodyCollider>();

    private Transform _lastSimSpace;
    private Vector3 _lastRootPosSim;
    private bool _hasLastRootPos;
    private bool _wasEnabled = true;

    public int SimulatedBoneCount => _nodes.Count;

    public int Initialize(
        PlayerGraphics playerGraphics,
        GameObject customInstance,
        Dictionary<string, Transform> matchedHumanoidBones,
        HashSet<Transform> humanoidBoneSet,
        bool drivenByRetargeter)
    {
        _playerGraphics = playerGraphics;
        _customRoot = customInstance != null ? customInstance.transform : null;
        _drivenByRetargeter = drivenByRetargeter;
        _nodes.Clear();
        _colliders.Clear();
        _lastSimSpace = null;
        _hasLastRootPos = false;

        if (_customRoot == null) return 0;

        // Collect bones referenced by SkinnedMeshRenderers so we only simulate deform bones that move mesh vertices
        var skinnedBones = new HashSet<Transform>();
        foreach (var smr in customInstance.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (smr == null || smr.bones == null) continue;
            for (int i = 0; i < smr.bones.Length; i++)
            {
                if (smr.bones[i] != null) skinnedBones.Add(smr.bones[i]);
            }
        }

        // Build virtual body/leg colliders from the custom model's retargeted humanoid bones
        BuildBodyColliders(matchedHumanoidBones);

        // Discover physics chains in strict parent-before-child order
        var visited = new HashSet<Transform>();
        DiscoverChainsRecursive(_customRoot, humanoidBoneSet, skinnedBones, visited, activeChainCategory: null, nearestHumanoid: _customRoot);

        // Calibrate per-node rest clearance & outward push direction against the bind-pose colliders
        CalibrateNodeCollidersInRestPose(matchedHumanoidBones);

        if (_nodes.Count > 0)
        {
            CustomKit.LogDebug($"SpringBoneSimulator initialized on '{_customRoot.name}': {_nodes.Count} spring bone(s), {_colliders.Count} body collider(s).");
        }

        return _nodes.Count;
    }

    private void LateUpdate()
    {
        // When paired with SkeletonRetargeter, SkeletonRetargeter calls StepSimulation() right after updating humanoid bones.
        if (!_drivenByRetargeter)
        {
            StepSimulation(Time.deltaTime);
        }
    }

    public void StepSimulation(float deltaTime)
    {
        if (_nodes.Count == 0 || _customRoot == null) return;

        bool enabledNow = CustomKit.EnableSpringPhysics == null || CustomKit.EnableSpringPhysics.Value;
        float intensity = CustomKit.PhysicsIntensity != null ? Mathf.Clamp(CustomKit.PhysicsIntensity.Value, 0f, 2f) : 1f;

        if (!enabledNow || intensity <= 0.001f)
        {
            if (_wasEnabled)
            {
                ResetToRestPose();
                _wasEnabled = false;
            }
            return;
        }
        _wasEnabled = true;

        // Skip simulation if invisible / first-person hidden
        if (_playerGraphics != null && _playerGraphics.firstPerson &&
            (CustomKit.HideLocalModelInFirstPerson == null || CustomKit.HideLocalModelInFirstPerson.Value))
        {
            return;
        }

        float dt = Mathf.Clamp(deltaTime, 0.001f, 0.033f);
        float dtScale = dt * 60f; // Normalize stiffness/drag tuning to 60 fps baseline

        // Use the player's current airship as simulation space when aboard a ship so ship velocity doesn't stretch hair
        Transform simSpace = null;
        Vector3 shipBreezeWorld = Vector3.zero;
        if (_playerGraphics != null && _playerGraphics.Player != null && _playerGraphics.Player.CurrentShip != null)
        {
            var ship = _playerGraphics.Player.CurrentShip;
            simSpace = ship.transform;
            // Subtle backward airship breeze relative to ship heading
            shipBreezeWorld = -ship.transform.forward * 0.45f;
        }

        Vector3 rootPosSim = WorldToSim(simSpace, _customRoot.position);
        bool forceReset = (simSpace != _lastSimSpace) ||
                          !_hasLastRootPos ||
                          Vector3.SqrMagnitude(rootPosSim - _lastRootPosSim) > 2.25f; // > 1.5m teleport/respawn

        _lastSimSpace = simSpace;
        _lastRootPosSim = rootPosSim;
        _hasLastRootPos = true;

        // Precompute collider endpoints and smooth leg-motion expansion in simSpace once per frame
        int colCount = _colliders.Count;
        var colA = new Vector3[colCount];
        var colB = new Vector3[colCount];
        var colIsCapsule = new bool[colCount];
        var colExpand = new float[colCount];
        for (int c = 0; c < colCount; c++)
        {
            var col = _colliders[c];
            if (col.BoneA == null) continue;
            colA[c] = WorldToSim(simSpace, col.BoneA.TransformPoint(col.LocalOffsetA));
            if (col.BoneB != null)
            {
                colB[c] = WorldToSim(simSpace, col.BoneB.position);
                colIsCapsule[c] = true;

                if (col.ExpandOnMove && col.MotionRefBone != null && col.RestDirInRef.sqrMagnitude > 1e-5f)
                {
                    Vector3 curDirInRef = col.MotionRefBone.InverseTransformDirection(col.BoneB.position - col.BoneA.position);
                    if (curDirInRef.sqrMagnitude > 1e-6f)
                    {
                        float angleDeg = Vector3.Angle(col.RestDirInRef, curDirInRef.normalized);
                        colExpand[c] = Mathf.Clamp01((angleDeg - 2f) / 12f);
                    }
                }
            }
        }

        Vector3 gravitySim = DirWorldToSim(simSpace, Vector3.down);
        float time = Time.time;

        // Integrate every spring bone top-down (parent-before-child)
        for (int i = 0; i < _nodes.Count; i++)
        {
            var node = _nodes[i];
            var bone = node.Bone;
            if (bone == null) continue;

            // Start from exact rest local rotation (parent already has its updated rotation this frame)
            bone.localRotation = node.InitialLocalRotation;

            Vector3 rootWorld = bone.position;
            Vector3 restTipWorld = bone.TransformPoint(node.LocalTipOffset);
            float boneLength = Vector3.Distance(rootWorld, restTipWorld);
            if (boneLength < 0.0005f) continue;

            Vector3 boneRootSim = WorldToSim(simSpace, rootWorld);
            Vector3 restTipSim = WorldToSim(simSpace, restTipWorld);

            if (forceReset || !node.Initialized)
            {
                node.PrevTipSim = restTipSim;
                node.CurrTipSim = restTipSim;
                node.Initialized = true;
                continue;
            }

            var tuning = node.Tuning;
            // Higher intensity (> 1) loosens drag slightly for livelier sway; lower intensity (0..1) directly blends amplitude below.
            float liveliness = Mathf.Clamp(intensity, 0.5f, 2f);
            float effectiveStiffness = Mathf.Clamp(tuning.Stiffness / Mathf.Lerp(1.15f, 0.72f, (liveliness - 0.5f) / 1.5f), 0.03f, 0.45f);
            float effectiveDrag = Mathf.Clamp(tuning.Drag * Mathf.Lerp(1.15f, 0.72f, (liveliness - 0.5f) / 1.5f), 0.30f, 0.90f);

            // Critically-damped Verlet inertia (smooth silk-like settle instead of rubbery oscillation)
            Vector3 velocity = (node.CurrTipSim - node.PrevTipSim) * Mathf.Pow(1f - effectiveDrag, dtScale);

            // Clamp velocity per frame so sudden turns or animation snaps don't launch chains
            float maxStepSpeed = boneLength * 0.45f;
            if (velocity.sqrMagnitude > maxStepSpeed * maxStepSpeed)
            {
                velocity = velocity.normalized * maxStepSpeed;
            }

            // Subtle zero-mean ambient sway indoors + gentle backward breeze only while aboard an airship
            float swayWave = Mathf.Sin(time * 1.8f + node.PhaseOffset) * 0.65f +
                             Mathf.Sin(time * 3.1f + node.PhaseOffset * 1.7f) * 0.35f;
            Vector3 ambientWorld = (_customRoot.right * (swayWave * 0.08f)) + (_customRoot.forward * (swayWave * 0.04f));
            Vector3 windWorld = shipBreezeWorld + ambientWorld;
            Vector3 windSim = DirWorldToSim(simSpace, windWorld) * (tuning.WindWeight * intensity);

            // Gentle gravity + wind acceleration (rest pose already hangs downward, so gravity is subtle)
            Vector3 externalForce = (gravitySim * (tuning.Gravity * Mathf.Min(intensity, 1.5f)) + windSim) * (dt * dt);

            // Spring restoring displacement toward restTipSim
            Vector3 springPull = (restTipSim - node.CurrTipSim) * Mathf.Clamp01(effectiveStiffness * dtScale);

            Vector3 nextTipSim = node.CurrTipSim + velocity + springPull + externalForce;

            // Enforce constant bone length
            Vector3 dirSim = nextTipSim - boneRootSim;
            if (dirSim.sqrMagnitude < 1e-10f) dirSim = restTipSim - boneRootSim;
            Vector3 restDirSim = (restTipSim - boneRootSim).normalized;
            Vector3 swayDirSim = dirSim.normalized;

            // Step 1: Clamp inertial/wind sway angle BEFORE collision so colliders are never undone by the sway clamp
            float maxSwayAngle = tuning.MaxAngleDeg * Mathf.Clamp(intensity, 0.25f, 1.5f);
            float swayAngle = Vector3.Angle(restDirSim, swayDirSim);
            if (swayAngle > maxSwayAngle && swayAngle > 0.001f)
            {
                swayDirSim = Vector3.Slerp(restDirSim, swayDirSim, maxSwayAngle / swayAngle).normalized;
            }

            // Step 2: Scale inertial/wind sway amplitude linearly for intensity in [0..1] BEFORE collision
            // (so low intensity gives gentle sway while collision push-out still runs at full strength!)
            if (intensity < 1f)
            {
                swayDirSim = Vector3.Slerp(restDirSim, swayDirSim, intensity).normalized;
            }

            nextTipSim = boneRootSim + swayDirSim * boneLength;

            // Step 3: Exact non-overshooting, 2-iteration collision resolution (mid-segment t=0.55 and tip t=1.0)
            // using the node's rotating humanoid AnchorBone for outward reference so turning poses never invert or jitter!
            bool collided = false;
            if (tuning.ColliderMask != 0 && colCount > 0)
            {
                Transform anchor = node.AnchorBone != null ? node.AnchorBone : _customRoot;
                Vector3 outwardSim = DirWorldToSim(simSpace, anchor.TransformDirection(node.RestOutwardInAnchor));
                if (outwardSim.sqrMagnitude > 1e-6f) outwardSim.Normalize();

                for (int iter = 0; iter < 2; iter++)
                {
                    bool iterHit = false;
                    for (int c = 0; c < colCount; c++)
                    {
                        var col = _colliders[c];
                        if (col.BoneA == null || (tuning.ColliderMask & col.LayerBit) == 0) continue;

                        float fullMinDist = col.Radius + tuning.NodeRadius;
                        float minDistMid = (node.RestMinDistMid != null && c < node.RestMinDistMid.Length)
                            ? Mathf.Lerp(node.RestMinDistMid[c], fullMinDist, colExpand[c])
                            : fullMinDist;
                        float minDistTip = (node.RestMinDistTip != null && c < node.RestMinDistTip.Length)
                            ? Mathf.Lerp(node.RestMinDistTip[c], fullMinDist, colExpand[c])
                            : fullMinDist;

                        bool isSkirtVsLeg = (node.Category == SpringCategory.Skirt && col.LayerBit == MaskLegs);

                        // Sample A: mid-segment projected cleanly onto sphere of radius boneLength (zero overshoot / zero jitter)
                        Vector3 segDir = (nextTipSim - boneRootSim).normalized;
                        Vector3 midSim = boneRootSim + segDir * (boneLength * 0.55f);
                        if (ResolvePointAgainstCollider(midSim, colA[c], colB[c], colIsCapsule[c], minDistMid, outwardSim, isSkirtVsLeg, out Vector3 midPush))
                        {
                            Vector3 resolvedMidDir = (midSim + midPush) - boneRootSim;
                            if (resolvedMidDir.sqrMagnitude > 1e-10f)
                            {
                                nextTipSim = boneRootSim + resolvedMidDir.normalized * boneLength;
                            }
                            iterHit = true;
                        }

                        // Sample B: bone tip projected cleanly onto sphere of radius boneLength
                        if (ResolvePointAgainstCollider(nextTipSim, colA[c], colB[c], colIsCapsule[c], minDistTip, outwardSim, isSkirtVsLeg, out Vector3 tipPush))
                        {
                            Vector3 resolvedTipDir = (nextTipSim + tipPush) - boneRootSim;
                            if (resolvedTipDir.sqrMagnitude > 1e-10f)
                            {
                                nextTipSim = boneRootSim + resolvedTipDir.normalized * boneLength;
                            }
                            iterHit = true;
                        }

                        // Sample C: Look-ahead leg clearance on upper Skirt bones so a raised thigh smoothly lifts
                        // the whole skirt panel from the waist instead of creasing at mid-thigh!
                        if (node.HasSkirtChild && col.LayerBit == MaskLegs && colExpand[c] > 0.05f)
                        {
                            Vector3 lookDir = (nextTipSim - boneRootSim).normalized;
                            Vector3 lookAheadSim = boneRootSim + lookDir * (boneLength * 1.65f);
                            float lookMinDist = minDistTip * 0.96f;
                            if (ResolvePointAgainstCollider(lookAheadSim, colA[c], colB[c], colIsCapsule[c], lookMinDist, outwardSim, true, out Vector3 lookPush))
                            {
                                Vector3 resolvedLookDir = (lookAheadSim + lookPush) - boneRootSim;
                                if (resolvedLookDir.sqrMagnitude > 1e-10f)
                                {
                                    nextTipSim = boneRootSim + resolvedLookDir.normalized * boneLength;
                                }
                                iterHit = true;
                            }
                        }
                    }

                    if (iterHit)
                    {
                        collided = true;
                    }
                    else
                    {
                        break;
                    }
                }
            }

            // Step 4: Generous anatomical safety cap AFTER collision so raised knees can always push narrow skirts clear
            Vector3 finalDirSim = (nextTipSim - boneRootSim).normalized;
            float maxFinalAngle = collided ? tuning.MaxCollisionAngleDeg : maxSwayAngle;
            float finalAngle = Vector3.Angle(restDirSim, finalDirSim);
            if (finalAngle > maxFinalAngle && finalAngle > 0.001f)
            {
                finalDirSim = Vector3.Slerp(restDirSim, finalDirSim, maxFinalAngle / finalAngle).normalized;
                nextTipSim = boneRootSim + finalDirSim * boneLength;
            }

            // On collision contact, kill residual oscillation velocity so skirts/hair glide smoothly over thighs without chattering
            node.PrevTipSim = collided ? Vector3.Lerp(node.CurrTipSim, nextTipSim, 0.92f) : node.CurrTipSim;
            node.CurrTipSim = nextTipSim;

            // Rotate bone directly from rest direction to resolved simulated tip direction
            Vector3 restDirWorld = (restTipWorld - rootWorld).normalized;
            Vector3 nextDirWorld = (SimToWorld(simSpace, nextTipSim) - rootWorld).normalized;
            if (restDirWorld.sqrMagnitude > 1e-6f && nextDirWorld.sqrMagnitude > 1e-6f)
            {
                Quaternion deltaRot = Quaternion.FromToRotation(restDirWorld, nextDirWorld);
                bone.rotation = deltaRot * bone.rotation;
            }
        }
    }

    public void ResetToRestPose()
    {
        for (int i = 0; i < _nodes.Count; i++)
        {
            var node = _nodes[i];
            if (node.Bone != null)
            {
                node.Bone.localRotation = node.InitialLocalRotation;
            }
            node.Initialized = false;
        }
    }

    private void DiscoverChainsRecursive(
        Transform current,
        HashSet<Transform> humanoidBoneSet,
        HashSet<Transform> skinnedBones,
        HashSet<Transform> visited,
        SpringCategory? activeChainCategory,
        Transform nearestHumanoid)
    {
        if (current == null || !visited.Add(current)) return;

        bool isHumanoid = humanoidBoneSet != null && humanoidBoneSet.Contains(current);
        bool isHelper = IsNonSimHelperBone(current.name);
        Transform nextHumanoid = isHumanoid ? current : nearestHumanoid;

        SpringCategory? thisCategory = null;
        if (!isHumanoid && !isHelper)
        {
            if (activeChainCategory.HasValue)
            {
                // Continue active spring chain down to child deform bones
                if (skinnedBones.Count == 0 || skinnedBones.Contains(current))
                {
                    thisCategory = activeChainCategory.Value;
                }
            }
            else if (skinnedBones.Count == 0 || skinnedBones.Contains(current))
            {
                thisCategory = ClassifySpringRootBone(current.name);
            }
        }

        if (thisCategory.HasValue)
        {
            Vector3 localTip = ComputeLocalTipOffset(current);
            if (localTip.sqrMagnitude > 1e-8f)
            {
                var cat = thisCategory.Value;
                _nodes.Add(new SpringNode
                {
                    Bone = current,
                    AnchorBone = nearestHumanoid ?? _customRoot,
                    InitialLocalRotation = current.localRotation,
                    LocalTipOffset = localTip,
                    Category = cat,
                    Tuning = GetTuning(cat),
                    PhaseOffset = (current.name.GetHashCode() & 0x3FF) * 0.013f,
                    Initialized = false
                });
            }
        }

        for (int i = 0; i < current.childCount; i++)
        {
            DiscoverChainsRecursive(
                current.GetChild(i),
                humanoidBoneSet,
                skinnedBones,
                visited,
                thisCategory ?? (isHumanoid ? (SpringCategory?)null : activeChainCategory),
                nextHumanoid);
        }
    }

    private static Vector3 ComputeLocalTipOffset(Transform bone)
    {
        // Prefer average local position of non-helper children (gives exact segment vector down the chain)
        Vector3 sum = Vector3.zero;
        int count = 0;
        for (int i = 0; i < bone.childCount; i++)
        {
            var ch = bone.GetChild(i);
            if (IsNonSimHelperBone(ch.name)) continue;
            if (ch.localPosition.sqrMagnitude > 1e-8f)
            {
                sum += ch.localPosition;
                count++;
            }
        }

        // Fall back to helper/end/handle child (e.g. Uma Musume leaf bones have *_Handle or *_end right at their tip!)
        if (count == 0)
        {
            for (int i = 0; i < bone.childCount; i++)
            {
                var ch = bone.GetChild(i);
                if (ch.localPosition.sqrMagnitude > 1e-8f)
                {
                    sum += ch.localPosition;
                    count++;
                }
            }
        }

        if (count > 0)
        {
            return sum / count;
        }

        // True leaf bone: continue slightly along the parent-to-bone vector, or down by ~7cm in world scale
        if (bone.parent != null && bone.localPosition.sqrMagnitude > 1e-8f)
        {
            return bone.localPosition.normalized * Mathf.Clamp(bone.localPosition.magnitude * 0.7f, 0.02f, 0.15f);
        }

        float scale = Mathf.Max(0.001f, bone.lossyScale.y);
        return bone.InverseTransformVector(Vector3.down * 0.07f / scale);
    }

    private void BuildBodyColliders(Dictionary<string, Transform> matched)
    {
        if (matched == null) return;

        // Estimate character scale relative to standard 1.6m rig so collider radii fit both short & tall characters
        float charScale = 1f;
        if (matched.TryGetValue("Head", out var headT) && matched.TryGetValue("Hips", out var hipsT) && headT != null && hipsT != null)
        {
            float torsoLen = Vector3.Distance(headT.position, hipsT.position);
            if (torsoLen > 0.2f && torsoLen < 1.5f)
            {
                charScale = Mathf.Clamp(torsoLen / 0.62f, 0.55f, 1.4f);
            }
        }

        // Head + sleek Neck colliders (prevent hair clipping through skull without pushing front cheek locks forward)
        if (matched.TryGetValue("Head", out var head) && head != null)
        {
            _colliders.Add(new BodyCollider
            {
                BoneA = head,
                BoneB = null,
                LocalOffsetA = head.InverseTransformVector(Vector3.up * (0.075f * charScale)),
                Radius = 0.098f * charScale,
                LayerBit = MaskHead
            });
        }
        if (matched.TryGetValue("Neck", out var neck) && neck != null)
        {
            _colliders.Add(new BodyCollider
            {
                BoneA = neck,
                BoneB = null,
                LocalOffsetA = Vector3.zero,
                Radius = 0.048f * charScale,
                LayerBit = MaskHead
            });
        }

        // Hips + Pelvis bridge collider (prevents narrow skirts from collapsing inward between hips/thighs)
        if (matched.TryGetValue("Hips", out var hips) && hips != null)
        {
            _colliders.Add(new BodyCollider
            {
                BoneA = hips,
                BoneB = null,
                LocalOffsetA = Vector3.zero,
                Radius = 0.112f * charScale,
                LayerBit = MaskHips
            });
        }
        AddCapsuleCollider(matched, "leftUpLeg", "rightUpLeg", 0.096f * charScale, MaskHips);

        // Slim anatomically accurate Torso & Upper Chest capsules so long back hair drapes naturally along the back
        // without floating out behind the character or getting shoved across the face
        Transform spine = null;
        matched.TryGetValue("Spine", out spine);
        Transform chest = null;
        if (!matched.TryGetValue("Spine5", out chest))
        {
            if (!matched.TryGetValue("Spine2", out chest)) matched.TryGetValue("Spine1", out chest);
        }
        if (spine != null && chest != null)
        {
            _colliders.Add(new BodyCollider
            {
                BoneA = spine,
                BoneB = chest,
                Radius = 0.095f * charScale,
                LayerBit = MaskTorso
            });
        }
        else if (chest != null)
        {
            _colliders.Add(new BodyCollider
            {
                BoneA = chest,
                BoneB = null,
                Radius = 0.098f * charScale,
                LayerBit = MaskTorso
            });
        }
        if (chest != null && neck != null)
        {
            _colliders.Add(new BodyCollider
            {
                BoneA = chest,
                BoneB = neck,
                Radius = 0.072f * charScale,
                LayerBit = MaskTorso
            });
        }

        // Thigh, Shin & Foot capsules: expand smoothly up to full chord-safe radius when legs move away from idle stance
        Transform hipsRef = hips != null ? hips : _customRoot;
        AddCapsuleCollider(matched, "leftUpLeg", "leftLeg", 0.132f * charScale, MaskLegs, hipsRef, expandOnMove: true);
        AddCapsuleCollider(matched, "rightUpLeg", "rightLeg", 0.132f * charScale, MaskLegs, hipsRef, expandOnMove: true);
        AddCapsuleCollider(matched, "leftLeg", "leftFoot", 0.090f * charScale, MaskLegs, hipsRef, expandOnMove: true);
        AddCapsuleCollider(matched, "rightLeg", "rightFoot", 0.090f * charScale, MaskLegs, hipsRef, expandOnMove: true);
        AddCapsuleCollider(matched, "leftFoot", "leftToeBase", 0.060f * charScale, MaskLegs, hipsRef, expandOnMove: true);
        AddCapsuleCollider(matched, "rightFoot", "rightToeBase", 0.060f * charScale, MaskLegs, hipsRef, expandOnMove: true);
    }

    private void CalibrateNodeCollidersInRestPose(Dictionary<string, Transform> matched)
    {
        if (_customRoot == null || _nodes.Count == 0) return;

        int colCount = _colliders.Count;
        var colAWorld = new Vector3[colCount];
        var colBWorld = new Vector3[colCount];
        var colIsCapsule = new bool[colCount];
        for (int c = 0; c < colCount; c++)
        {
            var col = _colliders[c];
            if (col.BoneA == null) continue;
            colAWorld[c] = col.BoneA.TransformPoint(col.LocalOffsetA);
            if (col.BoneB != null)
            {
                colBWorld[c] = col.BoneB.position;
                colIsCapsule[c] = true;
            }
        }

        // Track which skirt bones have child skirt bones beneath them for smooth waist-level lift over raised thighs
        var skirtBoneSet = new HashSet<Transform>();
        for (int i = 0; i < _nodes.Count; i++)
        {
            if (_nodes[i].Category == SpringCategory.Skirt && _nodes[i].Bone != null)
            {
                skirtBoneSet.Add(_nodes[i].Bone);
            }
        }

        Transform headBone = null;
        Transform leftLegBone = null;
        Transform rightLegBone = null;
        if (matched != null)
        {
            matched.TryGetValue("Head", out headBone);
            matched.TryGetValue("leftLeg", out leftLegBone);
            matched.TryGetValue("rightLeg", out rightLegBone);
        }

        // Use PlayerRig / parent frame for true upright forward & up (since _customRoot may be Y-rotated 180 deg)
        Transform refFrame = (_playerGraphics != null && _playerGraphics.playerRig != null)
            ? _playerGraphics.playerRig.transform
            : (_customRoot.parent != null ? _customRoot.parent : _customRoot);
        Vector3 upWorld = refFrame.up;
        Vector3 fwdWorld = refFrame.forward;

        for (int i = 0; i < _nodes.Count; i++)
        {
            var node = _nodes[i];
            if (node.Bone == null) continue;

            // Mark upper skirt bones that have at least one simulated child skirt bone
            if (node.Category == SpringCategory.Skirt)
            {
                for (int ch = 0; ch < node.Bone.childCount; ch++)
                {
                    if (skirtBoneSet.Contains(node.Bone.GetChild(ch)))
                    {
                        node.HasSkirtChild = true;
                        break;
                    }
                }
            }

            Transform anchor = node.AnchorBone != null ? node.AnchorBone : _customRoot;
            Vector3 rootW = node.Bone.position;
            Vector3 tipW = node.Bone.TransformPoint(node.LocalTipOffset);
            Vector3 midW = Vector3.Lerp(rootW, tipW, 0.55f);

            // Front-of-face hair / bangs / cheek locks (resting in front of the Head centerline):
            // Keep them strictly colliding with Head only (never shoved forward across the face by chest/neck colliders!)
            if (node.Category == SpringCategory.Hair && headBone != null && node.AnchorBone == headBone)
            {
                float fwdOffset = Vector3.Dot(tipW - headBone.position, fwdWorld);
                if (fwdOffset > 0.01f)
                {
                    var t = node.Tuning;
                    t.ColliderMask = MaskHead;
                    t.MaxAngleDeg = 18f;
                    t.MaxCollisionAngleDeg = 26f;
                    t.WindWeight = 0.20f;
                    node.Tuning = t;
                }
            }
            // Lower-leg pant cuffs / shin cloth anchored directly to the shin: keep crisp so shin skin doesn't poke through
            else if (node.Category == SpringCategory.Cloth &&
                     (node.AnchorBone == leftLegBone || node.AnchorBone == rightLegBone))
            {
                var t = node.Tuning;
                t.Stiffness = 0.24f;
                t.Drag = 0.76f;
                t.MaxAngleDeg = 16f;
                t.WindWeight = 0.15f;
                t.NodeRadius = 0.034f;
                node.Tuning = t;
            }

            // Compute horizontal outward direction from AnchorBone (Hips/Head/Chest) centerline in AnchorBone local space!
            // That way turning 180 degrees during a victory pose rotates the outward direction right along with the hips/head.
            Vector3 radialWorld = tipW - anchor.position;
            radialWorld -= Vector3.Dot(radialWorld, upWorld) * upWorld;
            if (radialWorld.sqrMagnitude < 1e-5f)
            {
                radialWorld = rootW - anchor.position;
                radialWorld -= Vector3.Dot(radialWorld, upWorld) * upWorld;
            }
            Vector3 outwardWorld = radialWorld.sqrMagnitude > 1e-5f ? radialWorld.normalized : -fwdWorld;
            Vector3 outwardInAnchor = anchor.InverseTransformDirection(outwardWorld);
            node.RestOutwardInAnchor = outwardInAnchor.sqrMagnitude > 1e-5f ? outwardInAnchor.normalized : Vector3.back;

            // Calibrate separate rest distances for midpoint & tip, strictly <= actual rest distance
            // so idle standing has ZERO collision jitter or ballooning, while moving legs smoothly expand up to fullMinDist!
            if (colCount > 0 && node.Tuning.ColliderMask != 0)
            {
                node.RestMinDistTip = new float[colCount];
                node.RestMinDistMid = new float[colCount];
                for (int c = 0; c < colCount; c++)
                {
                    var col = _colliders[c];
                    float fullMinDist = col.Radius + node.Tuning.NodeRadius;
                    if (col.BoneA == null || (node.Tuning.ColliderMask & col.LayerBit) == 0)
                    {
                        node.RestMinDistTip[c] = fullMinDist;
                        node.RestMinDistMid[c] = fullMinDist;
                        continue;
                    }

                    Vector3 closestTip = colIsCapsule[c] ? ClosestPointOnSegment(colAWorld[c], colBWorld[c], tipW) : colAWorld[c];
                    Vector3 closestMid = colIsCapsule[c] ? ClosestPointOnSegment(colAWorld[c], colBWorld[c], midW) : colAWorld[c];
                    float restTipDist = Vector3.Distance(tipW, closestTip);
                    float restMidDist = Vector3.Distance(midW, closestMid);

                    float shrink = (col.LayerBit == MaskLegs) ? 0.998f : 0.99f;
                    node.RestMinDistTip[c] = Mathf.Min(fullMinDist, restTipDist * shrink);
                    node.RestMinDistMid[c] = Mathf.Min(fullMinDist, restMidDist * shrink);
                }
            }
        }
    }

    private static bool ResolvePointAgainstCollider(
        Vector3 pointSim,
        Vector3 colA,
        Vector3 colB,
        bool isCapsule,
        float minDist,
        Vector3 outwardSim,
        bool keepOnExteriorHemisphere,
        out Vector3 pushOut)
    {
        if (minDist <= 1e-5f)
        {
            pushOut = Vector3.zero;
            return false;
        }

        Vector3 closest = isCapsule ? ClosestPointOnSegment(colA, colB, pointSim) : colA;
        Vector3 diff = pointSim - closest;
        float sqrDist = diff.sqrMagnitude;
        if (sqrDist >= minDist * minDist)
        {
            pushOut = Vector3.zero;
            return false;
        }

        float dist = Mathf.Sqrt(sqrDist);
        Vector3 radialDir = dist > 1e-5f ? (diff / dist) : outwardSim;
        if (radialDir.sqrMagnitude < 1e-6f) radialDir = Vector3.up;

        // For Skirt panels colliding with Legs: enforce a smooth, C1-continuous exterior hemisphere push
        // using exact ray-sphere exit distance (t = -b + sqrt(b^2 - c)) so there is ZERO boundary jump or jitter
        // while front skirt bones always lift FORWARD over a raised thigh instead of parting sideways!
        if (keepOnExteriorHemisphere && outwardSim.sqrMagnitude > 1e-6f)
        {
            float dotOut = Vector3.Dot(radialDir, outwardSim);
            Vector3 tangent = radialDir - dotOut * outwardSim;
            float alongOut = Mathf.Max(0.45f, dotOut);
            Vector3 extDir = (outwardSim * alongOut + tangent * 0.55f);
            if (extDir.sqrMagnitude > 1e-6f)
            {
                extDir.Normalize();
                float b = Vector3.Dot(diff, extDir);
                float c = sqrDist - (minDist * minDist); // strictly < 0
                float needed = -b + Mathf.Sqrt(Mathf.Max(0f, b * b - c));
                if (needed > 1e-5f)
                {
                    pushOut = extDir * needed;
                    return true;
                }
            }
            pushOut = Vector3.zero;
            return false;
        }

        // Smooth C1 blend toward outwardSim only when deeply penetrating near the capsule centerline (< 40% of minDist).
        // Avoids discontinuous direction flips so sliding along a collider never jitters!
        Vector3 pushDir = radialDir;
        if (outwardSim.sqrMagnitude > 1e-6f && dist < minDist * 0.40f)
        {
            float t = Mathf.Clamp01(dist / (minDist * 0.40f));
            Vector3 blended = Vector3.Lerp(outwardSim, radialDir, t);
            if (blended.sqrMagnitude > 1e-6f) pushDir = blended.normalized;
        }

        pushOut = pushDir * (minDist - dist);
        return true;
    }

    private void AddCapsuleCollider(
        Dictionary<string, Transform> matched,
        string nameA,
        string nameB,
        float radius,
        int layerBit,
        Transform motionRefBone = null,
        bool expandOnMove = false)
    {
        if (matched.TryGetValue(nameA, out var a) && matched.TryGetValue(nameB, out var b) && a != null && b != null)
        {
            Vector3 restDirInRef = Vector3.zero;
            if (expandOnMove && motionRefBone != null)
            {
                Vector3 dir = motionRefBone.InverseTransformDirection(b.position - a.position);
                if (dir.sqrMagnitude > 1e-6f) restDirInRef = dir.normalized;
            }
            _colliders.Add(new BodyCollider
            {
                BoneA = a,
                BoneB = b,
                Radius = radius,
                LayerBit = layerBit,
                MotionRefBone = motionRefBone,
                RestDirInRef = restDirInRef,
                ExpandOnMove = expandOnMove
            });
        }
    }

    private static bool IsNonSimHelperBone(string name)
    {
        if (string.IsNullOrEmpty(name)) return true;
        var lower = name.ToLowerInvariant();
        return lower.Contains("handle") ||
               lower.Contains("_ik") ||
               lower.Contains("ik_") ||
               lower.Contains("pole") ||
               lower.Contains("target") ||
               lower.Contains("offset") ||
               lower.Contains("attach") ||
               lower.Contains("locator") ||
               lower.Contains("_ctrl") ||
               lower.Contains("ctrl_") ||
               lower.Contains("_end");
    }

    private static SpringCategory? ClassifySpringRootBone(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        var lower = name.ToLowerInvariant();

        // Check specific keywords first
        if (lower.Contains("skirt") || lower.Contains("dress") || lower.Contains("hakama") || lower.Contains("apron"))
            return SpringCategory.Skirt;

        if (lower.Contains("hair") || lower.Contains("ponytail") || lower.Contains("twintail") ||
            lower.Contains("bang") || lower.Contains("ahoge") || lower.Contains("braid") ||
            lower.Contains("fringe") || lower.Contains("mane") || lower.Contains("plume"))
            return SpringCategory.Hair;

        if (lower.Contains("mantle") || lower.Contains("cape") || lower.Contains("cloak") ||
            lower.Contains("coat") || lower.Contains("sleeve") || lower.Contains("scarf") ||
            lower.Contains("shawl") || lower.Contains("frill"))
            return SpringCategory.Cloth;

        if (lower.Contains("ribbon") || lower.Contains("tai0") || lower.Contains("_tie") || lower.Contains("tie_") ||
            lower.Contains("tassel") || lower.Contains("pendant") || lower.Contains("cord") ||
            (lower.StartsWith("sp_") && lower.Contains("acc")))
            return SpringCategory.Ribbon;

        if (lower.Contains("tail"))
            return SpringCategory.Tail;

        if (lower.Contains("ear") && (lower.StartsWith("sp_") || lower.Contains("ear_0") || lower.Contains("ear0")))
            return SpringCategory.Ear;

        if (lower.Contains("bust") || lower.Contains("breast"))
            return SpringCategory.Bust;

        // Generic Uma Musume / SpringBone prefix catch-all
        if (lower.StartsWith("sp_"))
            return SpringCategory.Cloth;

        return null;
    }

    private static CategoryTuning GetTuning(SpringCategory category)
    {
        // Critically-damped parameters (Drag >= ~2*sqrt(Stiffness)) so hair/skirts flow smoothly without rubbery bouncing
        switch (category)
        {
            case SpringCategory.Hair:
                return new CategoryTuning
                {
                    Stiffness = 0.11f,
                    Drag = 0.62f,
                    Gravity = 0.75f,
                    WindWeight = 0.55f,
                    MaxAngleDeg = 42f,
                    MaxCollisionAngleDeg = 68f,
                    NodeRadius = 0.018f,
                    ColliderMask = MaskHead | MaskTorso
                };
            case SpringCategory.Skirt:
                return new CategoryTuning
                {
                    Stiffness = 0.16f,
                    Drag = 0.70f,
                    Gravity = 0.90f,
                    WindWeight = 0.30f,
                    MaxAngleDeg = 38f,
                    MaxCollisionAngleDeg = 82f,
                    NodeRadius = 0.040f,
                    ColliderMask = MaskHips | MaskLegs | MaskTorso
                };
            case SpringCategory.Cloth:
                return new CategoryTuning
                {
                    Stiffness = 0.16f,
                    Drag = 0.68f,
                    Gravity = 0.80f,
                    WindWeight = 0.40f,
                    MaxAngleDeg = 36f,
                    MaxCollisionAngleDeg = 78f,
                    NodeRadius = 0.030f,
                    ColliderMask = MaskTorso | MaskHips | MaskLegs
                };
            case SpringCategory.Ribbon:
                return new CategoryTuning
                {
                    Stiffness = 0.10f,
                    Drag = 0.58f,
                    Gravity = 0.70f,
                    WindWeight = 0.65f,
                    MaxAngleDeg = 46f,
                    MaxCollisionAngleDeg = 68f,
                    NodeRadius = 0.016f,
                    ColliderMask = MaskHead | MaskTorso
                };
            case SpringCategory.Tail:
                return new CategoryTuning
                {
                    Stiffness = 0.13f,
                    Drag = 0.60f,
                    Gravity = 0.65f,
                    WindWeight = 0.45f,
                    MaxAngleDeg = 34f,
                    MaxCollisionAngleDeg = 68f,
                    NodeRadius = 0.032f,
                    ColliderMask = MaskHips | MaskLegs
                };
            case SpringCategory.Ear:
                return new CategoryTuning
                {
                    Stiffness = 0.20f,
                    Drag = 0.74f,
                    Gravity = 0.15f,
                    WindWeight = 0.20f,
                    MaxAngleDeg = 14f,
                    MaxCollisionAngleDeg = 20f,
                    NodeRadius = 0.014f,
                    ColliderMask = 0
                };
            case SpringCategory.Bust:
                return new CategoryTuning
                {
                    Stiffness = 0.26f,
                    Drag = 0.82f,
                    Gravity = 0.10f,
                    WindWeight = 0.0f,
                    MaxAngleDeg = 6f,
                    MaxCollisionAngleDeg = 10f,
                    NodeRadius = 0.018f,
                    ColliderMask = 0
                };
            default:
                return new CategoryTuning
                {
                    Stiffness = 0.14f,
                    Drag = 0.66f,
                    Gravity = 0.75f,
                    WindWeight = 0.40f,
                    MaxAngleDeg = 38f,
                    MaxCollisionAngleDeg = 72f,
                    NodeRadius = 0.026f,
                    ColliderMask = MaskTorso
                };
        }
    }

    private static Vector3 WorldToSim(Transform simSpace, Vector3 worldPos)
    {
        return simSpace != null ? simSpace.InverseTransformPoint(worldPos) : worldPos;
    }

    private static Vector3 SimToWorld(Transform simSpace, Vector3 simPos)
    {
        return simSpace != null ? simSpace.TransformPoint(simPos) : simPos;
    }

    private static Vector3 DirWorldToSim(Transform simSpace, Vector3 worldDir)
    {
        return simSpace != null ? simSpace.InverseTransformDirection(worldDir) : worldDir;
    }

    private static Vector3 ClosestPointOnSegment(Vector3 a, Vector3 b, Vector3 p)
    {
        Vector3 ab = b - a;
        float lenSqr = ab.sqrMagnitude;
        if (lenSqr < 1e-8f) return a;
        float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / lenSqr);
        return a + ab * t;
    }
}
