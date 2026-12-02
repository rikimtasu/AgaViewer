#pragma warning disable 0414
using System;
using System.Collections.Generic;
using UnityEngine;

// NOTE: These types intentionally reside in the exact namespaces and class names
// serialized inside Alice Gear Aegis's AssetBundles (Assembly-CSharp.dll), so Unity
// natively deserializes all prefab metadata without Missing Script warnings.

namespace Core.Mesh
{
    public class RelocatedSkinMeshPrefab : MonoBehaviour
    {
        [SerializeField] private RelocatedSkinMeshObj[] skins_;
        [SerializeField] private SkinnedMeshRenderer[] otherSkins_;
        [SerializeField] private MeshRenderer[] meshes_;
        [SerializeField] private Material[] allMaterial_;
        [SerializeField] private string[] allMaterialShader_;

        public RelocatedSkinMeshObj[] Skins => skins_;
        public SkinnedMeshRenderer[] OtherSkins => otherSkins_;
        public MeshRenderer[] Meshes => meshes_;
        public Material[] AllMaterials => allMaterial_;
        public string[] AllMaterialShaders => allMaterialShader_;
    }

    public class RelocatedSkinMeshObj : MonoBehaviour
    {
        [Serializable]
        public struct BoneWeight
        {
            public int boneIndex0;
            public int boneIndex1;
            public int boneIndex2;
            public int boneIndex3;
            public float weight0;
            public float weight1;
            public float weight2;
            public float weight3;
        }

        [SerializeField] private string[] boneNames_;
        [SerializeField] private SkinnedMeshRenderer skin_;
        [SerializeField] private BoneWeight[] originalBoneWeights_;
        [SerializeField] private Matrix4x4[] bindPoses_;

        public string[] BoneNames => boneNames_;
        public SkinnedMeshRenderer Skin => skin_;
        public BoneWeight[] OriginalBoneWeights => originalBoneWeights_;
        public Matrix4x4[] BindPoses => bindPoses_;

        /// <summary>
        /// Rebinds this SkinnedMeshRenderer's bones to matching Transform names on the target skeleton,
        /// preserving any part-local bones (such as hair/opt bones) and restoring bindposes/weights if needed.
        /// </summary>
        public void RebindTo(Dictionary<string, Transform> skeletonMap, Transform fallbackRoot)
        {
            if (skin_ == null || boneNames_ == null || boneNames_.Length == 0)
                return;

            var existingBones = skin_.bones;
            var newBones = new Transform[boneNames_.Length];
            int matched = 0;

            for (int i = 0; i < boneNames_.Length; i++)
            {
                string bName = boneNames_[i];
                if (!string.IsNullOrEmpty(bName) && skeletonMap.TryGetValue(bName, out Transform target) && target != null)
                {
                    newBones[i] = target;
                    matched++;
                }
                else if (existingBones != null && i < existingBones.Length && existingBones[i] != null)
                {
                    newBones[i] = existingBones[i];
                }
                else
                {
                    newBones[i] = fallbackRoot;
                }
            }

            if (matched > 0)
            {
                skin_.bones = newBones;
                if (skin_.rootBone == null)
                {
                    if (skeletonMap.TryGetValue("Face_root", out Transform faceRoot) && System.Array.IndexOf(boneNames_, "Face_root") >= 0)
                        skin_.rootBone = faceRoot;
                    else if (skeletonMap.TryGetValue("Body_1_hip", out Transform hip))
                        skin_.rootBone = hip;
                    else if (newBones.Length > 0 && newBones[0] != null)
                        skin_.rootBone = newBones[0];
                }
            }

            if (skin_.sharedMesh != null)
            {
                UnityEngine.Mesh mesh = skin_.sharedMesh;
                bool needsBind = bindPoses_ != null && bindPoses_.Length == newBones.Length &&
                    (mesh.bindposes == null || mesh.bindposes.Length != bindPoses_.Length);
                bool needsWeights = originalBoneWeights_ != null && originalBoneWeights_.Length == mesh.vertexCount &&
                    (mesh.boneWeights == null || mesh.boneWeights.Length != originalBoneWeights_.Length);

                if (needsBind || needsWeights)
                {
                    // Clone mesh before mutating so other Multi-Actress slots sharing the same AssetBundle mesh stay clean
                    UnityEngine.Mesh cloned = UnityEngine.Object.Instantiate(mesh);
                    if (needsBind)
                        cloned.bindposes = bindPoses_;
                    if (needsWeights)
                    {
                        var uWeights = new UnityEngine.BoneWeight[originalBoneWeights_.Length];
                        for (int i = 0; i < originalBoneWeights_.Length; i++)
                        {
                            var bw = originalBoneWeights_[i];
                            uWeights[i] = new UnityEngine.BoneWeight
                            {
                                boneIndex0 = bw.boneIndex0,
                                boneIndex1 = bw.boneIndex1,
                                boneIndex2 = bw.boneIndex2,
                                boneIndex3 = bw.boneIndex3,
                                weight0 = bw.weight0,
                                weight1 = bw.weight1,
                                weight2 = bw.weight2,
                                weight3 = bw.weight3
                            };
                        }
                        cloned.boneWeights = uWeights;
                    }
                    skin_.sharedMesh = cloned;
                }
            }
        }
    }

    public class RelocatedSkinMeshBinder : MonoBehaviour
    {
    }
}

public class CustomPartsBody : MonoBehaviour
{
    public SkinnedMeshRenderer[] skinMeshes_;
}

namespace Common.Avatar
{
    public class RigCache : MonoBehaviour
    {
        public UnityEngine.Avatar femaleHumanoidRig;
        public UnityEngine.Avatar maleHumanoidRig;
    }

    public class AliceAvatar : MonoBehaviour
    {
        public const string FaceRootPath = "center/Body_1_hip/Body_2_waist/Body_3_bust/Body_4_neck/Body_5_head/Face_root";

        [SerializeField] private Animator animator_;
        [SerializeField] private Core.Mesh.RelocatedSkinMeshBinder binder_;
        [SerializeField] private Core.Mesh.RelocatedSkinMeshPrefab prefab_;
        [SerializeField] private GameObject[] homeDisableObj_;
        [SerializeField] private GameObject[] battleDisableObj_;
        [SerializeField] private Transform[] avatarCollectNode_;
        [SerializeField] private string[] avatarCollectNodeName_;
        [SerializeField] private Vector3 rootScale_ = Vector3.one;
        [SerializeField] private Vector3 faceScale_ = Vector3.one;
        [SerializeField] private float weight_;
        [SerializeField] private float weightHead_;
        [SerializeField] private float weightBody_;
        [SerializeField] private float weighteye_;
        [SerializeField] private float weightClamp_ = 0.68f;

        public Animator Animator => animator_;
        public Core.Mesh.RelocatedSkinMeshPrefab Prefab => prefab_;
        public GameObject[] HomeDisableObjects => homeDisableObj_;
        public GameObject[] BattleDisableObjects => battleDisableObj_;
        public Transform[] CollectNodes => avatarCollectNode_;
        public string[] CollectNodeNames => avatarCollectNodeName_;
        public Vector3 RootScale => rootScale_.sqrMagnitude > 0.0001f ? rootScale_ : Vector3.one;
        public Vector3 FaceScale => faceScale_.sqrMagnitude > 0.0001f ? faceScale_ : Vector3.one;
    }
}

namespace PhysBone
{
    public class Body : MonoBehaviour
    {
        public float k = 300f;
        public Vector3 g = new Vector3(0f, -5f, 0f);
        [SerializeField] private float forceResetLength_ = 10f;
        [SerializeField] private float maxDeltaT_ = 0.03f;
        [SerializeField] private int maxItrNum_ = 7;
        [SerializeField] private float collisionModeBlendTime_;
        [SerializeField] private bool isAutoSetup_;
        [SerializeField] private SkirtPenetrationBlocker skirtPenetBlocker_;

        public static bool GlobalPhysicsEnabled = false;

        private struct ChainNode
        {
            public Transform Tr;
            public Transform Parent;
            public Quaternion InitLocalRot;
            public Vector3 LocalAxis;
            public float BoneLength;
            public Vector3 CurrTipWorld;
            public Vector3 PrevTipWorld;
            public float PhysRate;
            public float GravityRate;
        }

        private readonly List<ChainNode> _nodes = new List<ChainNode>();
        private bool _initialized;

        private void InitChains()
        {
            _nodes.Clear();
            var physNodes = GetComponentsInChildren<Node>(true);
            foreach (var pn in physNodes)
            {
                if (pn == null || pn.transform.parent == null || pn.transform.childCount == 0)
                    continue;
                Transform child = pn.transform.GetChild(0);
                Vector3 localDir = child.localPosition;
                float len = localDir.magnitude;
                if (len < 0.001f)
                    continue;

                Vector3 tip = child.position;
                _nodes.Add(new ChainNode
                {
                    Tr = pn.transform,
                    Parent = pn.transform.parent,
                    InitLocalRot = pn.transform.localRotation,
                    LocalAxis = localDir.normalized,
                    BoneLength = len,
                    CurrTipWorld = tip,
                    PrevTipWorld = tip,
                    PhysRate = Mathf.Clamp01(pn.physRate > 0f ? pn.physRate : 0.6f),
                    GravityRate = pn.gRate > 0f ? pn.gRate : 0.4f
                });
            }
            _initialized = true;
        }

        public void ResetPhysics()
        {
            for (int i = 0; i < _nodes.Count; i++)
            {
                var n = _nodes[i];
                if (n.Tr == null) continue;
                n.Tr.localRotation = n.InitLocalRot;
                Vector3 tip = n.Tr.TransformPoint(n.LocalAxis * n.BoneLength);
                n.CurrTipWorld = tip;
                n.PrevTipWorld = tip;
                _nodes[i] = n;
            }
        }

        private void LateUpdate()
        {
            if (!GlobalPhysicsEnabled)
                return;
            if (!_initialized)
                InitChains();

            float dt = Mathf.Min(Time.deltaTime, maxDeltaT_ > 0f ? maxDeltaT_ : 0.03f);
            if (dt <= 0.0001f) return;

            float stiffness = Mathf.Clamp(k * 0.0015f, 0.05f, 0.85f);
            float drag = 0.35f;

            for (int i = 0; i < _nodes.Count; i++)
            {
                var n = _nodes[i];
                if (n.Tr == null || !n.Tr.gameObject.activeInHierarchy) continue;

                Vector3 rootPos = n.Tr.position;
                Quaternion restWorldRot = n.Parent.rotation * n.InitLocalRot;
                Vector3 restTip = rootPos + (restWorldRot * n.LocalAxis) * n.BoneLength;

                Vector3 vel = (n.CurrTipWorld - n.PrevTipWorld) * (1f - drag);
                Vector3 nextTip = n.CurrTipWorld + vel;
                nextTip += (restTip - nextTip) * stiffness;
                nextTip += g * (n.GravityRate * 0.15f * dt * dt);

                Vector3 dir = nextTip - rootPos;
                if (dir.sqrMagnitude > 0.000001f)
                {
                    nextTip = rootPos + dir.normalized * n.BoneLength;
                }
                else
                {
                    nextTip = restTip;
                }

                n.PrevTipWorld = n.CurrTipWorld;
                n.CurrTipWorld = nextTip;

                Vector3 restDir = (restTip - rootPos).normalized;
                Vector3 currDir = (nextTip - rootPos).normalized;
                Quaternion delta = Quaternion.FromToRotation(restDir, currDir);
                n.Tr.rotation = Quaternion.Slerp(restWorldRot, delta * restWorldRot, n.PhysRate);

                _nodes[i] = n;
            }
        }
    }

    public class Node : MonoBehaviour
    {
        [SerializeField] private Node leftNode_;
        public float physRate = 0.5f;
        public float vHL = 1f;
        public float gRate = 0.5f;
    }

    public class Collision : MonoBehaviour
    {
        [SerializeField] private float r_ = 0.05f;
        public float Radius => r_;
    }

    public class BonePenetrationBlocker : MonoBehaviour
    {
    }

    public class SkirtPenetrationBlocker : MonoBehaviour
    {
        [SerializeField] private Transform[] kneeTrans_;
        [SerializeField] private Transform[] skirtTrans_;
        public float coliR;
        [SerializeField] private BonePenetrationBlocker[] bpBlockers_;
        [SerializeField] private Transform hipTrans_;
    }
}

namespace SimpleSpring
{
    public class SpringManagerList : MonoBehaviour
    {
        [SerializeField] private PhysBone.Body[] managers_;
        public PhysBone.Body[] Managers => managers_;
    }
}

namespace Scenario.Home
{
    public class NodeAmbientColor : MonoBehaviour
    {
        [SerializeField] private Color ambientColor_ = Color.white;
        public Color AmbientColor => ambientColor_;
    }
}

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Replicates AliceAvatar's in-game TransformFollowers so modular Alice Gear bones
    /// (Leg_L/R_mecha_shin, arm_unit_root, leg_unit_root) stay locked to the character's
    /// legs and torso during both Humanoid Home clips and Battle clips, while strictly
    /// preserving each bone's rest-pose rotational and positional offset (e.g. Leg_mecha_shin's ~90deg Y offset).
    /// </summary>
    [DefaultExecutionOrder(20)]
    public sealed class MechaBoneSync : MonoBehaviour
    {
        private Transform _legLShin, _legLMecha;
        private Transform _legRShin, _legRMecha;
        private Transform _bust, _armUnitRoot;
        private Transform _hip, _legUnitRoot;

        private Vector3 _legLRelPos;
        private Quaternion _legLRelRot = Quaternion.identity;
        private bool _hasLegLRel;

        private Vector3 _legRRelPos;
        private Quaternion _legRRelRot = Quaternion.identity;
        private bool _hasLegRRel;

        private Vector3 _armLocalOffset;
        private Quaternion _armLocalRotOffset = Quaternion.identity;
        private Vector3 _legLocalOffset;
        private Quaternion _legLocalRotOffset = Quaternion.identity;
        private bool _hasArmOffset;
        private bool _hasLegOffset;

        public void SetMechaShinRestOffsets(Vector3 leftRelPos, Quaternion leftRelRot, Vector3 rightRelPos, Quaternion rightRelRot)
        {
            _legLRelPos = leftRelPos;
            _legLRelRot = leftRelRot;
            _hasLegLRel = true;

            _legRRelPos = rightRelPos;
            _legRRelRot = rightRelRot;
            _hasLegRRel = true;
        }

        public void Bind(Dictionary<string, Transform> boneMap)
        {
            boneMap.TryGetValue("Leg_L_2_shin", out _legLShin);
            boneMap.TryGetValue("Leg_L_mecha_shin", out _legLMecha);
            boneMap.TryGetValue("Leg_R_2_shin", out _legRShin);
            boneMap.TryGetValue("Leg_R_mecha_shin", out _legRMecha);
            boneMap.TryGetValue("Body_3_bust", out _bust);
            boneMap.TryGetValue("arm_unit_root", out _armUnitRoot);
            boneMap.TryGetValue("Body_1_hip", out _hip);
            boneMap.TryGetValue("leg_unit_root", out _legUnitRoot);

            if (!_hasLegLRel && _legLShin != null && _legLMecha != null)
            {
                _legLRelPos = _legLShin.InverseTransformPoint(_legLMecha.position);
                _legLRelRot = Quaternion.Inverse(_legLShin.rotation) * _legLMecha.rotation;
                _hasLegLRel = true;
            }

            if (!_hasLegRRel && _legRShin != null && _legRMecha != null)
            {
                _legRRelPos = _legRShin.InverseTransformPoint(_legRMecha.position);
                _legRRelRot = Quaternion.Inverse(_legRShin.rotation) * _legRMecha.rotation;
                _hasLegRRel = true;
            }

            if (!_hasArmOffset && _bust != null && _armUnitRoot != null && !_armUnitRoot.IsChildOf(_bust))
            {
                _armLocalOffset = _bust.InverseTransformPoint(_armUnitRoot.position);
                _armLocalRotOffset = Quaternion.Inverse(_bust.rotation) * _armUnitRoot.rotation;
                _hasArmOffset = true;
            }

            if (!_hasLegOffset && _hip != null && _legUnitRoot != null && !_legUnitRoot.IsChildOf(_hip))
            {
                _legLocalOffset = _hip.InverseTransformPoint(_legUnitRoot.position);
                _legLocalRotOffset = Quaternion.Inverse(_hip.rotation) * _legUnitRoot.rotation;
                _hasLegOffset = true;
            }
        }

        public bool YieldToArmClip;
        public bool YieldToLegClip;

        private void LateUpdate()
        {
            if (!YieldToLegClip)
            {
                if (_hasLegLRel && _legLShin != null && _legLMecha != null)
                {
                    _legLMecha.position = _legLShin.TransformPoint(_legLRelPos);
                    _legLMecha.rotation = _legLShin.rotation * _legLRelRot;
                }

                if (_hasLegRRel && _legRShin != null && _legRMecha != null)
                {
                    _legRMecha.position = _legRShin.TransformPoint(_legRRelPos);
                    _legRMecha.rotation = _legRShin.rotation * _legRRelRot;
                }

                if (_hasLegOffset && _hip != null && _legUnitRoot != null)
                {
                    _legUnitRoot.position = _hip.TransformPoint(_legLocalOffset);
                    _legUnitRoot.rotation = _hip.rotation * _legLocalRotOffset;
                }
            }

            if (!YieldToArmClip && _hasArmOffset && _bust != null && _armUnitRoot != null)
            {
                _armUnitRoot.position = _bust.TransformPoint(_armLocalOffset);
                _armUnitRoot.rotation = _bust.rotation * _armLocalRotOffset;
            }
        }
    }
}
