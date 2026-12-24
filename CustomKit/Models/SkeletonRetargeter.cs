using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace CustomKit.Models;

/// <summary>
/// Retargets live animations from Guns of Icarus's PlayerRig skeleton onto any humanoid custom skeleton
/// (GLB or AssetBundle) using bind-pose delta-rotation transfer in rig space.
/// Preserves the custom model's exact proportions, bindposes, and non-humanoid secondary bones (hair/cloth/tails).
/// </summary>
public class SkeletonRetargeter : MonoBehaviour
{
    private struct BoneMapping
    {
        public string GoiBoneName;
        public Transform GoiBone;
        public Transform CustomBone;
        public Quaternion GoiBindRotationInRig;
        public Quaternion CustomBindRotationInRig;
        public bool IsHips;
    }

    // Maps each GoI PlayerRig bone name to common aliases across Mixamo, Blender/Rigify, Unity Humanoid,
    // Unreal Mannequin, VRM/VRoid, Biped (3ds Max), MMD/Japanese RPG rigs, and FFXIV/XIV-style bone names.
    private static readonly Dictionary<string, string[]> GoiBoneAliases = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["Hips"] = new[]
        {
            "hips", "hip", "pelvis", "root_hips", "bip01_pelvis", "bip001_pelvis", "j_kosi", "c_hips", "j_bip_c_hips", "cog", "center"
        },
        ["Spine"] = new[]
        {
            "waist", "spine", "spine0", "spine_0", "spine_01", "spine1", "bip01_spine", "bip001_spine", "j_sebo_a", "j_bip_c_spine", "abdomen", "lowerback"
        },
        ["Spine1"] = new[]
        {
            "spine", "spine1", "spine_1", "spine_02", "bip01_spine1", "bip001_spine1", "j_sebo_b", "torso"
        },
        ["Spine2"] = new[]
        {
            "spine2", "spine_2", "spine_03", "bip01_spine2", "bip001_spine2", "j_sebo_c", "chest1"
        },
        ["Spine3"] = new[] { "spine3", "spine_3", "spine_04", "bip01_spine3" },
        ["Spine4"] = new[] { "spine4", "spine_4", "spine_05" },
        ["Spine5"] = new[] { "spine5", "spine_5", "chest", "upperchest", "upper_chest", "j_bip_c_upperchest", "j_bip_c_chest" },
        ["Neck"] = new[]
        {
            "neck", "neck1", "neck_01", "bip01_neck", "bip001_neck", "j_kubi", "j_bip_c_neck"
        },
        ["Head"] = new[]
        {
            "head", "head1", "bip01_head", "bip001_head", "j_kao", "j_bip_c_head"
        },

        // Left Leg
        ["leftUpLeg"] = new[]
        {
            "leftupleg", "upleg_l", "l_upleg", "thigh_l", "l_thigh", "leftthigh", "left_thigh", "upperleg_l", "upper_leg_l",
            "leftupperleg", "bip01_l_thigh", "bip001_l_thigh", "j_asi_a_l", "j_bip_l_upperleg", "leg_upper_l", "thighl"
        },
        ["leftLeg"] = new[]
        {
            "leftleg", "leg_l", "l_leg", "calf_l", "l_calf", "shin_l", "l_shin", "leftshin", "leftcalf", "lowerleg_l", "lower_leg_l",
            "leftlowerleg", "knee_l", "bip01_l_calf", "bip001_l_calf", "j_asi_c_l", "j_asi_b_l", "j_bip_l_lowerleg", "leg_lower_l", "calfl"
        },
        ["leftFoot"] = new[]
        {
            "leftfoot", "foot_l", "l_foot", "ankle_l", "bip01_l_foot", "bip001_l_foot", "j_asi_d_l", "j_bip_l_foot", "footl"
        },
        ["leftToeBase"] = new[]
        {
            "lefttoebase", "toe_l", "toes_l", "l_toe", "ball_l", "lefttoe", "bip01_l_toe0", "bip001_l_toe0", "j_asi_e_l", "j_bip_l_toebase", "toel"
        },

        // Right Leg
        ["rightUpLeg"] = new[]
        {
            "rightupleg", "upleg_r", "r_upleg", "thigh_r", "r_thigh", "rightthigh", "right_thigh", "upperleg_r", "upper_leg_r",
            "rightupperleg", "bip01_r_thigh", "bip001_r_thigh", "j_asi_a_r", "j_bip_r_upperleg", "leg_upper_r", "thighr"
        },
        ["rightLeg"] = new[]
        {
            "rightleg", "leg_r", "r_leg", "calf_r", "r_calf", "shin_r", "r_shin", "rightshin", "rightcalf", "lowerleg_r", "lower_leg_r",
            "rightlowerleg", "knee_r", "bip01_r_calf", "bip001_r_calf", "j_asi_c_r", "j_asi_b_r", "j_bip_r_lowerleg", "leg_lower_r", "calfr"
        },
        ["rightFoot"] = new[]
        {
            "rightfoot", "foot_r", "r_foot", "ankle_r", "bip01_r_foot", "bip001_r_foot", "j_asi_d_r", "j_bip_r_foot", "footr"
        },
        ["rightToeBase"] = new[]
        {
            "righttoebase", "toe_r", "toes_r", "r_toe", "ball_r", "righttoe", "bip01_r_toe0", "bip001_r_toe0", "j_asi_e_r", "j_bip_r_toebase", "toer"
        },

        // Left Arm
        ["leftShoulder"] = new[]
        {
            "leftshoulder", "shoulder_l", "l_shoulder", "clavicle_l", "l_clavicle", "leftclavicle", "collar_l",
            "bip01_l_clavicle", "bip001_l_clavicle", "j_sako_l", "j_bip_l_shoulder", "claviclel"
        },
        ["leftArm"] = new[]
        {
            "leftarm", "arm_l", "l_arm", "upperarm_l", "upper_arm_l", "l_upperarm", "leftupperarm", "left_upper_arm",
            "bip01_l_upperarm", "bip001_l_upperarm", "j_ude_a_l", "j_bip_l_upperarm", "arm_upper_l", "upperarml"
        },
        ["leftForeArm"] = new[]
        {
            "leftforearm", "forearm_l", "l_forearm", "lowerarm_l", "lower_arm_l", "l_lowerarm", "leftlowerarm", "elbow_l",
            "bip01_l_forearm", "bip001_l_forearm", "j_ude_b_l", "j_bip_l_lowerarm", "arm_lower_l", "lowerarml"
        },
        ["leftHand"] = new[]
        {
            "lefthand", "hand_l", "l_hand", "wrist_l", "bip01_l_hand", "bip001_l_hand", "j_te_l", "j_bip_l_hand", "handl"
        },

        // Right Arm
        ["rightShoulder"] = new[]
        {
            "rightshoulder", "shoulder_r", "r_shoulder", "clavicle_r", "r_clavicle", "rightclavicle", "collar_r",
            "bip01_r_clavicle", "bip001_r_clavicle", "j_sako_r", "j_bip_r_shoulder", "clavicler"
        },
        ["rightArm"] = new[]
        {
            "rightarm", "arm_r", "r_arm", "upperarm_r", "upper_arm_r", "r_upperarm", "rightupperarm", "right_upper_arm",
            "bip01_r_upperarm", "bip001_r_upperarm", "j_ude_a_r", "j_bip_r_upperarm", "arm_upper_r", "upperarmr"
        },
        ["rightForeArm"] = new[]
        {
            "rightforearm", "forearm_r", "r_forearm", "lowerarm_r", "lower_arm_r", "r_lowerarm", "rightlowerarm", "elbow_r",
            "bip01_r_forearm", "bip001_r_forearm", "j_ude_b_r", "j_bip_r_lowerarm", "arm_lower_r", "lowerarmr"
        },
        ["rightHand"] = new[]
        {
            "righthand", "hand_r", "r_hand", "wrist_r", "bip01_r_hand", "bip001_r_hand", "j_te_r", "j_bip_r_hand", "handr"
        },

        // Fingers (Left)
        ["leftHandThumb1"] = new[] { "lefthandthumb1", "thumb_01_l", "thumb1_l", "j_oya_a_l", "j_bip_l_thumb1", "bip01_l_finger0" },
        ["leftHandThumb2"] = new[] { "lefthandthumb2", "thumb_02_l", "thumb2_l", "j_oya_b_l", "j_bip_l_thumb2", "bip01_l_finger01" },
        ["leftHandThumb3"] = new[] { "lefthandthumb3", "thumb_03_l", "thumb3_l", "j_bip_l_thumb3", "bip01_l_finger02" },
        ["leftHandIndex1"] = new[] { "lefthandindex1", "index_01_l", "index1_l", "j_hito_a_l", "j_bip_l_index1", "bip01_l_finger1" },
        ["leftHandIndex2"] = new[] { "lefthandindex2", "index_02_l", "index2_l", "j_hito_b_l", "j_bip_l_index2", "bip01_l_finger11" },
        ["leftHandIndex3"] = new[] { "lefthandindex3", "index_03_l", "index3_l", "j_bip_l_index3", "bip01_l_finger12" },
        ["leftHandMiddle1"] = new[] { "lefthandmiddle1", "middle_01_l", "middle1_l", "j_naka_a_l", "j_bip_l_middle1", "bip01_l_finger2" },
        ["leftHandMiddle2"] = new[] { "lefthandmiddle2", "middle_02_l", "middle2_l", "j_naka_b_l", "j_bip_l_middle2", "bip01_l_finger21" },
        ["leftHandMiddle3"] = new[] { "lefthandmiddle3", "middle_03_l", "middle3_l", "j_bip_l_middle3", "bip01_l_finger22" },
        ["leftHandRing1"] = new[] { "lefthandring1", "ring_01_l", "ring1_l", "j_kusu_a_l", "j_bip_l_ring1", "bip01_l_finger3" },
        ["leftHandRing2"] = new[] { "lefthandring2", "ring_02_l", "ring2_l", "j_kusu_b_l", "j_bip_l_ring2", "bip01_l_finger31" },
        ["leftHandRing3"] = new[] { "lefthandring3", "ring_03_l", "ring3_l", "j_bip_l_ring3", "bip01_l_finger32" },
        ["leftHandPinky1"] = new[] { "lefthandpinky1", "pinky_01_l", "pinky1_l", "little_01_l", "j_ko_a_l", "j_bip_l_little1", "bip01_l_finger4" },
        ["leftHandPinky2"] = new[] { "lefthandpinky2", "pinky_02_l", "pinky2_l", "little_02_l", "j_ko_b_l", "j_bip_l_little2", "bip01_l_finger41" },
        ["leftHandPinky3"] = new[] { "lefthandpinky3", "pinky_03_l", "pinky3_l", "little_03_l", "j_bip_l_little3", "bip01_l_finger42" },

        // Fingers (Right)
        ["rightHandThumb1"] = new[] { "righthandthumb1", "thumb_01_r", "thumb1_r", "j_oya_a_r", "j_bip_r_thumb1", "bip01_r_finger0" },
        ["rightHandThumb2"] = new[] { "righthandthumb2", "thumb_02_r", "thumb2_r", "j_oya_b_r", "j_bip_r_thumb2", "bip01_r_finger01" },
        ["rightHandThumb3"] = new[] { "righthandthumb3", "thumb_03_r", "thumb3_r", "j_bip_r_thumb3", "bip01_r_finger02" },
        ["rightHandIndex1"] = new[] { "righthandindex1", "index_01_r", "index1_r", "j_hito_a_r", "j_bip_r_index1", "bip01_r_finger1" },
        ["rightHandIndex2"] = new[] { "righthandindex2", "index_02_r", "index2_r", "j_hito_b_r", "j_bip_r_index2", "bip01_r_finger11" },
        ["rightHandIndex3"] = new[] { "righthandindex3", "index_03_r", "index3_r", "j_bip_r_index3", "bip01_r_finger12" },
        ["rightHandMiddle1"] = new[] { "righthandmiddle1", "middle_01_r", "middle1_r", "j_naka_a_r", "j_bip_r_middle1", "bip01_r_finger2" },
        ["rightHandMiddle2"] = new[] { "righthandmiddle2", "middle_02_r", "middle2_r", "j_naka_b_r", "j_bip_r_middle2", "bip01_r_finger21" },
        ["rightHandMiddle3"] = new[] { "righthandmiddle3", "middle_03_r", "middle3_r", "j_bip_r_middle3", "bip01_r_finger22" },
        ["rightHandRing1"] = new[] { "righthandring1", "ring_01_r", "ring1_r", "j_kusu_a_r", "j_bip_r_ring1", "bip01_r_finger3" },
        ["rightHandRing2"] = new[] { "righthandring2", "ring_02_r", "ring2_r", "j_kusu_b_r", "j_bip_r_ring2", "bip01_r_finger31" },
        ["rightHandRing3"] = new[] { "righthandring3", "ring_03_r", "ring3_r", "j_bip_r_ring3", "bip01_r_finger32" },
        ["rightHandPinky1"] = new[] { "righthandpinky1", "pinky_01_r", "pinky1_r", "little_01_r", "j_ko_a_r", "j_bip_r_little1", "bip01_r_finger4" },
        ["rightHandPinky2"] = new[] { "righthandpinky2", "pinky_02_r", "pinky2_r", "little_02_r", "j_ko_b_r", "j_bip_r_little2", "bip01_r_finger41" },
        ["rightHandPinky3"] = new[] { "righthandpinky3", "pinky_03_r", "pinky3_r", "little_03_r", "j_bip_r_little3", "bip01_r_finger42" }
    };

    // Process parents strictly before children so world-space rotation updates flow top-down
    private static readonly string[] RetargetOrder =
    {
        "Hips",
        "Spine", "Spine1", "Spine2", "Spine3", "Spine4", "Spine5",
        "Neck", "Head",
        "leftShoulder", "leftArm", "leftForeArm", "leftHand",
        "leftHandThumb1", "leftHandThumb2", "leftHandThumb3",
        "leftHandIndex1", "leftHandIndex2", "leftHandIndex3",
        "leftHandMiddle1", "leftHandMiddle2", "leftHandMiddle3",
        "leftHandRing1", "leftHandRing2", "leftHandRing3",
        "leftHandPinky1", "leftHandPinky2", "leftHandPinky3",
        "rightShoulder", "rightArm", "rightForeArm", "rightHand",
        "rightHandThumb1", "rightHandThumb2", "rightHandThumb3",
        "rightHandIndex1", "rightHandIndex2", "rightHandIndex3",
        "rightHandMiddle1", "rightHandMiddle2", "rightHandMiddle3",
        "rightHandRing1", "rightHandRing2", "rightHandRing3",
        "rightHandPinky1", "rightHandPinky2", "rightHandPinky3",
        "leftUpLeg", "leftLeg", "leftFoot", "leftToeBase",
        "rightUpLeg", "rightLeg", "rightFoot", "rightToeBase"
    };

    private PlayerRig _playerRig;
    private PlayerGraphics _playerGraphics;
    private Transform _goiRefTransform;
    private Transform _customRoot;
    private readonly List<BoneMapping> _mappings = new List<BoneMapping>();

    private Transform _goiHips;
    private Transform _customHips;
    private Vector3 _goiHipsBindPosInRig;
    private Vector3 _customHipsBindPosInGoiRef;
    private float _hipsHeightScale = 1f;

    // Keeps GoI's instantiated tool model (equipmentPrefab) anchored to the custom model's right hand
    // WITHOUT modifying PlayerEquipment (equipmentTransform) so GoI's layered/additive tool swing animations never drift!
    public static bool DebugToolLogging { get; set; } = false;
    private float _nextToolDebugLogTime;
    private Transform _goiRightHand;
    private Transform _customRightHand;
    private Transform _goiEquipmentTransform;
    private Vector3 _lastSaneEqLocalOffset = Vector3.zero;

    // Limb parent -> child pairs used to automatically align A-pose <-> T-pose rest angles
    private static readonly KeyValuePair<string, string>[] LimbAlignmentPairs =
    {
        new KeyValuePair<string, string>("leftArm", "leftForeArm"),
        new KeyValuePair<string, string>("leftForeArm", "leftHand"),
        new KeyValuePair<string, string>("rightArm", "rightForeArm"),
        new KeyValuePair<string, string>("rightForeArm", "rightHand"),
        new KeyValuePair<string, string>("leftUpLeg", "leftLeg"),
        new KeyValuePair<string, string>("leftLeg", "leftFoot"),
        new KeyValuePair<string, string>("rightUpLeg", "rightLeg"),
        new KeyValuePair<string, string>("rightLeg", "rightFoot")
    };

    public int MappedBoneCount => _mappings.Count;
    public bool UsedBindPoses { get; private set; }
    public float CustomHeadBindHeight { get; private set; } = -1f;
    public float GoiHeadBindHeight { get; private set; } = 1.62f;

    public bool Initialize(PlayerRig playerRig, GameObject customInstance, ModelTransformConfig config)
    {
        RestoreEquipmentOffset();

        _playerRig = playerRig;
        _playerGraphics = playerRig != null ? playerRig.GetComponentInParent<PlayerGraphics>() : null;
        _customRoot = customInstance != null ? customInstance.transform : null;
        _mappings.Clear();
        UsedBindPoses = false;
        _goiRightHand = null;
        _customRightHand = null;
        _goiEquipmentTransform = null;
        _lastSaneEqLocalOffset = Vector3.zero;

        if (_playerRig == null || _customRoot == null) return false;

        var customBoneMapOverrides = config?.BoneMap;

        // Always use _playerRig.transform as our upright rig reference frame (NOT body.transform,
        // which may carry an exporter axis rotation).
        _goiRefTransform = _playerRig.transform;

        var goiBonesByName = new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);
        var goiBindPosInRig = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        var goiBindRotInRig = new Dictionary<string, Quaternion>(StringComparer.OrdinalIgnoreCase);

        CollectAllTransforms(_playerRig.transform, goiBonesByName);
        if (_playerRig.body != null &&
            _playerRig.body.bones != null &&
            _playerRig.body.sharedMesh != null &&
            _playerRig.body.sharedMesh.bindposes != null &&
            _playerRig.body.sharedMesh.bindposes.Length > 0)
        {
            var bodyBones = _playerRig.body.bones;
            var bindposes = _playerRig.body.sharedMesh.bindposes;
            int n = Math.Min(bodyBones.Length, bindposes.Length);

            var rawBindPos = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
            var rawBindRot = new Dictionary<string, Quaternion>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < n; i++)
            {
                var b = bodyBones[i];
                if (b == null) continue;
                goiBonesByName[b.name] = b;

                var bindInMesh = bindposes[i].inverse;
                rawBindPos[b.name] = new Vector3(bindInMesh.m03, bindInMesh.m13, bindInMesh.m23);
                rawBindRot[b.name] = ExtractRotation(bindInMesh);
            }

            // Compute exact axis correction from bindpose mesh space into upright _playerRig.transform space!
            // Always aligns to GoI's fixed upright forward (+Z) and up (+Y) — never depends on live animations/victory poses.
            Quaternion bindToRigRot = ComputeBindSpaceToRigRotation(rawBindPos);
            Vector3 bindOriginOffset = Vector3.zero;
            if (rawBindPos.TryGetValue("leftFoot", out var lf) && rawBindPos.TryGetValue("rightFoot", out var rf))
            {
                var midFoot = (bindToRigRot * lf + bindToRigRot * rf) * 0.5f;
                bindOriginOffset = new Vector3(midFoot.x, midFoot.y - 0.08f, midFoot.z);
            }

            foreach (var kv in rawBindPos)
            {
                goiBindPosInRig[kv.Key] = (bindToRigRot * kv.Value) - bindOriginOffset;
            }
            foreach (var kv in rawBindRot)
            {
                goiBindRotInRig[kv.Key] = bindToRigRot * kv.Value;
            }
            UsedBindPoses = true;
        }

        // Collect all candidate bone transforms from the custom model (preferring bones referenced by SkinnedMeshRenderers)
        var customBonesList = new List<Transform>();
        var customBonesSet = new HashSet<Transform>();
        foreach (var smr in customInstance.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (smr.bones == null) continue;
            for (int i = 0; i < smr.bones.Length; i++)
            {
                var b = smr.bones[i];
                if (b != null && customBonesSet.Add(b))
                {
                    customBonesList.Add(b);
                }
            }
        }
        if (customBonesList.Count == 0)
        {
            return false;
        }

        var customByName = new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);
        var customByNormalized = new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in customBonesList)
        {
            if (!customByName.ContainsKey(b.name)) customByName[b.name] = b;
            if (IsHelperOrControlBone(b.name)) continue;
            var norm = NormalizeBoneName(b.name);
            if (!customByNormalized.ContainsKey(norm)) customByNormalized[norm] = b;
        }

        // Match GoI bones -> custom bones (avoid binding two GoI bones to the same custom bone)
        var usedCustomBones = new HashSet<Transform>();
        var matchedPairs = new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < RetargetOrder.Length; i++)
        {
            var goiName = RetargetOrder[i];
            Transform goiBone;
            if (!goiBonesByName.TryGetValue(goiName, out goiBone) || goiBone == null) continue;

            Transform customBone = FindMatchingCustomBone(
                goiName,
                customBoneMapOverrides,
                customByName,
                customByNormalized,
                customBonesList,
                usedCustomBones);

            if (customBone != null)
            {
                usedCustomBones.Add(customBone);
                matchedPairs[goiName] = customBone;
            }
        }

        if (matchedPairs.Count < 4)
        {
            CustomKit.LogWarning($"SkeletonRetargeter only matched {matchedPairs.Count} bone(s); leaving model un-retargeted. Run '/customkit dumpbones' to inspect custom bone names.");
            return false;
        }

        // Auto-detect 180-degree forward facing mismatch using left/right hip vectors in bind pose
        DetectAndApplyFacingCorrection(matchedPairs, goiBindPosInRig);

        // Record GoI and custom Head heights (without stretching!) so portrait close-up camera can aim at this character's head
        RecordHeadHeights(matchedPairs, goiBindPosInRig);

        // Only stretch to match GoI head height if model.json explicitly requested autoScale: true
        if (config != null && config.AutoScaleSpecified && config.AutoScale)
        {
            AlignHeadHeightToGoiRig(matchedPairs, goiBindPosInRig);
            RecordHeadHeights(matchedPairs, goiBindPosInRig);
        }

        // Compute A-pose <-> T-pose limb rest alignment rotations in _goiRefTransform space
        var limbAlignments = ComputeLimbRestAlignments(matchedPairs, goiBindPosInRig);

        // Capture bind-pose rotations in _goiRefTransform space AFTER facing & scale alignment
        var invGoiRefRot = Quaternion.Inverse(_goiRefTransform.rotation);
        for (int i = 0; i < RetargetOrder.Length; i++)
        {
            var goiName = RetargetOrder[i];
            Transform customBone;
            if (!matchedPairs.TryGetValue(goiName, out customBone)) continue;
            Transform goiBone = goiBonesByName[goiName];

            Quaternion goiBindRot;
            if (!goiBindRotInRig.TryGetValue(goiName, out goiBindRot))
            {
                goiBindRot = invGoiRefRot * goiBone.rotation;
            }

            Quaternion customBindRot = invGoiRefRot * customBone.rotation;
            if (limbAlignments.TryGetValue(goiName, out var alignRot))
            {
                customBindRot = alignRot * customBindRot;
            }

            var mapping = new BoneMapping
            {
                GoiBoneName = goiName,
                GoiBone = goiBone,
                CustomBone = customBone,
                GoiBindRotationInRig = goiBindRot,
                CustomBindRotationInRig = customBindRot,
                IsHips = string.Equals(goiName, "Hips", StringComparison.OrdinalIgnoreCase)
            };
            _mappings.Add(mapping);

            if (mapping.IsHips)
            {
                _goiHips = goiBone;
                _customHips = customBone;
                if (!goiBindPosInRig.TryGetValue(goiName, out _goiHipsBindPosInRig))
                {
                    _goiHipsBindPosInRig = _goiRefTransform.InverseTransformPoint(goiBone.position);
                }
                _customHipsBindPosInGoiRef = _goiRefTransform.InverseTransformPoint(customBone.position);
                if (Mathf.Abs(_goiHipsBindPosInRig.y) > 0.05f && Mathf.Abs(_customHipsBindPosInGoiRef.y) > 0.05f)
                {
                    _hipsHeightScale = Mathf.Clamp(_customHipsBindPosInGoiRef.y / _goiHipsBindPosInRig.y, 0.25f, 4f);
                }
            }
        }

        // Capture GoI's held equipment attach point (child of rightHand) so we can offset its instantiated equipmentPrefab child
        if (goiBonesByName.TryGetValue("rightHand", out _goiRightHand) &&
            matchedPairs.TryGetValue("rightHand", out _customRightHand))
        {
            if (_playerRig.animationLogic != null && _playerRig.animationLogic.equipmentTransform != null)
            {
                _goiEquipmentTransform = _playerRig.animationLogic.equipmentTransform;
            }
            else if (_goiRightHand != null)
            {
                _goiEquipmentTransform = _goiRightHand.Find("PlayerEquipment");
            }
        }

        CustomKit.Log($"SkeletonRetargeter initialized: mapped {_mappings.Count} humanoid bone(s) onto '{_customRoot.name}' (usedBindPoses={UsedBindPoses}).");
        return _mappings.Count >= 4;
    }

    public void RestoreEquipmentOffset()
    {
        if (_playerRig != null && _playerRig.animationLogic != null && _playerRig.animationLogic.equipmentPrefab != null)
        {
            _playerRig.animationLogic.equipmentPrefab.transform.localPosition = Vector3.zero;
        }
    }

    private void OnDestroy()
    {
        RestoreEquipmentOffset();
    }

    /// <summary>
    /// Computes the exact rotation from GoI's mesh bindpose coordinate frame to upright _playerRig.transform space
    /// (+Z forward, +Y up, +X right). Completely independent of any live animation or victory pose!
    /// </summary>
    private Quaternion ComputeBindSpaceToRigRotation(Dictionary<string, Vector3> rawBindPos)
    {
        if (!rawBindPos.TryGetValue("Hips", out var bindHips) ||
            !rawBindPos.TryGetValue("Head", out var bindHead) ||
            !rawBindPos.TryGetValue("leftUpLeg", out var bindL) ||
            !rawBindPos.TryGetValue("rightUpLeg", out var bindR))
        {
            return Quaternion.identity;
        }

        var bindUp = (bindHead - bindHips).normalized;
        var bindRight = (bindR - bindL).normalized;
        var bindForward = Vector3.Cross(bindRight, bindUp);
        if (bindForward.sqrMagnitude < 1e-5f) return Quaternion.identity;
        bindForward.Normalize();
        var bindUpOrtho = Vector3.Cross(bindForward, bindRight).normalized;
        var qBindFrame = Quaternion.LookRotation(bindForward, bindUpOrtho);

        // In GoI's PlayerRig.transform local space, forward is always +Z and up is always +Y
        var correction = Quaternion.Inverse(qBindFrame);
        CustomKit.Log($"GoI bindpose frame correction: bindUp={bindUp}, bindForward={bindForward}, euler={correction.eulerAngles}.");
        return correction;
    }

    private void RecordHeadHeights(
        Dictionary<string, Transform> matchedPairs,
        Dictionary<string, Vector3> goiBindPosInRig)
    {
        GoiHeadBindHeight = 1.62f;
        if (goiBindPosInRig.TryGetValue("Head", out var goiHeadBind) &&
            goiHeadBind.y >= 1.0f && goiHeadBind.y <= 2.3f)
        {
            GoiHeadBindHeight = goiHeadBind.y;
        }

        if (matchedPairs.TryGetValue("Head", out var customHead) && customHead != null)
        {
            float h = _goiRefTransform.InverseTransformPoint(customHead.position).y;
            if (h > 0.1f)
            {
                CustomHeadBindHeight = h;
                CustomKit.Log($"Recorded standing Head height: custom={CustomHeadBindHeight:0.00}m vs GoI={GoiHeadBindHeight:0.00}m.");
            }
        }
    }

    private void AlignHeadHeightToGoiRig(
        Dictionary<string, Transform> matchedPairs,
        Dictionary<string, Vector3> goiBindPosInRig)
    {
        if (!matchedPairs.TryGetValue("Head", out var customHead)) return;

        // Always use GoI's bindpose Head height (never live animated position, which may be crouching during a victory pose)
        float goiHeadY = 1.62f;
        if (goiBindPosInRig.TryGetValue("Head", out var goiHeadBind) &&
            goiHeadBind.y >= 1.0f && goiHeadBind.y <= 2.3f)
        {
            goiHeadY = goiHeadBind.y;
        }

        float customHeadY = _goiRefTransform.InverseTransformPoint(customHead.position).y;
        if (customHeadY < 0.01f) return;

        float scaleAdjust = goiHeadY / customHeadY;
        if (scaleAdjust < 0.96f || scaleAdjust > 1.04f)
        {
            scaleAdjust = Mathf.Clamp(scaleAdjust, 0.2f, 5f);
            _customRoot.localScale = _customRoot.localScale * scaleAdjust;
            CustomKit.Log($"Aligned custom Head height from {customHeadY:0.00}m to GoI Head height {goiHeadY:0.00}m (scaleAdjust={scaleAdjust:0.000}).");
        }
    }

    private Dictionary<string, Quaternion> ComputeLimbRestAlignments(
        Dictionary<string, Transform> matchedPairs,
        Dictionary<string, Vector3> goiBindPosInRig)
    {
        var result = new Dictionary<string, Quaternion>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < LimbAlignmentPairs.Length; i++)
        {
            var parentName = LimbAlignmentPairs[i].Key;
            var childName = LimbAlignmentPairs[i].Value;

            if (!matchedPairs.TryGetValue(parentName, out var customParent) ||
                !matchedPairs.TryGetValue(childName, out var customChild))
            {
                continue;
            }

            if (!goiBindPosInRig.TryGetValue(parentName, out var goiP) ||
                !goiBindPosInRig.TryGetValue(childName, out var goiC))
            {
                continue;
            }

            var goiDir = goiC - goiP;
            var customP = _goiRefTransform.InverseTransformPoint(customParent.position);
            var customC = _goiRefTransform.InverseTransformPoint(customChild.position);
            var customDir = customC - customP;

            if (goiDir.sqrMagnitude < 1e-5f || customDir.sqrMagnitude < 1e-5f) continue;

            goiDir.Normalize();
            customDir.Normalize();
            float angle = Vector3.Angle(customDir, goiDir);
            if (angle >= 5f && angle <= 75f)
            {
                result[parentName] = Quaternion.FromToRotation(customDir, goiDir);
                CustomKit.Log($"Aligned rest pose for '{parentName}' by {angle:0.0}° (A-pose/T-pose correction).");
            }
        }

        return result;
    }

    private void DetectAndApplyFacingCorrection(
        Dictionary<string, Transform> matchedPairs,
        Dictionary<string, Vector3> goiBindPosInRig)
    {
        if (!matchedPairs.TryGetValue("leftUpLeg", out var customL) ||
            !matchedPairs.TryGetValue("rightUpLeg", out var customR))
        {
            return;
        }

        // GoI's upright left-to-right axis in PlayerRig.transform space is fixed (+X)
        Vector3 goiLeftToRight = Vector3.right;
        if (goiBindPosInRig.TryGetValue("leftUpLeg", out var goiLPos) &&
            goiBindPosInRig.TryGetValue("rightUpLeg", out var goiRPos))
        {
            var diff = goiRPos - goiLPos;
            diff.y = 0f;
            if (diff.sqrMagnitude > 1e-5f) goiLeftToRight = diff.normalized;
        }

        var customLPos = _goiRefTransform.InverseTransformPoint(customL.position);
        var customRPos = _goiRefTransform.InverseTransformPoint(customR.position);
        var customLeftToRight = customRPos - customLPos;
        customLeftToRight.y = 0f;

        if (customLeftToRight.sqrMagnitude > 1e-5f)
        {
            float dot = Vector3.Dot(goiLeftToRight, customLeftToRight.normalized);
            if (dot < -0.5f)
            {
                // Custom model faces opposite direction to GoI rig; rotate custom root 180 degrees around Y
                _customRoot.localRotation = _customRoot.localRotation * Quaternion.Euler(0f, 180f, 0f);
                CustomKit.Log("Auto-rotated custom rigged model 180° on Y to match GoI forward direction.");
            }
        }
    }

    private void LateUpdate()
    {
        if (_playerRig == null || _goiRefTransform == null || _customRoot == null || _mappings.Count == 0)
        {
            return;
        }

        Quaternion goiRefRot = _goiRefTransform.rotation;
        Quaternion invGoiRefRot = Quaternion.Inverse(goiRefRot);

        // Transfer hips vertical/root motion offset (crouching, running bob, victory pose jumps)
        if (_goiHips != null && _customHips != null)
        {
            Vector3 goiHipsNowInRig = _goiRefTransform.InverseTransformPoint(_goiHips.position);
            Vector3 deltaPos = (goiHipsNowInRig - _goiHipsBindPosInRig) * _hipsHeightScale;
            _customHips.position = _goiRefTransform.TransformPoint(_customHipsBindPosInGoiRef + deltaPos);
        }

        // Transfer delta rotations from bind pose in _goiRefTransform space (top-down parent-to-child order)
        for (int i = 0; i < _mappings.Count; i++)
        {
            var m = _mappings[i];
            if (m.GoiBone == null || m.CustomBone == null) continue;

            Quaternion goiNowInRig = invGoiRefRot * m.GoiBone.rotation;
            Quaternion deltaInRig = goiNowInRig * Quaternion.Inverse(m.GoiBindRotationInRig);
            m.CustomBone.rotation = goiRefRot * (deltaInRig * m.CustomBindRotationInRig);
        }

        // Shift ONLY the instantiated equipmentPrefab child (never PlayerEquipment itself!) so GoI's layered/additive
        // tool swing animations on Spanner/Pipe Wrench/DynaBuff/Fire Ext never accumulate drift or float away!
        var animLogic = _playerRig.animationLogic;
        if (animLogic != null && animLogic.equipmentPrefab != null && _goiRightHand != null && _customRightHand != null)
        {
            var eqTransform = animLogic.equipmentTransform != null ? animLogic.equipmentTransform : _goiEquipmentTransform;
            var prefabTransform = animLogic.equipmentPrefab.transform;

            if (_playerGraphics != null && _playerGraphics.firstPerson)
            {
                prefabTransform.localPosition = Vector3.zero;
            }
            else if (eqTransform != null)
            {
                // Some GoI swing animations (Spanner, Pipe Wrench, DynaBuff) keyframe PlayerEquipment.localPosition
                // to a huge ~1.2m offset (e.g. (1.0, -0.4, 0.5)) mid-swing. Keep the last sane palm grip offset (< 0.30m)
                // so the tool stays solidly in the custom character's hand throughout the entire swing!
                var eqLocal = eqTransform.localPosition;
                if (eqLocal.sqrMagnitude < 0.09f)
                {
                    _lastSaneEqLocalOffset = eqLocal;
                    Vector3 handOffset = _customRightHand.position - _goiRightHand.position;
                    prefabTransform.position = eqTransform.position + handOffset;
                }
                else
                {
                    prefabTransform.position = _customRightHand.position + _goiRightHand.TransformVector(_lastSaneEqLocalOffset);
                }

                // Keep BOTH activeEffectInstance (using tool on component) and inActiveEffectInstance (using tool in air / miss,
                // e.g. Fire Extinguisher sprayed in mid-air) synced to the tool in hand!
                var eqEffect = animLogic.equipmentEffect;
                if (eqEffect != null)
                {
                    var targetTr = eqEffect.effectLocator != null ? eqEffect.effectLocator : prefabTransform;
                    SyncEquipmentEffect(eqEffect.activeEffectInstance, prefabTransform, targetTr);
                    SyncEquipmentEffect(eqEffect.inActiveEffectInstance, prefabTransform, targetTr);
                }

                if (DebugToolLogging && Time.unscaledTime >= _nextToolDebugLogTime)
                {
                    _nextToolDebugLogTime = Time.unscaledTime + 0.25f;
                    var invRig = _goiRefTransform;
                    var goiHandLocal = invRig.InverseTransformPoint(_goiRightHand.position);
                    var custHandLocal = invRig.InverseTransformPoint(_customRightHand.position);
                    var eqTrLocal = invRig.InverseTransformPoint(eqTransform.position);
                    var prefabLocal = invRig.InverseTransformPoint(prefabTransform.position);
                    string meshInfo = "none";
                    if (animLogic.equipmentRenderers != null && animLogic.equipmentRenderers.Length > 0 && animLogic.equipmentRenderers[0] != null)
                    {
                        var r0 = animLogic.equipmentRenderers[0];
                        meshInfo = $"{r0.name} center={invRig.InverseTransformPoint(r0.bounds.center)}";
                    }
                    string fxInfo = "none";
                    if (eqEffect != null)
                    {
                        var locStr = eqEffect.effectLocator != null ? invRig.InverseTransformPoint(eqEffect.effectLocator.position).ToString() : "null";
                        var instStr = eqEffect.activeEffectInstance != null
                            ? $"{invRig.InverseTransformPoint(eqEffect.activeEffectInstance.transform.position)} (parent={eqEffect.activeEffectInstance.transform.parent?.name})"
                            : "null";
                        fxInfo = $"loc={locStr} active={instStr}";
                    }
                    CustomKit.Log($"[ToolDebug] prefab={animLogic.equipmentPrefab.name} eqParent={eqTransform.parent?.name} goiHand={goiHandLocal} custHand={custHandLocal} eqTr={eqTrLocal} eqTrLocalPos={eqTransform.localPosition} prefabPos={prefabLocal} mesh=({meshInfo}) fx=({fxInfo})");
                }
            }
        }
    }

    private static void SyncEquipmentEffect(EffectSystem effectInstance, Transform prefabTransform, Transform targetTr)
    {
        if (effectInstance == null || targetTr == null) return;
        var fxTr = effectInstance.transform;
        if (!fxTr.IsChildOf(prefabTransform) || (fxTr.position - targetTr.position).sqrMagnitude > 0.16f)
        {
            fxTr.position = targetTr.position;
            fxTr.rotation = targetTr.rotation;
        }
    }

    public string DumpMappingSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"SkeletonRetargeter mapping ({_mappings.Count} bones):");
        for (int i = 0; i < _mappings.Count; i++)
        {
            sb.AppendLine($"  {_mappings[i].GoiBoneName} -> {_mappings[i].CustomBone?.name}");
        }
        return sb.ToString();
    }

    private static Transform FindMatchingCustomBone(
        string goiBoneName,
        Dictionary<string, string> overrides,
        Dictionary<string, Transform> customByName,
        Dictionary<string, Transform> customByNormalized,
        List<Transform> allCustomBones,
        HashSet<Transform> used)
    {
        // 1. User-specified override in model.json
        if (overrides != null && overrides.TryGetValue(goiBoneName, out var overrideName))
        {
            if (customByName.TryGetValue(overrideName, out var ov) && !used.Contains(ov)) return ov;
            if (customByNormalized.TryGetValue(NormalizeBoneName(overrideName), out var ovNorm) && !used.Contains(ovNorm)) return ovNorm;
        }

        // 2. Exact match
        if (customByName.TryGetValue(goiBoneName, out var exact) && !used.Contains(exact))
        {
            return exact;
        }

        // 3. Normalized exact match
        var normGoi = NormalizeBoneName(goiBoneName);
        if (customByNormalized.TryGetValue(normGoi, out var normMatch) && !used.Contains(normMatch))
        {
            return normMatch;
        }

        // 4. Alias table match
        if (GoiBoneAliases.TryGetValue(goiBoneName, out var aliases))
        {
            for (int a = 0; a < aliases.Length; a++)
            {
                var normAlias = NormalizeBoneName(aliases[a]);
                if (customByNormalized.TryGetValue(normAlias, out var aliasMatch) && !used.Contains(aliasMatch))
                {
                    return aliasMatch;
                }
            }

            // 5. Substring fallback on normalized bone names (for prefixed/numbered rigs like "Armature_j_ude_a_l_001")
            for (int a = 0; a < aliases.Length; a++)
            {
                var normAlias = NormalizeBoneName(aliases[a]);
                if (normAlias.Length < 4) continue;
                for (int b = 0; b < allCustomBones.Count; b++)
                {
                    var candidate = allCustomBones[b];
                    if (used.Contains(candidate) || IsHelperOrControlBone(candidate.name)) continue;
                    var normCand = NormalizeBoneName(candidate.name);
                    if (normCand.EndsWith(normAlias, StringComparison.OrdinalIgnoreCase) ||
                        normCand.Equals(normAlias, StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate;
                    }
                }
            }
        }

        return null;
    }

    private static readonly Regex TrailingSideIndexRegex = new Regex(@"^(.+_[lr])_\d+$", RegexOptions.IgnoreCase);
    private static readonly Regex TrailingZeroIndexRegex = new Regex(@"^(.+)_0\d+$", RegexOptions.IgnoreCase);
    private static readonly Regex NumberedPartBaseRegex = new Regex(@"^(spine|neck|thumb|index|middle|ring|pinky|little)$", RegexOptions.IgnoreCase);

    private static bool IsHelperOrControlBone(string name)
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
               lower.Contains("_end") ||
               lower.StartsWith("sp_");
    }

    private static string NormalizeBoneName(string name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;

        // Strip common namespace prefixes like "mixamorig:", "Armature|", "ValveBiped."
        int colon = name.LastIndexOf(':');
        if (colon >= 0 && colon + 1 < name.Length) name = name.Substring(colon + 1);
        int pipe = name.LastIndexOf('|');
        if (pipe >= 0 && pipe + 1 < name.Length) name = name.Substring(pipe + 1);

        var s = name.Trim().ToLowerInvariant();

        // Normalize Blender .L / .R suffixes to _l / _r
        if (s.EndsWith(".l")) s = s.Substring(0, s.Length - 2) + "_l";
        else if (s.EndsWith(".r")) s = s.Substring(0, s.Length - 2) + "_r";

        // Strip Sketchfab / glTF trailing numeric node index suffixes:
        // e.g. "Thigh_L_051" -> "thigh_l", "Index_01_L_0283" -> "index_01_l", "Wrist_R_05" -> "wrist_r"
        var mSide = TrailingSideIndexRegex.Match(s);
        if (mSide.Success)
        {
            s = mSide.Groups[1].Value;
        }
        else
        {
            // e.g. "Hip_08" -> "hip", "Spine_077" -> "spine", "Head_080" -> "head"
            // Preserve valid numbered bones like "spine_01".."spine_05"
            var mZero = TrailingZeroIndexRegex.Match(s);
            if (mZero.Success)
            {
                var stem = mZero.Groups[1].Value;
                var suffix = s.Substring(stem.Length + 1); // e.g. "08", "077", "01"
                int num;
                bool isSmallPartIndex = int.TryParse(suffix, out num) && num >= 1 && num <= 5 && NumberedPartBaseRegex.IsMatch(stem);
                if (!isSmallPartIndex)
                {
                    s = stem;
                }
            }
        }

        // Strip non-alphanumeric separators for compact matching
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static void CollectAllTransforms(Transform root, Dictionary<string, Transform> map)
    {
        if (root == null) return;
        if (!map.ContainsKey(root.name)) map[root.name] = root;
        for (int i = 0; i < root.childCount; i++)
        {
            CollectAllTransforms(root.GetChild(i), map);
        }
    }

    private static Quaternion ExtractRotation(Matrix4x4 m)
    {
        var forward = new Vector3(m.m02, m.m12, m.m22);
        var up = new Vector3(m.m01, m.m11, m.m21);
        if (forward.sqrMagnitude < 1e-8f || up.sqrMagnitude < 1e-8f)
        {
            return Quaternion.identity;
        }
        return Quaternion.LookRotation(forward.normalized, up.normalized);
    }
}
