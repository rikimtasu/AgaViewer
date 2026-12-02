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
    [DefaultExecutionOrder(50)]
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

        public static bool GlobalPhysicsEnabled = true;

        private struct ChainNode
        {
            public Transform Tr;
            public Transform Parent;
            public Quaternion InitLocalRot;
            public Vector3 LocalAxis;
            public float BoneLength;
            public Vector3 CurrTipWorld;
            public Vector3 PrevTipWorld;
            public Vector3 PrevRootWorld;
            public float PhysRate;
            public float GravityRate;
            public float NodeRadius;
            public float MaxAngleDeg;
            public bool IsSkirt;
            public ulong IgnoredColliderMask;
        }

        private struct BodyCollider
        {
            public Transform Tr;
            public float Radius;
            public bool IsSkirtOnly;
        }

        private readonly List<ChainNode> _nodes = new List<ChainNode>();
        private readonly List<BodyCollider> _colliders = new List<BodyCollider>();
        private bool _initialized;
        private bool _wasPhysicsActive;

        private static int GetHierarchyDepth(Transform tr)
        {
            int d = 0;
            while (tr != null)
            {
                d++;
                tr = tr.parent;
            }
            return d;
        }

        public void RefreshChains()
        {
            // Restore existing nodes to their captured rest rotations before re-scanning
            // so newly attached parts or re-scans never capture a mid-swing pose as InitLocalRot.
            RestoreRestPose();
            _initialized = false;
            InitChains();
        }

        public void RestoreRestPose()
        {
            for (int i = 0; i < _nodes.Count; i++)
            {
                var n = _nodes[i];
                if (n.Tr != null)
                    n.Tr.localRotation = n.InitLocalRot;
            }
        }

        private void InitChains()
        {
            _nodes.Clear();
            _colliders.Clear();

            Transform scanRoot = transform;

            // 1. Collect all body colliders (PhysBone.Collision on Transforms that are NOT PhysBone.Node chains)
            var allCollisions = scanRoot.GetComponentsInChildren<Collision>(true);
            var seenColliderTr = new HashSet<Transform>();
            foreach (var col in allCollisions)
            {
                if (col == null || col.Radius <= 0.001f) continue;
                if (col.GetComponent<Node>() != null) continue;
                if (!seenColliderTr.Add(col.transform)) continue;
                _colliders.Add(new BodyCollider
                {
                    Tr = col.transform,
                    Radius = col.Radius,
                    IsSkirtOnly = false
                });
            }

            // Include SkirtPenetrationBlocker knee colliders if serialized on this prefab
            if (skirtPenetBlocker_ == null)
                skirtPenetBlocker_ = scanRoot.GetComponentInChildren<SkirtPenetrationBlocker>(true);
            if (skirtPenetBlocker_ != null && skirtPenetBlocker_.KneeTransforms != null)
            {
                float r = skirtPenetBlocker_.CollisionRadius > 0.005f ? skirtPenetBlocker_.CollisionRadius : 0.065f;
                foreach (var kt in skirtPenetBlocker_.KneeTransforms)
                {
                    if (kt == null || !seenColliderTr.Add(kt)) continue;
                    _colliders.Add(new BodyCollider
                    {
                        Tr = kt,
                        Radius = r,
                        IsSkirtOnly = true
                    });
                }
            }

            // 2. Collect all PhysBone.Node transforms sorted top-down by ancestor depth
            var physNodes = scanRoot.GetComponentsInChildren<Node>(true);
            System.Array.Sort(physNodes, (a, b) =>
            {
                if (a == null && b == null) return 0;
                if (a == null) return 1;
                if (b == null) return -1;
                return GetHierarchyDepth(a.transform).CompareTo(GetHierarchyDepth(b.transform));
            });

            foreach (var pn in physNodes)
            {
                if (pn == null || pn.transform.parent == null || pn.transform.childCount == 0)
                    continue;

                // Choose the best child to define the bone's rest axis (prefer a child Node or longest local offset)
                Transform bestChild = null;
                float bestLen = 0f;
                bool bestIsNode = false;
                for (int c = 0; c < pn.transform.childCount; c++)
                {
                    Transform ch = pn.transform.GetChild(c);
                    float len = ch.localPosition.magnitude;
                    if (len < 0.002f) continue;
                    bool isNode = ch.GetComponent<Node>() != null;
                    if (bestChild == null || (isNode && !bestIsNode) || (isNode == bestIsNode && len > bestLen))
                    {
                        bestChild = ch;
                        bestLen = len;
                        bestIsNode = isNode;
                    }
                }
                if (bestChild == null || bestLen < 0.002f)
                    continue;

                float nodeRadius = 0.018f;
                var childCol = bestChild.GetComponent<Collision>();
                var selfCol = pn.GetComponent<Collision>();
                if (childCol != null && childCol.Radius > 0.001f)
                    nodeRadius = Mathf.Clamp(childCol.Radius, 0.005f, 0.07f);
                else if (selfCol != null && selfCol.Radius > 0.001f)
                    nodeRadius = Mathf.Clamp(selfCol.Radius, 0.005f, 0.07f);

                string lowerName = pn.name.ToLowerInvariant();
                bool isSkirt = lowerName.Contains("skirt") || lowerName.Contains("cloth") || lowerName.Contains("ribbon") || lowerName.Contains("cape");

                Vector3 tipWorld = bestChild.position;
                Vector3 rootWorld = pn.transform.position;

                // Pre-compute bitmask of body colliders that already overlap this bone at bind pose
                // so bangs/hair resting against the forehead or chest never pop outward unnaturally.
                ulong ignoreMask = 0UL;
                for (int ci = 0; ci < _colliders.Count && ci < 64; ci++)
                {
                    var bc = _colliders[ci];
                    if (bc.Tr == null || bc.Tr == pn.transform || bc.Tr.IsChildOf(pn.transform))
                    {
                        ignoreMask |= (1UL << ci);
                        continue;
                    }
                    if (bc.IsSkirtOnly && !isSkirt)
                    {
                        ignoreMask |= (1UL << ci);
                        continue;
                    }
                    float colWorldR = bc.Radius * GetUniformScale(bc.Tr);
                    float nodeWorldR = nodeRadius * GetUniformScale(pn.transform);
                    float minDist = colWorldR + nodeWorldR;
                    float restDist = Vector3.Distance(tipWorld, bc.Tr.position);
                    if (restDist < minDist * 0.98f)
                        ignoreMask |= (1UL << ci);
                }

                float physRate = pn.physRate > 0.001f ? Mathf.Clamp(pn.physRate, 0.15f, 1f) : 0.65f;
                float gRate = pn.gRate > 0.001f ? Mathf.Clamp(pn.gRate, 0.05f, 2f) : 0.45f;

                _nodes.Add(new ChainNode
                {
                    Tr = pn.transform,
                    Parent = pn.transform.parent,
                    InitLocalRot = pn.transform.localRotation,
                    LocalAxis = bestChild.localPosition.normalized,
                    BoneLength = bestLen,
                    CurrTipWorld = tipWorld,
                    PrevTipWorld = tipWorld,
                    PrevRootWorld = rootWorld,
                    PhysRate = physRate,
                    GravityRate = gRate,
                    NodeRadius = nodeRadius,
                    MaxAngleDeg = isSkirt ? 60f : 50f,
                    IsSkirt = isSkirt,
                    IgnoredColliderMask = ignoreMask
                });
            }
            _initialized = true;
        }

        private static float GetUniformScale(Transform tr)
        {
            if (tr == null) return 1f;
            Vector3 s = tr.lossyScale;
            float avg = (Mathf.Abs(s.x) + Mathf.Abs(s.y) + Mathf.Abs(s.z)) / 3f;
            return avg > 0.001f ? avg : 1f;
        }

        public void ResetPhysics()
        {
            for (int i = 0; i < _nodes.Count; i++)
            {
                var n = _nodes[i];
                if (n.Tr == null || n.Parent == null) continue;
                n.Tr.localRotation = n.InitLocalRot;
                float worldLen = n.BoneLength * GetUniformScale(n.Tr);
                Vector3 tip = n.Tr.position + (n.Tr.rotation * n.LocalAxis) * worldLen;
                n.CurrTipWorld = tip;
                n.PrevTipWorld = tip;
                n.PrevRootWorld = n.Tr.position;
                _nodes[i] = n;
            }
        }

        private void LateUpdate()
        {
            if (!GlobalPhysicsEnabled)
            {
                if (_wasPhysicsActive && _initialized && _nodes.Count > 0)
                    RestoreRestPose();
                _wasPhysicsActive = false;
                return;
            }
            _wasPhysicsActive = true;
            if (!_initialized)
                InitChains();
            if (_nodes.Count == 0)
                return;

            float dt = Mathf.Min(Time.deltaTime, maxDeltaT_ > 0.001f ? maxDeltaT_ : 0.03f);
            if (dt <= 0.0001f) return;

            // Framerate-independent spring & damping tuned for natural AGA hair & skirt sway
            float springRate = Mathf.Clamp(k * 0.05f, 8f, 24f);
            float springFactor = 1f - Mathf.Exp(-springRate * dt);
            float dampFactor = Mathf.Exp(-6.5f * dt);
            Vector3 gravVec = g.sqrMagnitude > 0.01f ? g : new Vector3(0f, -6f, 0f);
            float resetDist = forceResetLength_ > 0.1f ? Mathf.Min(forceResetLength_, 0.6f) : 0.45f;
            float resetDistSq = resetDist * resetDist;

            for (int i = 0; i < _nodes.Count; i++)
            {
                var n = _nodes[i];
                if (n.Tr == null || n.Parent == null || !n.Tr.gameObject.activeInHierarchy) continue;

                float scale = GetUniformScale(n.Tr);
                float worldLen = n.BoneLength * scale;
                Vector3 rootPos = n.Tr.position;
                Quaternion restWorldRot = n.Parent.rotation * n.InitLocalRot;
                Vector3 restDir = (restWorldRot * n.LocalAxis).normalized;
                Vector3 restTip = rootPos + restDir * worldLen;

                // Teleport / animation-switch velocity guard prevents hair/skirt snapping or stretching
                if ((rootPos - n.PrevRootWorld).sqrMagnitude > resetDistSq)
                {
                    n.CurrTipWorld = restTip;
                    n.PrevTipWorld = restTip;
                    n.PrevRootWorld = rootPos;
                    n.Tr.rotation = restWorldRot;
                    _nodes[i] = n;
                    continue;
                }

                // Verlet integration + spring restoration + subtle gravity
                Vector3 vel = (n.CurrTipWorld - n.PrevTipWorld) * dampFactor;
                Vector3 nextTip = n.CurrTipWorld + vel;
                nextTip += (restTip - nextTip) * springFactor;
                nextTip += gravVec * (n.GravityRate * 0.35f * dt * dt * scale);

                // Length constraint
                Vector3 dir = nextTip - rootPos;
                float sqrMag = dir.sqrMagnitude;
                nextTip = sqrMag > 1e-6f ? rootPos + (dir / Mathf.Sqrt(sqrMag)) * worldLen : restTip;

                // Sphere-vs-sphere body collision pushout (thighs, shins, knees, chest, head)
                bool collided = false;
                float nodeWorldR = n.NodeRadius * scale;
                for (int ci = 0; ci < _colliders.Count; ci++)
                {
                    if (ci < 64 && ((n.IgnoredColliderMask & (1UL << ci)) != 0UL))
                        continue;
                    var bc = _colliders[ci];
                    if (bc.Tr == null || !bc.Tr.gameObject.activeInHierarchy) continue;

                    Vector3 cPos = bc.Tr.position;
                    float minDist = bc.Radius * GetUniformScale(bc.Tr) + nodeWorldR;
                    Vector3 diff = nextTip - cPos;
                    float distSq = diff.sqrMagnitude;
                    if (distSq < minDist * minDist && distSq > 1e-8f)
                    {
                        float dist = Mathf.Sqrt(distSq);
                        nextTip = cPos + (diff / dist) * minDist;
                        collided = true;
                    }
                }

                if (collided)
                {
                    Vector3 cDir = nextTip - rootPos;
                    float cSqr = cDir.sqrMagnitude;
                    nextTip = cSqr > 1e-6f ? rootPos + (cDir / Mathf.Sqrt(cSqr)) * worldLen : restTip;
                }

                // Max angular deflection clamp so hair/skirts never flip inside-out
                Vector3 currDir = (nextTip - rootPos).normalized;
                Quaternion delta = Quaternion.FromToRotation(restDir, currDir);
                float maxAng = collided ? Mathf.Max(n.MaxAngleDeg, 72f) : n.MaxAngleDeg;
                delta = Quaternion.RotateTowards(Quaternion.identity, delta, maxAng);

                Quaternion finalRot = Quaternion.Slerp(restWorldRot, delta * restWorldRot, n.PhysRate);
                n.Tr.rotation = finalRot;

                // Store clamped world tip for next frame's velocity
                Vector3 finalTip = rootPos + (finalRot * n.LocalAxis).normalized * worldLen;
                n.PrevTipWorld = n.CurrTipWorld;
                n.CurrTipWorld = finalTip;
                n.PrevRootWorld = rootPos;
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

        public Transform[] KneeTransforms => kneeTrans_;
        public float CollisionRadius => coliR;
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

        public void SetArmUnitRestOffset(Vector3 relPos, Quaternion relRot)
        {
            _armLocalOffset = relPos;
            _armLocalRotOffset = relRot;
            _hasArmOffset = true;
        }

        public void SetLegUnitRestOffset(Vector3 relPos, Quaternion relRot)
        {
            _legLocalOffset = relPos;
            _legLocalRotOffset = relRot;
            _hasLegOffset = true;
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
