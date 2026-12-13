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
            public Transform ChildTipTr;
            public Quaternion InitLocalRot;
            public Vector3 LocalAxis;
            public float BoneLength;
            public Vector3 CurrTipWorld;
            public Vector3 VelWorld;
            public Vector3 PrevRootWorld;
            public float PhysRate;
            public float GravityRate;
            public float NodeRadius;
            public float MaxAngleDeg;
            public bool IsSkirt;
            public int LeftNeighborIndex;
            public float LeftNeighborRestDist;
            public float[] EffectiveMinDist;    // Per-collider adaptive rest clearance at tip (100%)
            public float[] EffectiveMidMinDist; // Per-collider adaptive rest clearance at midpoint (55%)
        }

        private struct BodyCapsuleCollider
        {
            public Transform StartTr;
            public Transform EndTr;
            public Vector3 EndLocalOffset; // Used when EndTr == null (e.g. head sphere/capsule offset along local axis)
            public float Radius;
            public bool IsSkirtOnly;
            public bool IsHairOnly;
        }

        private readonly List<ChainNode> _nodes = new List<ChainNode>();
        private readonly List<BodyCapsuleCollider> _colliders = new List<BodyCapsuleCollider>();
        private Vector3[] _segA = Array.Empty<Vector3>();
        private Vector3[] _segB = Array.Empty<Vector3>();
        private bool[] _colActive = Array.Empty<bool>();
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

        private static Transform FindBoneByName(Dictionary<string, Transform> map, string name)
        {
            return map.TryGetValue(name, out Transform tr) ? tr : null;
        }

        private void AddCapsuleIfNotDuplicate(
            HashSet<(Transform, Transform)> seenPairs,
            Transform startTr,
            Transform endTr,
            Vector3 endLocalOffset,
            float radius,
            bool isSkirtOnly = false,
            bool isHairOnly = false)
        {
            if (startTr == null || radius <= 0.002f) return;
            var key = (startTr, endTr);
            if (!seenPairs.Add(key)) return;
            _colliders.Add(new BodyCapsuleCollider
            {
                StartTr = startTr,
                EndTr = endTr,
                EndLocalOffset = endLocalOffset,
                Radius = radius,
                IsSkirtOnly = isSkirtOnly,
                IsHairOnly = isHairOnly
            });
        }

        private void InitChains()
        {
            _nodes.Clear();
            _colliders.Clear();

            Transform scanRoot = transform;

            // Build fast bone name map for anatomical capsule synthesis
            var boneMap = new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);
            foreach (var tr in scanRoot.GetComponentsInChildren<Transform>(true))
            {
                if (tr != null && !boneMap.ContainsKey(tr.name))
                    boneMap[tr.name] = tr;
            }

            // 1. Collect all serialized PhysBone.Collision capsules (in AGA, each non-Node PhysBone.Collision
            // defines a capsule segment from its parent bone to col.transform, e.g. Leg_L_1_thigh -> Leg_L_2_shin,
            // Arm_L_2_arm -> Arm_L_3_forearm, Hair_Bust_col_L_1_hom -> Hair_Bust_col_L_2_hom, Hair_col_1_hom -> Hair_col_2_hom!)
            var allCollisions = scanRoot.GetComponentsInChildren<Collision>(true);
            var seenPairs = new HashSet<(Transform, Transform)>();
            foreach (var col in allCollisions)
            {
                if (col == null || col.Radius <= 0.001f) continue;
                if (col.GetComponent<Node>() != null) continue;

                Transform endTr = col.transform;
                Transform startTr = endTr.parent;
                if (startTr == null || startTr == scanRoot)
                    startTr = endTr;

                string cn = endTr.name.ToLowerInvariant();
                bool hairOnly = cn.Contains("hair_col") || cn.Contains("hair_bust");
                bool skirtOnly = cn.Contains("leg_") || cn.Contains("knee");

                // Use the capsule segment parent -> endTr (or sphere at endTr if zero length)
                AddCapsuleIfNotDuplicate(seenPairs, startTr, endTr, Vector3.zero, col.Radius, isSkirtOnly: skirtOnly && !hairOnly, isHairOnly: hairOnly);
            }

            // Include SkirtPenetrationBlocker knee colliders if serialized on this prefab
            if (skirtPenetBlocker_ == null)
                skirtPenetBlocker_ = scanRoot.GetComponentInChildren<SkirtPenetrationBlocker>(true);
            if (skirtPenetBlocker_ != null && skirtPenetBlocker_.KneeTransforms != null)
            {
                float r = skirtPenetBlocker_.CollisionRadius > 0.005f ? skirtPenetBlocker_.CollisionRadius : 0.075f;
                foreach (var kt in skirtPenetBlocker_.KneeTransforms)
                {
                    if (kt == null) continue;
                    Transform p = kt.parent != null ? kt.parent : kt;
                    AddCapsuleIfNotDuplicate(seenPairs, p, kt, Vector3.zero, r, isSkirtOnly: true);
                }
            }

            // 1b. Synthesize anatomical fallback body capsules for costumes/hairs that omit explicit colliders
            // (so thighs, hips, torso, back, arms, and head NEVER clip through skirts or long hair during animations!)
            Transform hip = FindBoneByName(boneMap, "Body_1_hip");
            Transform waist = FindBoneByName(boneMap, "Body_2_waist");
            Transform bust = FindBoneByName(boneMap, "Body_3_bust");
            Transform neck = FindBoneByName(boneMap, "Body_4_neck");
            Transform head = FindBoneByName(boneMap, "Body_5_head");
            Transform thighL = FindBoneByName(boneMap, "Leg_L_1_thigh");
            Transform shinL = FindBoneByName(boneMap, "Leg_L_2_shin");
            Transform footL = FindBoneByName(boneMap, "Leg_L_3_foot");
            Transform thighR = FindBoneByName(boneMap, "Leg_R_1_thigh");
            Transform shinR = FindBoneByName(boneMap, "Leg_R_2_shin");
            Transform footR = FindBoneByName(boneMap, "Leg_R_3_foot");
            Transform armL = FindBoneByName(boneMap, "Arm_L_2_arm");
            Transform foreL = FindBoneByName(boneMap, "Arm_L_3_forearm");
            Transform handL = FindBoneByName(boneMap, "Arm_L_4_hand");
            Transform armR = FindBoneByName(boneMap, "Arm_R_2_arm");
            Transform foreR = FindBoneByName(boneMap, "Arm_R_3_forearm");
            Transform handR = FindBoneByName(boneMap, "Arm_R_4_hand");

            // Head & upper torso capsules (stop hair from clipping into head, neck, shoulders, chest, and back)
            if (head != null)
                AddCapsuleIfNotDuplicate(seenPairs, head, null, new Vector3(0f, 0.085f, 0f), 0.092f, isHairOnly: true);
            if (waist != null && bust != null)
                AddCapsuleIfNotDuplicate(seenPairs, waist, bust, Vector3.zero, 0.088f);
            if (bust != null && neck != null)
                AddCapsuleIfNotDuplicate(seenPairs, bust, neck, Vector3.zero, 0.078f, isHairOnly: true);
            if (hip != null && waist != null)
                AddCapsuleIfNotDuplicate(seenPairs, hip, waist, Vector3.zero, 0.090f);

            // Thigh & shin capsules (stop skirts & capes from clipping through legs during kicks, crouches, and sits)
            if (thighL != null && shinL != null)
                AddCapsuleIfNotDuplicate(seenPairs, thighL, shinL, Vector3.zero, 0.082f);
            if (thighR != null && shinR != null)
                AddCapsuleIfNotDuplicate(seenPairs, thighR, shinR, Vector3.zero, 0.082f);
            if (shinL != null && footL != null)
                AddCapsuleIfNotDuplicate(seenPairs, shinL, footL, Vector3.zero, 0.056f, isSkirtOnly: true);
            if (shinR != null && footR != null)
                AddCapsuleIfNotDuplicate(seenPairs, shinR, footR, Vector3.zero, 0.056f, isSkirtOnly: true);

            // Arm & forearm capsules (stop long side/back hair and ribbons from clipping through raised arms)
            if (armL != null && foreL != null)
                AddCapsuleIfNotDuplicate(seenPairs, armL, foreL, Vector3.zero, 0.044f);
            if (armR != null && foreR != null)
                AddCapsuleIfNotDuplicate(seenPairs, armR, foreR, Vector3.zero, 0.044f);
            if (foreL != null && handL != null)
                AddCapsuleIfNotDuplicate(seenPairs, foreL, handL, Vector3.zero, 0.036f);
            if (foreR != null && handR != null)
                AddCapsuleIfNotDuplicate(seenPairs, foreR, handR, Vector3.zero, 0.036f);

            // 2. Collect all PhysBone.Node transforms sorted top-down by ancestor depth
            var physNodes = scanRoot.GetComponentsInChildren<Node>(true);
            System.Array.Sort(physNodes, (a, b) =>
            {
                if (a == null && b == null) return 0;
                if (a == null) return 1;
                if (b == null) return -1;
                return GetHierarchyDepth(a.transform).CompareTo(GetHierarchyDepth(b.transform));
            });

            var nodeTrToIdx = new Dictionary<Transform, int>();
            var rawLeftLinks = new List<Node>();

            foreach (var pn in physNodes)
            {
                if (pn == null || pn.transform.parent == null || pn.transform.childCount == 0)
                    continue;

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
                    nodeRadius = Mathf.Clamp(childCol.Radius, 0.008f, 0.07f);
                else if (selfCol != null && selfCol.Radius > 0.001f)
                    nodeRadius = Mathf.Clamp(selfCol.Radius, 0.008f, 0.07f);

                string lowerName = pn.name.ToLowerInvariant();
                bool isSkirt = lowerName.Contains("skirt") || lowerName.Contains("cloth") || lowerName.Contains("ribbon") || lowerName.Contains("cape") || lowerName.Contains("coat") || lowerName.Contains("frill");

                Vector3 tipWorld = bestChild.position;
                Vector3 rootWorld = pn.transform.position;
                Vector3 midWorld = Vector3.Lerp(rootWorld, tipWorld, 0.55f);
                float nodeWorldR = nodeRadius * GetUniformScale(pn.transform);

                // Pre-compute per-collider adaptive clearance radii at BOTH tip (100%) and midpoint (55%) so snug
                // bind-pose tunics/skirts/bangs NEVER penetrate their own colliders in T-pose (preventing infinite
                // spring-vs-collision oscillation), while still colliding cleanly when limbs move toward them!
                var effMinDist = new float[_colliders.Count];
                var effMidMinDist = new float[_colliders.Count];
                for (int ci = 0; ci < _colliders.Count; ci++)
                {
                    var bc = _colliders[ci];
                    if (bc.StartTr == null || bc.StartTr == pn.transform || bc.StartTr.IsChildOf(pn.transform) ||
                        (bc.EndTr != null && (bc.EndTr == pn.transform || bc.EndTr.IsChildOf(pn.transform))))
                    {
                        effMinDist[ci] = -1f;
                        effMidMinDist[ci] = -1f;
                        continue;
                    }
                    if (bc.IsSkirtOnly && !isSkirt)
                    {
                        effMinDist[ci] = -1f;
                        effMidMinDist[ci] = -1f;
                        continue;
                    }
                    if (bc.IsHairOnly && isSkirt)
                    {
                        effMinDist[ci] = -1f;
                        effMidMinDist[ci] = -1f;
                        continue;
                    }

                    GetCapsuleSegment(bc, out Vector3 segA, out Vector3 segB, out float colWorldR);
                    float fullMin = colWorldR + nodeWorldR;
                    float restTipDist = DistancePointToSegment(tipWorld, segA, segB);
                    float restMidDist = DistancePointToSegment(midWorld, segA, segB);

                    // Strictly cap effective collision radius <= 94% of bind-pose rest distance so T-pose is
                    // guaranteed collision-free (zero perpetual pushout-vs-spring jitter!).
                    if (restTipDist < fullMin * 0.96f)
                    {
                        float adapted = restTipDist * 0.94f;
                        effMinDist[ci] = adapted >= 0.012f ? adapted : -1f;
                    }
                    else
                    {
                        effMinDist[ci] = fullMin;
                    }

                    float targetMidMin = fullMin * 0.92f;
                    if (restMidDist < targetMidMin * 0.96f)
                    {
                        float adaptedMid = restMidDist * 0.94f;
                        effMidMinDist[ci] = adaptedMid >= 0.012f ? adaptedMid : -1f;
                    }
                    else
                    {
                        effMidMinDist[ci] = targetMidMin;
                    }
                }

                float physRate = pn.physRate > 0.001f ? Mathf.Clamp(pn.physRate, 0.15f, 1f) : 0.65f;
                float gRate = pn.gRate > 0.001f ? Mathf.Clamp(pn.gRate, 0.05f, 2f) : 0.45f;

                int myIdx = _nodes.Count;
                nodeTrToIdx[pn.transform] = myIdx;
                // Also map child tip transform so leftNode_ pointing at child tips (like Skirt_b_L_2_hom) resolves cleanly!
                if (!nodeTrToIdx.ContainsKey(bestChild))
                    nodeTrToIdx[bestChild] = myIdx;

                Node linkSource = bestChild.GetComponent<Node>() ?? pn;
                rawLeftLinks.Add(linkSource != null ? linkSource.LeftNode : null);

                _nodes.Add(new ChainNode
                {
                    Tr = pn.transform,
                    Parent = pn.transform.parent,
                    ChildTipTr = bestChild,
                    InitLocalRot = pn.transform.localRotation,
                    LocalAxis = bestChild.localPosition.normalized,
                    BoneLength = bestLen,
                    CurrTipWorld = tipWorld,
                    VelWorld = Vector3.zero,
                    PrevRootWorld = rootWorld,
                    PhysRate = physRate,
                    GravityRate = gRate,
                    NodeRadius = nodeRadius,
                    MaxAngleDeg = isSkirt ? 65f : 55f,
                    IsSkirt = isSkirt,
                    LeftNeighborIndex = -1,
                    LeftNeighborRestDist = 0f,
                    EffectiveMinDist = effMinDist,
                    EffectiveMidMinDist = effMidMinDist
                });
            }

            // Resolve lateral neighbor ring links (leftNode_) for cohesive skirt & hair sheets
            for (int i = 0; i < _nodes.Count; i++)
            {
                Node ln = rawLeftLinks[i];
                if (ln != null && nodeTrToIdx.TryGetValue(ln.transform, out int neighborIdx) && neighborIdx != i)
                {
                    var n = _nodes[i];
                    n.LeftNeighborIndex = neighborIdx;
                    n.LeftNeighborRestDist = Vector3.Distance(n.CurrTipWorld, _nodes[neighborIdx].CurrTipWorld);
                    _nodes[i] = n;
                }
            }

            _initialized = true;
        }

        private static void GetCapsuleSegment(BodyCapsuleCollider bc, out Vector3 a, out Vector3 b, out float worldRadius)
        {
            float scale = GetUniformScale(bc.StartTr);
            a = bc.StartTr.position;
            if (bc.EndTr != null)
                b = bc.EndTr.position;
            else if (bc.EndLocalOffset.sqrMagnitude > 1e-6f)
                b = bc.StartTr.TransformPoint(bc.EndLocalOffset);
            else
                b = a;
            worldRadius = bc.Radius * scale;
        }

        private static Vector3 ClosestPointOnSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float sqrLen = ab.sqrMagnitude;
            if (sqrLen < 1e-8f) return a;
            float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / sqrLen);
            return a + ab * t;
        }

        private static float DistancePointToSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            return Vector3.Distance(p, ClosestPointOnSegment(p, a, b));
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
                n.VelWorld = Vector3.zero;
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

            // Reset chains cleanly after heavy frame hitches (e.g. stage AssetBundle load) so skirts/hair never explode
            if (Time.unscaledDeltaTime > 0.25f)
            {
                ResetPhysics();
                return;
            }

            float dt = Mathf.Min(Time.deltaTime, maxDeltaT_ > 0.001f ? maxDeltaT_ : 0.03f);
            if (dt <= 0.0001f) return;

            // Critically damped explicit-velocity spring integration (frame-rate independent, zero collision bounce!)
            float stiffness = Mathf.Clamp(k * 0.45f, 45f, 160f);
            float damping = Mathf.Sqrt(stiffness) * 1.95f; // Near-critical damping: smooth sway, settles cleanly with zero ringing
            float dampMul = Mathf.Exp(-damping * dt);
            Vector3 gravVec = g.sqrMagnitude > 0.01f ? g : new Vector3(0f, -6f, 0f);
            float resetDist = forceResetLength_ > 0.1f ? Mathf.Min(forceResetLength_, 0.6f) : 0.45f;
            float resetDistSq = resetDist * resetDist;

            // Pre-cache active capsule segments once per frame (zero GC allocation)
            int colCount = _colliders.Count;
            if (_segA.Length != colCount)
            {
                _segA = new Vector3[colCount];
                _segB = new Vector3[colCount];
                _colActive = new bool[colCount];
            }
            for (int ci = 0; ci < colCount; ci++)
            {
                var bc = _colliders[ci];
                if (bc.StartTr != null && bc.StartTr.gameObject.activeInHierarchy &&
                    (bc.EndTr == null || bc.EndTr.gameObject.activeInHierarchy))
                {
                    GetCapsuleSegment(bc, out _segA[ci], out _segB[ci], out _);
                    _colActive[ci] = true;
                }
                else
                {
                    _colActive[ci] = false;
                }
            }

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

                // Teleport / costume-switch / animation-switch velocity guard
                Vector3 rootDelta = rootPos - n.PrevRootWorld;
                if (rootDelta.sqrMagnitude > resetDistSq)
                {
                    n.CurrTipWorld = restTip;
                    n.VelWorld = Vector3.zero;
                    n.PrevRootWorld = rootPos;
                    n.Tr.rotation = restWorldRot;
                    _nodes[i] = n;
                    continue;
                }

                // 1. Critically damped spring + gravity integration toward exact static equilibrium tip
                //    (guarantees accel == 0 & vel == 0 at rest — zero Slerp/gravity fight or residual drift!)
                Vector3 eqDir = (restDir + gravVec * (n.GravityRate * 0.025f * n.PhysRate)).normalized;
                Quaternion eqDelta = Quaternion.FromToRotation(restDir, eqDir);
                eqDelta = Quaternion.RotateTowards(Quaternion.identity, eqDelta, n.MaxAngleDeg * 0.35f);
                Vector3 eqTip = rootPos + (eqDelta * restWorldRot * n.LocalAxis).normalized * worldLen;

                // Scale root-motion follow by (1 - PhysRate): low physRate follows body tightly, high physRate swings freely
                Vector3 carriedTip = n.CurrTipWorld + rootDelta * (1f - n.PhysRate);
                Vector3 accel = (eqTip - carriedTip) * stiffness;
                Vector3 vel = (n.VelWorld + accel * dt) * dampMul;
                float maxSpeed = 4.5f * scale;
                if (vel.sqrMagnitude > maxSpeed * maxSpeed)
                    vel = vel.normalized * maxSpeed;

                Vector3 freeTip = carriedTip + vel * dt;

                Vector3 freeDir = freeTip - rootPos;
                freeDir = freeDir.sqrMagnitude > 1e-6f ? freeDir.normalized : restDir;
                Quaternion freeDelta = Quaternion.FromToRotation(restDir, freeDir);
                freeDelta = Quaternion.RotateTowards(Quaternion.identity, freeDelta, n.MaxAngleDeg);
                Quaternion preColRot = freeDelta * restWorldRot;

                Vector3 nextTip = rootPos + (preColRot * n.LocalAxis).normalized * worldLen;

                // 2. Multi-iteration Segment-vs-Capsule inelastic collision pushout (tip + midpoint)
                //    Collision pushout cancels inward velocity and never converts push distance into outward velocity!
                bool collided = false;
                Vector3 lastPushNormal = Vector3.zero;
                if (n.EffectiveMinDist != null && n.EffectiveMinDist.Length == colCount)
                {
                    for (int iter = 0; iter < 2; iter++)
                    {
                        bool iterHit = false;
                        for (int ci = 0; ci < colCount; ci++)
                        {
                            if (!_colActive[ci]) continue;

                            // Test tip (100% along bone)
                            float minDist = n.EffectiveMinDist[ci];
                            if (minDist > 0f)
                            {
                                Vector3 closestTip = ClosestPointOnSegment(nextTip, _segA[ci], _segB[ci]);
                                Vector3 diff = nextTip - closestTip;
                                float distSq = diff.sqrMagnitude;
                                if (distSq < minDist * minDist)
                                {
                                    Vector3 pushDir = distSq > 1e-8f
                                        ? (diff / Mathf.Sqrt(distSq))
                                        : (restTip - closestTip).sqrMagnitude > 1e-6f ? (restTip - closestTip).normalized : Vector3.forward;
                                    nextTip = closestTip + pushDir * minDist;
                                    lastPushNormal = pushDir;
                                    iterHit = true;
                                    collided = true;
                                }
                            }

                            // Test mid-segment (55% along bone) using its own bind-pose-safe clearance radius!
                            float midMin = (n.EffectiveMidMinDist != null && ci < n.EffectiveMidMinDist.Length)
                                ? n.EffectiveMidMinDist[ci]
                                : -1f;
                            if (midMin > 0f)
                            {
                                Vector3 midPt = Vector3.Lerp(rootPos, nextTip, 0.55f);
                                Vector3 closestMid = ClosestPointOnSegment(midPt, _segA[ci], _segB[ci]);
                                Vector3 midDiff = midPt - closestMid;
                                float midDistSq = midDiff.sqrMagnitude;
                                if (midDistSq < midMin * midMin)
                                {
                                    Vector3 pushDir = midDistSq > 1e-8f
                                        ? (midDiff / Mathf.Sqrt(midDistSq))
                                        : (midPt - rootPos).sqrMagnitude > 1e-6f ? (midPt - rootPos).normalized : Vector3.forward;
                                    Vector3 pushedMid = closestMid + pushDir * midMin;
                                    Vector3 newDir = pushedMid - rootPos;
                                    if (newDir.sqrMagnitude > 1e-6f)
                                    {
                                        nextTip = rootPos + newDir.normalized * worldLen;
                                        lastPushNormal = pushDir;
                                        iterHit = true;
                                        collided = true;
                                    }
                                }
                            }
                        }

                        if (!iterHit) break;

                        Vector3 cDir = nextTip - rootPos;
                        nextTip = cDir.sqrMagnitude > 1e-6f ? rootPos + cDir.normalized * worldLen : restTip;
                    }
                }

                // 3. Apply final rotation (100% collision enforcement with inelastic velocity damping)
                Quaternion finalRot;
                if (collided)
                {
                    Vector3 colDir = (nextTip - rootPos).normalized;
                    Quaternion colDelta = Quaternion.FromToRotation(restDir, colDir);
                    colDelta = Quaternion.RotateTowards(Quaternion.identity, colDelta, n.IsSkirt ? 115f : 95f);
                    finalRot = colDelta * restWorldRot;

                    // Cancel inward normal velocity & apply contact friction (zero rebound/jitter!)
                    float vn = Vector3.Dot(vel, lastPushNormal);
                    if (vn < 0f) vel -= lastPushNormal * vn;
                    vel *= 0.65f;
                }
                else
                {
                    finalRot = preColRot;
                }

                // Micro-velocity sleep prevents sub-millimeter floating-point drift in static poses
                if (vel.sqrMagnitude < 1e-6f && rootDelta.sqrMagnitude < 1e-9f)
                    vel = Vector3.zero;

                n.Tr.rotation = finalRot;

                n.CurrTipWorld = rootPos + (finalRot * n.LocalAxis).normalized * worldLen;
                n.VelWorld = vel;
                n.PrevRootWorld = rootPos;
                _nodes[i] = n;
            }

            // 4. Gentle lateral neighbor ring relaxation (leftNode_) so adjacent skirt panels lift smoothly together
            //    Does NOT inject velocity into VelWorld so panels never ring or fight each other!
            for (int i = 0; i < _nodes.Count; i++)
            {
                var n = _nodes[i];
                int nbIdx = n.LeftNeighborIndex;
                if (!n.IsSkirt || nbIdx < 0 || nbIdx >= _nodes.Count || n.LeftNeighborRestDist < 0.005f) continue;
                var nb = _nodes[nbIdx];
                if (n.Tr == null || nb.Tr == null || !n.Tr.gameObject.activeInHierarchy) continue;

                Vector3 diff = n.CurrTipWorld - nb.CurrTipWorld;
                float dist = diff.magnitude;
                float maxAllowed = n.LeftNeighborRestDist * 1.45f;
                if (dist > maxAllowed && dist > 1e-5f)
                {
                    Vector3 pull = (nb.CurrTipWorld - n.CurrTipWorld).normalized * ((dist - maxAllowed) * 0.35f);
                    Vector3 rootPos = n.Tr.position;
                    float worldLen = n.BoneLength * GetUniformScale(n.Tr);
                    Vector3 adjTip = rootPos + (n.CurrTipWorld + pull - rootPos).normalized * worldLen;
                    Quaternion restWorldRot = n.Parent.rotation * n.InitLocalRot;
                    Vector3 restDir = (restWorldRot * n.LocalAxis).normalized;
                    Quaternion adjDelta = Quaternion.FromToRotation(restDir, (adjTip - rootPos).normalized);
                    adjDelta = Quaternion.RotateTowards(Quaternion.identity, adjDelta, 115f);
                    n.Tr.rotation = adjDelta * restWorldRot;
                    n.CurrTipWorld = rootPos + (n.Tr.rotation * n.LocalAxis).normalized * worldLen;
                    n.VelWorld *= 0.85f;
                    _nodes[i] = n;
                }
            }
        }
    }

    public class Node : MonoBehaviour
    {
        [SerializeField] private Node leftNode_;
        public float physRate = 0.5f;
        public float vHL = 1f;
        public float gRate = 0.5f;

        public Node LeftNode => leftNode_;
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

/// <summary>
/// Matches AGA's global-namespace MapSetting MonoBehaviour on battle stage prefabs (stg1_*)
/// so Unity deserializes the stage's 6-sided skyboxMaterial and its referenced textures.
/// </summary>
public class MapSetting : UnityEngine.MonoBehaviour
{
    public UnityEngine.Material skyboxMaterial;
}
