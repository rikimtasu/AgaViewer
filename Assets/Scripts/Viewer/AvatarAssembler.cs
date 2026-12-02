using System;
using System.Collections;
using System.Collections.Generic;
using AgaViewer.Core;
using Common.Avatar;
using Core.Mesh;
using UnityEngine;

namespace AgaViewer.Viewer
{
    public enum AvatarDisplayMode
    {
        Home,
        Battle
    }

    /// <summary>
    /// Assembles a modular Alice Gear Aegis character directly from native Unity 2022.3.62f3 AssetBundles:
    /// Body (chr1) + Face (fce1) + Hair (hir1) + Top Gear (arm1 + _opt) + Bottom Gear (leg1 + _opt)
    /// + Weapons (shw1 / fiw1) + Accessory (acs1), with native shader rebinding and RelocatedSkinMeshObj bone rebinding.
    /// </summary>
    public sealed class AvatarAssembler
    {
        private readonly AssetBundleManager _bundles;
        private readonly AgaCatalog _catalog;

        private readonly Dictionary<string, Transform> _boneMap = new Dictionary<string, Transform>(StringComparer.Ordinal);
        private readonly Dictionary<PartCategory, List<GameObject>> _attachedParts = new Dictionary<PartCategory, List<GameObject>>();
        private readonly List<GameObject> _bodyArmMeshes = new List<GameObject>();
        private readonly List<GameObject> _bodyLegMeshes = new List<GameObject>();

        public GameObject CharacterRoot { get; private set; }
        public AliceAvatar AliceAvatar { get; private set; }
        public Animator Animator { get; private set; }
        public Avatar GenericAvatar { get; private set; }
        public Avatar HumanoidAvatar => _bundles.HumanoidAvatar;
        private Avatar _dynamicGenericAvatar;
        public SkinnedMeshRenderer FaceRenderer { get; private set; }
        public AvatarDisplayMode DisplayMode { get; private set; } = AvatarDisplayMode.Home;
        public bool UseBlendShapeFaceInBattle { get; set; } = true;

        public IndexedPart CurrentBody { get; private set; }
        public IndexedPart CurrentFace { get; private set; }
        public IndexedPart CurrentHair { get; private set; }
        public IndexedPart CurrentTopGear { get; private set; }
        public IndexedPart CurrentBottomGear { get; private set; }
        public IndexedPart CurrentShotWeapon { get; private set; }
        public IndexedPart CurrentMeleeWeapon { get; private set; }
        public IndexedPart CurrentAccessory { get; private set; }

        public event Action OnAvatarChanged;

        public AvatarAssembler(AssetBundleManager bundles, AgaCatalog catalog)
        {
            _bundles = bundles;
            _catalog = catalog;
        }

        public IEnumerator LoadBodyAsync(IndexedPart bodyPart, bool autoLoadFaceAndHair = true, Action<string> onStatus = null)
        {
            if (bodyPart == null)
                yield break;

            ClearAll();
            CurrentBody = bodyPart;

            onStatus?.Invoke($"Loading body: {bodyPart.displayName}...");
            GameObject prefab = null;
            yield return LoadPrefabAsync(bodyPart, p => prefab = p);
            if (prefab == null)
            {
                onStatus?.Invoke($"Failed to load body prefab: {bodyPart.partId}");
                yield break;
            }

            CharacterRoot = UnityEngine.Object.Instantiate(prefab);
            CharacterRoot.name = bodyPart.partId;
            CharacterRoot.transform.position = Vector3.zero;
            CharacterRoot.transform.rotation = Quaternion.identity;

            AliceAvatar = CharacterRoot.GetComponent<AliceAvatar>();
            if (AliceAvatar != null)
            {
                CharacterRoot.transform.localScale = AliceAvatar.RootScale;
            }

            Animator = CharacterRoot.GetComponentInChildren<Animator>(true);
            if (Animator == null)
                Animator = CharacterRoot.AddComponent<Animator>();
            Animator.applyRootMotion = false;
            Animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            GenericAvatar = Animator.avatar;

            ApplyShaders(CharacterRoot);
            RebuildBoneMap();
            EnableOffscreenSkinning(CharacterRoot);

            var mechaSync = CharacterRoot.GetComponent<MechaBoneSync>();
            if (mechaSync == null)
                mechaSync = CharacterRoot.AddComponent<MechaBoneSync>();
            mechaSync.Bind(_boneMap);

            // Rebind body's own RelocatedSkinMeshObj components
            foreach (var rsm in CharacterRoot.GetComponentsInChildren<RelocatedSkinMeshObj>(true))
            {
                rsm.RebindTo(_boneMap, CharacterRoot.transform);
            }

            // Track base body arm/leg battle meshes so Alice Gear can cleanly replace them
            _bodyArmMeshes.Clear();
            _bodyLegMeshes.Clear();
            foreach (var smr in CharacterRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                string n = smr.gameObject.name.ToLowerInvariant();
                if (n.Contains("cos_arm"))
                    _bodyArmMeshes.Add(smr.gameObject);
                else if (n.Contains("cos_leg"))
                    _bodyLegMeshes.Add(smr.gameObject);
            }

            if (autoLoadFaceAndHair)
            {
                var bestFace = _catalog.FindBestFaceForBody(bodyPart);
                if (bestFace != null)
                    yield return AttachPartAsync(bestFace, onStatus);

                var bestHair = _catalog.FindBestHairForBody(bodyPart);
                if (bestHair != null)
                    yield return AttachPartAsync(bestHair, onStatus);
            }

            ApplyDisplayMode(DisplayMode);
            RefreshFaceRenderer();
            RebuildGenericAvatar();
            EnsureAvatarRig(DisplayMode == AvatarDisplayMode.Home);
            OnAvatarChanged?.Invoke();
            onStatus?.Invoke($"Loaded {bodyPart.displayName}");
        }

        /// <summary>
        /// Exact port of Core.Mesh.SkinMeshUtility.createGenericAvatar: builds a fresh Generic Avatar
        /// covering 100% of dynamically merged bones (body + face + hair + gear + @opt_* units).
        /// </summary>
        public void RebuildGenericAvatar()
        {
            if (CharacterRoot == null) return;

            if (_dynamicGenericAvatar != null)
            {
                UnityEngine.Object.Destroy(_dynamicGenericAvatar);
                _dynamicGenericAvatar = null;
            }

            Transform tr = CharacterRoot.transform;
            Transform savedParent = tr.parent;
            Vector3 savedPos = tr.localPosition;
            Quaternion savedRot = tr.localRotation;
            Vector3 savedScale = tr.localScale;

            tr.SetParent(null, false);
            tr.localPosition = Vector3.zero;
            tr.localRotation = Quaternion.identity;
            tr.localScale = Vector3.one;

            _dynamicGenericAvatar = UnityEngine.AvatarBuilder.BuildGenericAvatar(CharacterRoot, string.Empty);
            if (_dynamicGenericAvatar != null)
            {
                _dynamicGenericAvatar.name = $"{CharacterRoot.name}_DynamicGenericAvatar";
                GenericAvatar = _dynamicGenericAvatar;
            }

            tr.SetParent(savedParent, false);
            tr.localPosition = savedPos;
            tr.localRotation = savedRot;
            tr.localScale = savedScale;
        }

        /// <summary>
        /// Switches the character's Animator between the shared Humanoid Avatar (required for Home clips
        /// with 130 muscle curves + 19 facial blendshapes) and the dynamically built Generic Avatar
        /// (covering all merged Battle/Gear/Opt bones), then calls Animator.Rebind().
        /// </summary>
        public void EnsureAvatarRig(bool useHumanoid)
        {
            if (Animator == null) return;

            if (!useHumanoid && _dynamicGenericAvatar == null)
                RebuildGenericAvatar();

            Avatar target = useHumanoid && HumanoidAvatar != null ? HumanoidAvatar : GenericAvatar;
            if (target != null && Animator.avatar != target)
            {
                Animator.avatar = target;
            }
            Animator.Rebind();
            Animator.Update(0f);
        }

        public IEnumerator AttachPartAsync(IndexedPart part, Action<string> onStatus = null)
        {
            if (CharacterRoot == null)
                yield break;

            if (part == null)
                yield break;

            RemoveCategory(part.category);

            onStatus?.Invoke($"Attaching {part.category}: {part.partId}...");
            GameObject prefab = null;
            yield return LoadPrefabAsync(part, p => prefab = p);
            if (prefab == null)
            {
                onStatus?.Invoke($"Failed to load {part.partId}");
                yield break;
            }

            var spawned = new List<GameObject>();
            _attachedParts[part.category] = spawned;

            SetCurrentSlot(part.category, part);

            switch (part.category)
            {
                case PartCategory.Face:
                    AttachSimpleToNode(prefab, "Face_root", spawned, applyFaceScale: true);
                    break;
                case PartCategory.Hair:
                    AttachSimpleToNode(prefab, "Face_root", spawned, applyFaceScale: true);
                    break;
                case PartCategory.TopGear:
                case PartCategory.BottomGear:
                    AttachGearPart(prefab, part, spawned);
                    // Also auto-load matching *_opt companion prefab if present in the same/catalog bundle
                    var opt = _catalog.FindOptionalPart(part);
                    if (opt != null)
                    {
                        GameObject optPrefab = null;
                        yield return LoadPrefabAsync(opt, p => optPrefab = p);
                        if (optPrefab != null)
                            AttachGearOptionPart(optPrefab, spawned);
                    }
                    break;
                case PartCategory.ShotWeapon:
                    AttachWeaponPart(prefab, "wep_R", spawned);
                    break;
                case PartCategory.MeleeWeapon:
                    AttachWeaponPart(prefab, "wep_L", spawned);
                    break;
                case PartCategory.Accessory:
                    AttachAccessoryPart(prefab, spawned);
                    break;
                default:
                    AttachSimpleToNode(prefab, "center", spawned, applyFaceScale: false);
                    break;
            }

            RebuildBoneMap();

            var mechaSync = CharacterRoot.GetComponent<MechaBoneSync>();
            if (mechaSync != null)
                mechaSync.Bind(_boneMap);

            // Rebind all RelocatedSkinMeshObj components on newly attached objects
            foreach (var go in spawned)
            {
                if (go == null) continue;
                ApplyShaders(go);
                EnableOffscreenSkinning(go);
                foreach (var rsm in go.GetComponentsInChildren<RelocatedSkinMeshObj>(true))
                {
                    rsm.RebindTo(_boneMap, CharacterRoot.transform);
                }
            }

            // If user equips TopGear/BottomGear while in Home mode, automatically switch to Battle mode so gear is visible!
            if ((part.category == PartCategory.TopGear || part.category == PartCategory.BottomGear) && DisplayMode == AvatarDisplayMode.Home)
            {
                DisplayMode = AvatarDisplayMode.Battle;
            }

            ApplyDisplayMode(DisplayMode);
            RefreshFaceRenderer();
            RebuildGenericAvatar();
            if (Animator != null)
            {
                bool keepHuman = Animator.avatar != null && Animator.avatar.isHuman;
                EnsureAvatarRig(keepHuman);
            }
            OnAvatarChanged?.Invoke();
            onStatus?.Invoke($"Attached {part.partId}");
        }

        public void RemoveCategory(PartCategory category)
        {
            if (_attachedParts.TryGetValue(category, out var list))
            {
                foreach (var go in list)
                {
                    if (go != null)
                        UnityEngine.Object.Destroy(go);
                }
                list.Clear();
                _attachedParts.Remove(category);
            }

            SetCurrentSlot(category, null);
            if (category == PartCategory.Face)
                FaceRenderer = null;

            if (CharacterRoot != null)
            {
                ApplyDisplayMode(DisplayMode);
                OnAvatarChanged?.Invoke();
            }
        }

        public void SetDisplayMode(AvatarDisplayMode mode)
        {
            DisplayMode = mode;
            if (CharacterRoot != null)
            {
                ApplyDisplayMode(mode);
                RefreshFaceRenderer();
                OnAvatarChanged?.Invoke();
            }
        }

        private void ApplyDisplayMode(AvatarDisplayMode mode)
        {
            if (CharacterRoot == null) return;

            bool isHome = mode == AvatarDisplayMode.Home;

            // 1. Re-enable all renderers first
            foreach (var r in CharacterRoot.GetComponentsInChildren<Renderer>(true))
            {
                if (r != null)
                    r.gameObject.SetActive(true);
            }

            // 2. Apply AliceAvatar's native homeDisableObj_ / battleDisableObj_
            if (AliceAvatar != null)
            {
                var disableList = isHome ? AliceAvatar.HomeDisableObjects : AliceAvatar.BattleDisableObjects;
                if (disableList != null)
                {
                    foreach (var go in disableList)
                    {
                        if (go != null)
                            go.SetActive(false);
                    }
                }
            }

            // 3. Apply _hom / _btl naming rules across body, face, hair, and attached parts
            foreach (var r in CharacterRoot.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                string lower = r.gameObject.name.ToLowerInvariant();
                if (isHome)
                {
                    if (lower.EndsWith("_btl") || lower.Contains("_btl_"))
                        r.gameObject.SetActive(false);
                }
                else
                {
                    // Optionally keep high-detail mesh_face_hom active in Battle Mode so all 19 facial BlendShapes work!
                    if (UseBlendShapeFaceInBattle && lower == "mesh_face_hom")
                    {
                        r.gameObject.SetActive(true);
                        continue;
                    }
                    if (UseBlendShapeFaceInBattle && lower.StartsWith("mesh_face_") && lower.EndsWith("_btl"))
                    {
                        r.gameObject.SetActive(false);
                        continue;
                    }

                    if (lower.EndsWith("_hom") || lower.Contains("_hom_"))
                        r.gameObject.SetActive(false);
                    // In Battle mode (when not using hom face), keep only mesh_face_01_btl active
                    if (lower.StartsWith("mesh_face_0") && !lower.StartsWith("mesh_face_01"))
                        r.gameObject.SetActive(false);
                }
            }

            // 4. Hide base body's arm/leg battle meshes when modular TopGear/BottomGear is equipped
            bool hasTopGear = CurrentTopGear != null;
            bool hasBottomGear = CurrentBottomGear != null;

            if (!isHome)
            {
                foreach (var go in _bodyArmMeshes)
                    if (go != null) go.SetActive(!hasTopGear);
                foreach (var go in _bodyLegMeshes)
                    if (go != null) go.SetActive(!hasBottomGear);
            }
            else
            {
                // Hide Top/Bottom gear opt parts in Home mode if desired, or keep visible? Keep gear visible only in Battle mode
                if (_attachedParts.TryGetValue(PartCategory.TopGear, out var tops))
                    foreach (var g in tops) if (g != null) g.SetActive(false);
                if (_attachedParts.TryGetValue(PartCategory.BottomGear, out var bots))
                    foreach (var g in bots) if (g != null) g.SetActive(false);
            }

            if (!isHome)
            {
                if (_attachedParts.TryGetValue(PartCategory.TopGear, out var tops))
                    foreach (var g in tops) if (g != null) g.SetActive(true);
                if (_attachedParts.TryGetValue(PartCategory.BottomGear, out var bots))
                    foreach (var g in bots) if (g != null) g.SetActive(true);
            }
        }

        private void AttachSimpleToNode(GameObject prefab, string nodeName, List<GameObject> spawned, bool applyFaceScale)
        {
            Transform targetNode = FindNode(nodeName) ?? CharacterRoot.transform;
            GameObject instance = UnityEngine.Object.Instantiate(prefab);
            instance.name = prefab.name;

            // Apply shaders BEFORE reparenting/destroying the root wrapper (which owns RelocatedSkinMeshPrefab)
            ApplyShaders(instance);

            if (applyFaceScale && AliceAvatar != null)
            {
                targetNode.localScale = AliceAvatar.FaceScale;
            }

            // CRITICAL: Reparent children DIRECTLY under targetNode (e.g. Face_root/mesh_face_hom)
            // with NO extra wrapper GameObject so Unity's Animator paths match AGA's AnimationClips 100%!
            Transform matchingChild = instance.transform.Find(nodeName);
            if (matchingChild != null)
            {
                var children = new List<Transform>();
                for (int i = 0; i < matchingChild.childCount; i++)
                    children.Add(matchingChild.GetChild(i));
                foreach (var ch in children)
                {
                    ch.SetParent(targetNode, false);
                    spawned.Add(ch.gameObject);
                }

                UnityEngine.Object.Destroy(instance);
            }
            else
            {
                instance.transform.SetParent(targetNode, false);
                instance.transform.localPosition = Vector3.zero;
                instance.transform.localRotation = Quaternion.identity;
                instance.transform.localScale = Vector3.one;
                spawned.Add(instance);
            }
        }

        private void AttachGearPart(GameObject prefab, IndexedPart part, List<GameObject> spawned)
        {
            // arm1_*_001 / leg1_*_001 prefabs sit at character root space with mesh_cos_arm_btl / mesh_cos_leg_btl
            GameObject instance = UnityEngine.Object.Instantiate(prefab, CharacterRoot.transform, false);
            instance.name = prefab.name;
            instance.transform.localPosition = Vector3.zero;
            instance.transform.localRotation = Quaternion.identity;
            instance.transform.localScale = Vector3.one;

            Transform gearCenter = instance.transform.Find("center");
            Transform charCenter = FindNode("center");
            if (gearCenter != null)
            {
                // Capture exact rest-pose offset between Leg_L/R_2_shin and Leg_L/R_mecha_shin BEFORE merging
                CaptureMechaShinRestOffsets(gearCenter);

                // Exact port of SkinMeshUtility.mergeSkeleton: recursively merge ALL missing bones & @opt_* sockets
                if (charCenter != null)
                    MergeSkeletonRecursive(charCenter, gearCenter, spawned);

                // Remove the remaining duplicate static skeleton under gearCenter if it contains no Renderers
                if (gearCenter.GetComponentInChildren<Renderer>(true) == null)
                    UnityEngine.Object.Destroy(gearCenter.gameObject);
            }

            spawned.Add(instance);
        }

        private void CaptureMechaShinRestOffsets(Transform gearCenter)
        {
            var mechaSync = CharacterRoot.GetComponent<MechaBoneSync>();
            if (mechaSync == null) return;

            Transform legLShin = null, legLMecha = null, legLThigh = null;
            Transform legRShin = null, legRMecha = null, legRThigh = null;

            foreach (var tr in gearCenter.GetComponentsInChildren<Transform>(true))
            {
                if (tr.name == "Leg_L_2_shin") legLShin = tr;
                else if (tr.name == "Leg_L_mecha_shin") legLMecha = tr;
                else if (tr.name == "Leg_L_1_thigh") legLThigh = tr;
                else if (tr.name == "Leg_R_2_shin") legRShin = tr;
                else if (tr.name == "Leg_R_mecha_shin") legRMecha = tr;
                else if (tr.name == "Leg_R_1_thigh") legRThigh = tr;
            }

            if (legLMecha == null && legRMecha == null)
                return;

            // Compute relative transform in Leg_*_2_shin local space (fallback to standard AGA shin local rest if omitted from leg1)
            Vector3 relPosL = Vector3.zero, relPosR = Vector3.zero;
            Quaternion relRotL = Quaternion.identity, relRotR = Quaternion.identity;

            if (legLMecha != null)
            {
                if (legLShin != null)
                {
                    relPosL = legLShin.InverseTransformPoint(legLMecha.position);
                    relRotL = Quaternion.Inverse(legLShin.rotation) * legLMecha.rotation;
                }
                else if (legLThigh != null)
                {
                    // Standard chr1 Leg_L_2_shin rest local transform under Leg_L_1_thigh
                    Vector3 shinLocalP = new Vector3(-0.379f, 0f, 0f);
                    Quaternion shinLocalR = new Quaternion(-0.014f, 0.002f, -0.047f, 0.999f).normalized;
                    Quaternion invShinR = Quaternion.Inverse(shinLocalR);
                    relPosL = invShinR * (legLMecha.localPosition - shinLocalP);
                    relRotL = invShinR * legLMecha.localRotation;
                }
            }

            if (legRMecha != null)
            {
                if (legRShin != null)
                {
                    relPosR = legRShin.InverseTransformPoint(legRMecha.position);
                    relRotR = Quaternion.Inverse(legRShin.rotation) * legRMecha.rotation;
                }
                else if (legRThigh != null)
                {
                    Vector3 shinLocalP = new Vector3(-0.379f, 0f, 0f);
                    Quaternion shinLocalR = new Quaternion(0.014f, -0.002f, -0.047f, 0.999f).normalized;
                    Quaternion invShinR = Quaternion.Inverse(shinLocalR);
                    relPosR = invShinR * (legRMecha.localPosition - shinLocalP);
                    relRotR = invShinR * legRMecha.localRotation;
                }
            }

            mechaSync.SetMechaShinRestOffsets(relPosL, relRotL, relPosR, relRotR);
        }

        private void AttachGearOptionPart(GameObject optPrefab, List<GameObject> spawned)
        {
            GameObject instance = UnityEngine.Object.Instantiate(optPrefab);
            instance.name = optPrefab.name;

            // Each direct child is named like @opt_arm_L, @opt_arm_R, @opt_leg_back, @opt_leg_L, @opt_leg_R
            var children = new List<Transform>();
            for (int i = 0; i < instance.transform.childCount; i++)
                children.Add(instance.transform.GetChild(i));

            bool reparentedAny = false;
            foreach (var ch in children)
            {
                Transform target = FindNode(ch.name);
                if (target != null)
                {
                    ch.SetParent(target, false);
                    ch.localPosition = Vector3.zero;
                    ch.localRotation = Quaternion.identity;
                    ch.localScale = Vector3.one;
                    spawned.Add(ch.gameObject);
                    reparentedAny = true;
                }
            }

            if (reparentedAny)
            {
                UnityEngine.Object.Destroy(instance);
            }
            else
            {
                Transform fallback = FindNode("arm_unit_root") ?? FindNode("leg_unit_root") ?? CharacterRoot.transform;
                instance.transform.SetParent(fallback, false);
                spawned.Add(instance);
            }
        }

        private void AttachWeaponPart(GameObject prefab, string preferredNode, List<GameObject> spawned)
        {
            GameObject instance = UnityEngine.Object.Instantiate(prefab);
            instance.name = prefab.name;
            ApplyShaders(instance);

            Transform srcNode = instance.transform.Find("wep_R") ?? instance.transform.Find("wep_L");
            Transform dstNode = FindNode(preferredNode) ?? FindNode("wep_R") ?? FindNode("wep_L") ?? FindNode("Arm_R_4_hand") ?? CharacterRoot.transform;

            if (srcNode != null)
            {
                GameObject holder = new GameObject(prefab.name);
                holder.transform.SetParent(dstNode, false);
                holder.transform.localPosition = Vector3.zero;
                holder.transform.localRotation = Quaternion.identity;
                holder.transform.localScale = Vector3.one;

                var children = new List<Transform>();
                for (int i = 0; i < srcNode.childCount; i++)
                    children.Add(srcNode.GetChild(i));
                foreach (var ch in children)
                    ch.SetParent(holder.transform, false);

                UnityEngine.Object.Destroy(instance);
                spawned.Add(holder);
            }
            else
            {
                instance.transform.SetParent(dstNode, false);
                spawned.Add(instance);
            }
        }

        private void AttachAccessoryPart(GameObject prefab, List<GameObject> spawned)
        {
            GameObject instance = UnityEngine.Object.Instantiate(prefab);
            instance.name = prefab.name;
            ApplyShaders(instance);

            // Accessory prefab's first child is named after its target socket (e.g. acs_front, acs_top, acs_side_L, acs_side_R, Face_root, Body_3_bust)
            if (instance.transform.childCount > 0)
            {
                Transform socketChild = instance.transform.GetChild(0);
                Transform dstNode = FindNode(socketChild.name) ?? FindNode("acs_top") ?? FindNode("Face_root") ?? CharacterRoot.transform;

                GameObject holder = new GameObject(prefab.name);
                holder.transform.SetParent(dstNode, false);
                holder.transform.localPosition = Vector3.zero;
                holder.transform.localRotation = Quaternion.identity;
                holder.transform.localScale = Vector3.one;

                var children = new List<Transform>();
                for (int i = 0; i < socketChild.childCount; i++)
                    children.Add(socketChild.GetChild(i));
                foreach (var ch in children)
                    ch.SetParent(holder.transform, false);

                UnityEngine.Object.Destroy(instance);
                spawned.Add(holder);
            }
            else
            {
                Transform dstNode = FindNode("Face_root") ?? CharacterRoot.transform;
                instance.transform.SetParent(dstNode, false);
                spawned.Add(instance);
            }
        }

        /// <summary>
        /// Exact port of Core.Mesh.SkinMeshUtility.mergeSkeleton: recursively merges every missing bone
        /// and @opt_* socket from a gear prefab into the character's live skeleton while preserving
        /// exact native local transforms.
        /// </summary>
        private void MergeSkeletonRecursive(Transform dstParent, Transform srcParent, List<GameObject> spawned)
        {
            // Snapshot children since we may reparent some out of srcParent
            var srcChildren = new List<Transform>();
            for (int i = 0; i < srcParent.childCount; i++)
                srcChildren.Add(srcParent.GetChild(i));

            for (int i = 0; i < srcChildren.Count; i++)
            {
                Transform srcChild = srcChildren[i];
                if (srcChild == null) continue;

                Transform dstChild = dstParent.Find(srcChild.name);
                if (dstChild != null)
                {
                    // Update mecha_shin rest local transform when swapping between different bottom gears
                    if (srcChild.name == "Leg_L_mecha_shin" || srcChild.name == "Leg_R_mecha_shin")
                    {
                        dstChild.localPosition = srcChild.localPosition;
                        dstChild.localRotation = srcChild.localRotation;
                        dstChild.localScale = srcChild.localScale;
                    }
                    MergeSkeletonRecursive(dstChild, srcChild, spawned);
                }
                else
                {
                    // Missing bone/socket in chr1 (e.g. Leg_L_mecha_shin, @opt_leg_L_thigh, arm_unit_root, custom wings):
                    // reparent directly onto chr1's live parent bone preserving exact rest local transform!
                    Vector3 lp = srcChild.localPosition;
                    Quaternion lr = srcChild.localRotation;
                    Vector3 ls = srcChild.localScale;

                    srcChild.SetParent(dstParent, false);
                    srcChild.localPosition = lp;
                    srcChild.localRotation = lr;
                    srcChild.localScale = ls;

                    _boneMap[srcChild.name] = srcChild;
                    // Track newly added @opt_* and custom gear bones for cleanup on RemoveCategory
                    if (srcChild.name != "Leg_L_mecha_shin" && srcChild.name != "Leg_R_mecha_shin" &&
                        srcChild.name != "arm_unit_root" && srcChild.name != "leg_unit_root")
                    {
                        spawned.Add(srcChild.gameObject);
                    }
                }
            }
        }

        private void ApplyShaders(GameObject root)
        {
            if (root == null) return;

            bool isOpenGLCore = SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.OpenGLCore;
            var fixedMats = new HashSet<Material>();

            // 1. Use RelocatedSkinMeshPrefab's exact shader name list when available
            foreach (var rmp in root.GetComponentsInChildren<RelocatedSkinMeshPrefab>(true))
            {
                if (rmp.AllMaterials == null || rmp.AllMaterialShaders == null)
                    continue;
                int count = Mathf.Min(rmp.AllMaterials.Length, rmp.AllMaterialShaders.Length);
                for (int i = 0; i < count; i++)
                {
                    Material mat = rmp.AllMaterials[i];
                    string shName = rmp.AllMaterialShaders[i];
                    if (mat == null || string.IsNullOrEmpty(shName))
                        continue;
                    Shader sh = _bundles.FindShader(shName);
                    if (sh != null)
                    {
                        mat.shader = sh;
                        fixedMats.Add(mat);
                    }
                }
            }

            // 2. Ensure ALL Renderer materials get a DX11/GLCore-compatible shader (fixes GLCore-only bundled shaders on DX11)
            foreach (var rend in root.GetComponentsInChildren<Renderer>(true))
            {
                var mats = rend.sharedMaterials;
                for (int i = 0; i < mats.Length; i++)
                {
                    Material mat = mats[i];
                    if (mat == null) continue;

                    if (!fixedMats.Contains(mat))
                    {
                        string currName = mat.shader != null ? mat.shader.name : string.Empty;
                        bool needsReplace = mat.shader == null
                                         || currName == "Hidden/InternalErrorShader"
                                         || !mat.shader.isSupported
                                         || (!isOpenGLCore && !currName.StartsWith("AgaViewer/", StringComparison.Ordinal));

                        if (needsReplace)
                        {
                            string hint = currName;
                            if (string.IsNullOrEmpty(hint) || hint == "Hidden/InternalErrorShader")
                            {
                                // Infer shader type from AGA material naming conventions
                                string mn = mat.name.ToLowerInvariant();
                                if (mn.StartsWith("xx_") || mn.Contains("eyebrow"))
                                    hint = "Alice/Alice_Toon_Line_01_Eyebrows";
                                else if (mn.Contains("_mc_") || mn.Contains("matcap"))
                                    hint = "Alice/Alice_Toon_Line_01_Matcap_Home";
                                else if (mn.Contains("alpha") || mn.Contains("glass"))
                                    hint = "Alice/Alice_Toon_01_Alpha";
                                else
                                    hint = "Alice/Alice_Toon_Line_01_Home";
                            }

                            Shader sh = _bundles.FindShader(hint);
                            if (sh != null)
                                mat.shader = sh;
                        }
                        fixedMats.Add(mat);
                    }

                    // Ensure _AmbientColor is not completely black if stage lighting wasn't initialized
                    if (mat.HasProperty("_AmbientColor") && mat.GetColor("_AmbientColor").maxColorComponent < 0.01f)
                        mat.SetColor("_AmbientColor", Color.white);
                }
            }
        }

        private void RebuildBoneMap()
        {
            _boneMap.Clear();
            if (CharacterRoot == null) return;

            foreach (var tr in CharacterRoot.GetComponentsInChildren<Transform>(true))
            {
                if (!_boneMap.ContainsKey(tr.name))
                    _boneMap[tr.name] = tr;
            }
        }

        private Transform FindNode(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (_boneMap.TryGetValue(name, out Transform tr) && tr != null)
                return tr;
            return null;
        }

        private static void EnableOffscreenSkinning(GameObject root)
        {
            if (root == null) return;
            foreach (var smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr != null)
                    smr.updateWhenOffscreen = true;
            }
        }

        private void RefreshFaceRenderer()
        {
            FaceRenderer = null;
            if (CharacterRoot == null) return;

            // Prefer the active SkinnedMeshRenderer with the most blendshapes (mesh_face_hom has 19)
            int bestScore = -1;
            foreach (var smr in CharacterRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr == null || smr.sharedMesh == null) continue;
                int bs = smr.sharedMesh.blendShapeCount;
                if (bs <= 0) continue;
                int score = bs + (smr.gameObject.activeInHierarchy ? 1000 : 0);
                if (score > bestScore)
                {
                    bestScore = score;
                    FaceRenderer = smr;
                }
            }
        }

        private void SetCurrentSlot(PartCategory cat, IndexedPart part)
        {
            switch (cat)
            {
                case PartCategory.Body: CurrentBody = part; break;
                case PartCategory.Face: CurrentFace = part; break;
                case PartCategory.Hair: CurrentHair = part; break;
                case PartCategory.TopGear: CurrentTopGear = part; break;
                case PartCategory.BottomGear: CurrentBottomGear = part; break;
                case PartCategory.ShotWeapon: CurrentShotWeapon = part; break;
                case PartCategory.MeleeWeapon: CurrentMeleeWeapon = part; break;
                case PartCategory.Accessory: CurrentAccessory = part; break;
            }
        }

        private IEnumerator LoadPrefabAsync(IndexedPart part, Action<GameObject> onLoaded)
        {
            AssetBundle bundle = null;
            yield return _bundles.LoadBundleAsync(part.bundleFile, persistent: false, b => bundle = b);
            if (bundle == null)
            {
                onLoaded?.Invoke(null);
                yield break;
            }

            var req = bundle.LoadAssetAsync<GameObject>(part.assetPath);
            yield return req;
            onLoaded?.Invoke(req.asset as GameObject);
        }

        public void ClearAll()
        {
            foreach (var list in _attachedParts.Values)
            {
                foreach (var go in list)
                    if (go != null) UnityEngine.Object.Destroy(go);
            }
            _attachedParts.Clear();
            _bodyArmMeshes.Clear();
            _bodyLegMeshes.Clear();
            _boneMap.Clear();

            if (_dynamicGenericAvatar != null)
            {
                UnityEngine.Object.Destroy(_dynamicGenericAvatar);
                _dynamicGenericAvatar = null;
            }

            if (CharacterRoot != null)
            {
                UnityEngine.Object.Destroy(CharacterRoot);
                CharacterRoot = null;
            }

            AliceAvatar = null;
            Animator = null;
            FaceRenderer = null;
            CurrentBody = CurrentFace = CurrentHair = CurrentTopGear = CurrentBottomGear = CurrentShotWeapon = CurrentMeleeWeapon = CurrentAccessory = null;
        }
    }
}
