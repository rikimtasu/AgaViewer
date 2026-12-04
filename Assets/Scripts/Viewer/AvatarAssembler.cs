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
        public const int MaxAccessorySlots = 4;

        private readonly AssetBundleManager _bundles;
        private readonly AgaCatalog _catalog;

        private readonly Dictionary<string, Transform> _boneMap = new Dictionary<string, Transform>(StringComparer.Ordinal);
        private readonly Dictionary<PartCategory, List<GameObject>> _attachedParts = new Dictionary<PartCategory, List<GameObject>>();
        private readonly IndexedPart[] _accessorySlots = new IndexedPart[MaxAccessorySlots];
        private readonly List<GameObject>[] _attachedAccessorySlots = new List<GameObject>[MaxAccessorySlots];
        private readonly List<GameObject> _bodyArmMeshes = new List<GameObject>();
        private readonly List<GameObject> _bodyLegMeshes = new List<GameObject>();
        private readonly List<GameObject> _gearSkillPropObjects = new List<GameObject>();
        private readonly List<Animator> _topGearAnimators = new List<Animator>();
        private readonly List<Animator> _bottomGearAnimators = new List<Animator>();
        private bool _topGearHasArmMesh;
        private bool _bottomGearHasLegMesh;

        public GameObject CharacterRoot { get; private set; }
        public AliceAvatar AliceAvatar { get; private set; }
        public Animator Animator { get; private set; }
        public Avatar GenericAvatar { get; private set; }
        public Avatar HumanoidAvatar => _bundles.HumanoidAvatar;
        private Avatar _dynamicGenericAvatar;
        public SkinnedMeshRenderer FaceRenderer { get; private set; }
        public GameObject HomeFaceObject { get; private set; }
        private readonly List<GameObject> _btlFaceObjects = new List<GameObject>();
        public IReadOnlyList<GameObject> BattleFaceObjects => _btlFaceObjects;
        public AvatarDisplayMode DisplayMode { get; private set; } = AvatarDisplayMode.Home;
        public bool UseBlendShapeFaceInBattle { get; set; } = true;
        public bool ShowGearSkillProps { get; set; } = false;
        public bool TopGearOpen { get; private set; } = false;
        public bool BottomGearOpen { get; private set; } = false;
        public bool HasTopGearToggle => _topGearAnimators.Count > 0;
        public bool HasBottomGearToggle => _bottomGearAnimators.Count > 0;

        public sealed class GearRecolorSettings
        {
            public bool Enabled;
            // AGA CS 4-channel custom color (A=Main, B=Sub, C=Frame, D=Glow; alpha = channel strength 0..1)
            public Color ColorA = new Color(1f, 1f, 1f, 0.85f);
            public Color ColorB = new Color(0.85f, 0.25f, 0.35f, 0f);
            public Color ColorC = new Color(0.20f, 0.22f, 0.26f, 0f);
            public Color ColorD = new Color(0.18f, 0.78f, 1.00f, 0f);
            public int Finish = 0;             // 0=Matte (000-259), 1=Glossy (260-519), 2=Metallic (520-524)
            public float HueShift = 0.0f;      // -180..+180 degrees
            public float Saturation = 1.0f;    // 0..2
            public float Brightness = 1.0f;    // 0.4..1.6
            public bool ProtectSkin = true;

            public void Reset()
            {
                Enabled = false;
                ColorA = new Color(1f, 1f, 1f, 0.85f);
                ColorB = new Color(0.85f, 0.25f, 0.35f, 0f);
                ColorC = new Color(0.20f, 0.22f, 0.26f, 0f);
                ColorD = new Color(0.18f, 0.78f, 1.00f, 0f);
                Finish = 0;
                HueShift = 0.0f;
                Saturation = 1.0f;
                Brightness = 1.0f;
                ProtectSkin = true;
            }

            public void CopyFrom(GearRecolorSettings other)
            {
                if (other == null) return;
                Enabled = other.Enabled;
                ColorA = other.ColorA;
                ColorB = other.ColorB;
                ColorC = other.ColorC;
                ColorD = other.ColorD;
                Finish = other.Finish;
                HueShift = other.HueShift;
                Saturation = other.Saturation;
                Brightness = other.Brightness;
                ProtectSkin = other.ProtectSkin;
            }
        }

        public GearRecolorSettings ShotWeaponPaint { get; } = new GearRecolorSettings();
        public GearRecolorSettings MeleeWeaponPaint { get; } = new GearRecolorSettings();
        public GearRecolorSettings TopGearPaint { get; } = new GearRecolorSettings();
        public GearRecolorSettings BottomGearPaint { get; } = new GearRecolorSettings();
        private readonly MaterialPropertyBlock _gearPaintMpb = new MaterialPropertyBlock();

        public IndexedPart CurrentBody { get; private set; }
        public IndexedPart CurrentFace { get; private set; }
        public IndexedPart CurrentHair { get; private set; }
        public IndexedPart CurrentTopGear { get; private set; }
        public IndexedPart CurrentBottomGear { get; private set; }
        public IndexedPart CurrentShotWeapon { get; private set; }
        public IndexedPart CurrentMeleeWeapon { get; private set; }
        public IndexedPart CurrentAccessory
        {
            get
            {
                for (int i = 0; i < MaxAccessorySlots; i++)
                    if (_accessorySlots[i] != null) return _accessorySlots[i];
                return null;
            }
        }
        public IReadOnlyList<IndexedPart> AccessorySlots => _accessorySlots;

        public sealed class AccessoryTransformOffset
        {
            public Vector3 Position = Vector3.zero;
            public Vector3 Rotation = Vector3.zero;
            public float Scale = 1f;

            public void Reset()
            {
                Position = Vector3.zero;
                Rotation = Vector3.zero;
                Scale = 1f;
            }
        }

        private readonly AccessoryTransformOffset[] _accessoryOffsets =
        {
            new AccessoryTransformOffset(),
            new AccessoryTransformOffset(),
            new AccessoryTransformOffset(),
            new AccessoryTransformOffset()
        };

        public AccessoryTransformOffset GetAccessoryOffset(int slotIndex)
        {
            if (slotIndex < 0 || slotIndex >= MaxAccessorySlots) return null;
            return _accessoryOffsets[slotIndex];
        }

        public void ApplyAccessoryOffset(int slotIndex)
        {
            if (slotIndex < 0 || slotIndex >= MaxAccessorySlots) return;
            var list = _attachedAccessorySlots[slotIndex];
            if (list == null) return;
            var off = _accessoryOffsets[slotIndex];
            Vector3 sc = Vector3.one * Mathf.Clamp(off.Scale, 0.25f, 2.5f);
            Quaternion rot = Quaternion.Euler(off.Rotation);
            for (int i = 0; i < list.Count; i++)
            {
                var go = list[i];
                if (go == null) continue;
                go.transform.localPosition = off.Position;
                go.transform.localRotation = rot;
                go.transform.localScale = sc;
            }
        }

        public IndexedPart GetAccessorySlot(int slotIndex)
        {
            return (slotIndex >= 0 && slotIndex < MaxAccessorySlots) ? _accessorySlots[slotIndex] : null;
        }

        public int FindAccessorySlotIndex(string partId)
        {
            if (string.IsNullOrEmpty(partId)) return -1;
            for (int i = 0; i < MaxAccessorySlots; i++)
            {
                if (_accessorySlots[i] != null && string.Equals(_accessorySlots[i].partId, partId, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        public int EquippedAccessoryCount
        {
            get
            {
                int c = 0;
                for (int i = 0; i < MaxAccessorySlots; i++)
                    if (_accessorySlots[i] != null) c++;
                return c;
            }
        }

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

            // Kick off Body + Face + Hair bundle streaming concurrently across Unity's worker threads
            IndexedPart bestFace = autoLoadFaceAndHair ? _catalog.FindBestFaceForBody(bodyPart) : null;
            IndexedPart bestHair = autoLoadFaceAndHair ? _catalog.FindBestHairForBody(bodyPart) : null;
            _bundles.PrefetchBundle(bodyPart.bundleFile);
            if (bestFace != null) _bundles.PrefetchBundle(bestFace.bundleFile);
            if (bestHair != null) _bundles.PrefetchBundle(bestHair.bundleFile);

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

            // Defer bone/avatar finalization until Body + Face + Hair are all attached (single-pass rebuild!)
            if (bestFace != null)
                yield return AttachPartInternalAsync(bestFace, deferFinalize: true, onStatus);
            if (bestHair != null)
                yield return AttachPartInternalAsync(bestHair, deferFinalize: true, onStatus);

            RebuildBoneMap();
            mechaSync.Bind(_boneMap);
            ApplyDisplayMode(DisplayMode);
            RefreshFaceRenderer();
            RebuildGenericAvatar();
            EnsureAvatarRig(DisplayMode == AvatarDisplayMode.Home);
            RefreshPhysics();
            OnAvatarChanged?.Invoke();
            onStatus?.Invoke($"Loaded {bodyPart.displayName}");
        }

        public void RefreshPhysics()
        {
            if (CharacterRoot == null) return;
            var bodies = CharacterRoot.GetComponentsInChildren<PhysBone.Body>(true);
            if (bodies == null || bodies.Length == 0)
            {
                Transform host = (_boneMap != null && _boneMap.TryGetValue("center", out Transform centerTr) && centerTr != null)
                    ? centerTr
                    : CharacterRoot.transform;
                var added = host.gameObject.AddComponent<PhysBone.Body>();
                added.RefreshChains();
                return;
            }
            foreach (var b in bodies)
            {
                if (b != null)
                    b.RefreshChains();
            }
        }

        public void ResetPhysics()
        {
            if (CharacterRoot == null) return;
            foreach (var b in CharacterRoot.GetComponentsInChildren<PhysBone.Body>(true))
            {
                if (b != null)
                    b.ResetPhysics();
            }
        }

        public Transform FindBone(string boneName)
        {
            if (string.IsNullOrEmpty(boneName)) return CharacterRoot != null ? CharacterRoot.transform : null;
            if (_boneMap != null && _boneMap.TryGetValue(boneName, out Transform hit) && hit != null)
                return hit;
            if (CharacterRoot == null) return null;
            foreach (var t in CharacterRoot.GetComponentsInChildren<Transform>(true))
            {
                if (string.Equals(t.name, boneName, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
            return CharacterRoot.transform;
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
            if (part != null && part.category == PartCategory.Accessory)
                return AttachAccessoryToSlotAsync(part, 0, onStatus);
            return AttachPartInternalAsync(part, deferFinalize: false, onStatus);
        }

        public IEnumerator AttachAccessoryToSlotAsync(IndexedPart part, int slotIndex, Action<string> onStatus = null)
        {
            if (CharacterRoot == null || part == null)
                yield break;

            int slot = Mathf.Clamp(slotIndex, 0, MaxAccessorySlots - 1);
            RemoveAccessorySlot(slot, notify: false);

            onStatus?.Invoke($"Attaching Acc #{slot + 1}: {part.partId}...");
            _bundles.PrefetchBundle(part.bundleFile);

            GameObject prefab = null;
            yield return LoadPrefabAsync(part, p => prefab = p);
            if (prefab == null)
            {
                onStatus?.Invoke($"Failed to load {part.partId}");
                yield break;
            }

            var spawned = new List<GameObject>();
            _attachedAccessorySlots[slot] = spawned;
            _accessorySlots[slot] = part;
            _accessoryOffsets[slot].Reset();

            AttachMultiSocketPart(prefab, "acs_top", spawned);
            RebuildBoneMap();

            foreach (var go in spawned)
            {
                if (go == null) continue;
                ApplyShaders(go);
                EnableOffscreenSkinning(go);
                foreach (var rsm in go.GetComponentsInChildren<RelocatedSkinMeshObj>(true))
                    rsm.RebindTo(_boneMap, CharacterRoot.transform);
            }

            ApplyDisplayMode(DisplayMode);
            RebuildGenericAvatar();
            if (Animator != null)
            {
                bool keepHuman = Animator.avatar != null && Animator.avatar.isHuman;
                EnsureAvatarRig(keepHuman);
            }
            RefreshPhysics();
            OnAvatarChanged?.Invoke();
            onStatus?.Invoke($"Equipped Acc #{slot + 1}: {part.displayName}");
        }

        public void RemoveAccessorySlot(int slotIndex, bool notify = true)
        {
            if (slotIndex < 0 || slotIndex >= MaxAccessorySlots) return;
            var list = _attachedAccessorySlots[slotIndex];
            if (list != null)
            {
                foreach (var go in list)
                {
                    if (go != null)
                    {
                        _gearSkillPropObjects.Remove(go);
                        UnityEngine.Object.Destroy(go);
                    }
                }
                list.Clear();
                _attachedAccessorySlots[slotIndex] = null;
            }
            _accessorySlots[slotIndex] = null;
            _accessoryOffsets[slotIndex].Reset();

            if (notify && CharacterRoot != null)
            {
                ApplyDisplayMode(DisplayMode);
                RefreshPhysics();
                OnAvatarChanged?.Invoke();
            }
        }

        public void ClearAllAccessories(bool notify = true)
        {
            for (int i = 0; i < MaxAccessorySlots; i++)
                RemoveAccessorySlot(i, notify: false);
            if (notify && CharacterRoot != null)
            {
                ApplyDisplayMode(DisplayMode);
                RefreshPhysics();
                OnAvatarChanged?.Invoke();
            }
        }

        private IEnumerator AttachPartInternalAsync(IndexedPart part, bool deferFinalize, Action<string> onStatus)
        {
            if (CharacterRoot == null)
                yield break;

            if (part == null)
                yield break;

            if (!deferFinalize)
                RemoveCategory(part.category);

            onStatus?.Invoke($"Attaching {part.category}: {part.partId}...");

            // Prefetch optional companion bundle concurrently for Top/Bottom gear
            IndexedPart opt = (part.category == PartCategory.TopGear || part.category == PartCategory.BottomGear)
                ? _catalog.FindOptionalPart(part)
                : null;
            _bundles.PrefetchBundle(part.bundleFile);
            if (opt != null) _bundles.PrefetchBundle(opt.bundleFile);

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
                    RebuildBoneMap();
                    if (opt != null)
                    {
                        GameObject optPrefab = null;
                        yield return LoadPrefabAsync(opt, p => optPrefab = p);
                        if (optPrefab != null)
                            AttachGearOptionPart(optPrefab, part.category, spawned);
                    }
                    break;
                case PartCategory.ShotWeapon:
                    AttachMultiSocketPart(prefab, "wep_R", spawned);
                    break;
                case PartCategory.MeleeWeapon:
                    AttachMultiSocketPart(prefab, "wep_R", spawned);
                    break;
                case PartCategory.Accessory:
                    AttachMultiSocketPart(prefab, "acs_top", spawned);
                    break;
                case PartCategory.SpGear:
                case PartCategory.Vernier:
                    AttachMultiSocketPart(prefab, "center", spawned);
                    break;
                default:
                    AttachSimpleToNode(prefab, "center", spawned, applyFaceScale: false);
                    break;
            }

            if (!deferFinalize)
                RebuildBoneMap();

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

            if (deferFinalize)
                yield break;

            var mechaSync = CharacterRoot.GetComponent<MechaBoneSync>();
            if (mechaSync != null)
                mechaSync.Bind(_boneMap);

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
            RefreshPhysics();
            OnAvatarChanged?.Invoke();
            onStatus?.Invoke($"Attached {part.displayName}");
        }

        public void RemoveCategory(PartCategory category)
        {
            if (category == PartCategory.Accessory)
            {
                ClearAllAccessories(notify: true);
                return;
            }

            if (_attachedParts.TryGetValue(category, out var list))
            {
                foreach (var go in list)
                {
                    if (go != null)
                    {
                        _gearSkillPropObjects.Remove(go);
                        UnityEngine.Object.Destroy(go);
                    }
                }
                list.Clear();
                _attachedParts.Remove(category);
            }

            SetCurrentSlot(category, null);
            if (category == PartCategory.TopGear)
            {
                _topGearHasArmMesh = false;
                _topGearAnimators.Clear();
                TopGearOpen = false;
            }
            else if (category == PartCategory.BottomGear)
            {
                _bottomGearHasLegMesh = false;
                _bottomGearAnimators.Clear();
                BottomGearOpen = false;
            }
            if (category == PartCategory.Face)
            {
                FaceRenderer = null;
                HomeFaceObject = null;
                _btlFaceObjects.Clear();
            }

            if (CharacterRoot != null)
            {
                ApplyDisplayMode(DisplayMode);
                RefreshPhysics();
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

        /// <summary>
        /// Switches only the face mesh rig between the 19-BlendShape Home face (mesh_face_hom)
        /// and the native low-poly Battle swap faces (mesh_face_01_btl / 02_btl / 03_btl).
        /// When using mesh_face_hom in Battle Mode, keeps _btl face GameObjects alive with Renderer.enabled=false
        /// so Battle AnimationClips' m_IsActive curves can still be sampled as live expression signals!
        /// </summary>
        public void SetFaceRigMode(bool useHomeBlendShapeFace)
        {
            if (CharacterRoot == null) return;
            RefreshFaceRenderer();

            if (HomeFaceObject != null)
            {
                HomeFaceObject.SetActive(useHomeBlendShapeFace);
                var hr = HomeFaceObject.GetComponent<Renderer>();
                if (hr != null) hr.enabled = useHomeBlendShapeFace;
            }

            for (int i = 0; i < _btlFaceObjects.Count; i++)
            {
                var go = _btlFaceObjects[i];
                if (go == null) continue;
                var r = go.GetComponent<Renderer>();
                if (useHomeBlendShapeFace)
                {
                    // Keep Renderer disabled (zero z-fighting!) while allowing Battle AnimationClips to toggle activeSelf
                    if (r != null) r.enabled = false;
                    go.SetActive(false);
                }
                else
                {
                    if (r != null) r.enabled = true;
                    string lower = go.name.ToLowerInvariant();
                    go.SetActive(lower.StartsWith("mesh_face_01") || (_btlFaceObjects.Count == 1));
                }
            }
        }

        /// <summary>
        /// When both a Shot Weapon and a Melee Weapon are equipped simultaneously (sharing wep_R/wep_L),
        /// toggles visibility to match the active combat animation (Shot vs Melee). If only one weapon
        /// is equipped, it always stays visible.
        /// </summary>
        public void SyncWeaponVisibilityForClip(bool isShotClip, bool isMeleeClip)
        {
            bool hasShot = _attachedParts.TryGetValue(PartCategory.ShotWeapon, out var shotList) && shotList.Count > 0;
            bool hasMelee = _attachedParts.TryGetValue(PartCategory.MeleeWeapon, out var meleeList) && meleeList.Count > 0;
            if (!hasShot || !hasMelee)
            {
                if (hasShot) foreach (var g in shotList) if (g != null) g.SetActive(true);
                if (hasMelee) foreach (var g in meleeList) if (g != null) g.SetActive(true);
                return;
            }

            if (isMeleeClip && !isShotClip)
            {
                foreach (var g in shotList) if (g != null) g.SetActive(false);
                foreach (var g in meleeList) if (g != null) g.SetActive(true);
            }
            else if (isShotClip && !isMeleeClip)
            {
                foreach (var g in shotList) if (g != null) g.SetActive(true);
                foreach (var g in meleeList) if (g != null) g.SetActive(false);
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
                {
                    r.enabled = true;
                    r.gameObject.SetActive(true);
                }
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
                    // Keep high-detail mesh_face_hom active in Battle Mode so all 19 facial BlendShapes work
                    // while muting _btl face renderers (zero z-fighting, still allowing Battle clips to drive activeSelf)
                    if (UseBlendShapeFaceInBattle && lower == "mesh_face_hom")
                    {
                        r.enabled = true;
                        r.gameObject.SetActive(true);
                        continue;
                    }
                    if (UseBlendShapeFaceInBattle && lower.StartsWith("mesh_face_") && lower.EndsWith("_btl"))
                    {
                        r.enabled = false;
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

            // 4. Hide base body's arm/leg battle meshes ONLY when equipped TopGear/BottomGear actually provides replacement arm/leg meshes
            // (30+ floating/shoulder Top Gears like arm1_277_01_001 have no arm replacement mesh and must keep the actress's arms visible!)
            bool hideBodyArms = CurrentTopGear != null && _topGearHasArmMesh;
            bool hideBodyLegs = CurrentBottomGear != null && _bottomGearHasLegMesh;

            if (!isHome)
            {
                foreach (var go in _bodyArmMeshes)
                    if (go != null) go.SetActive(!hideBodyArms);
                foreach (var go in _bodyLegMeshes)
                    if (go != null) go.SetActive(!hideBodyLegs);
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

            // 5. Keep skill-summoned hand weapons / temporary gear skill props (e.g. @opt_leg_hand_R, @opt_arm_hand,
            // @opt_leg_ball, sp_eff) hidden by default so Bottom/Top Gear displays only the gear itself unless toggled on
            for (int i = _gearSkillPropObjects.Count - 1; i >= 0; i--)
            {
                var prop = _gearSkillPropObjects[i];
                if (prop == null)
                {
                    _gearSkillPropObjects.RemoveAt(i);
                    continue;
                }
                if (!ShowGearSkillProps || isHome)
                    prop.SetActive(false);
            }

            // 6. Re-sync Top/Bottom Gear Open/Close states after Battle mode re-enables gear GameObjects
            if (!isHome)
            {
                if (TopGearOpen && _topGearAnimators.Count > 0)
                    DriveGearAnimators(_topGearAnimators, true, isTop: true, instant: true);
                if (BottomGearOpen && _bottomGearAnimators.Count > 0)
                    DriveGearAnimators(_bottomGearAnimators, true, isTop: false, instant: true);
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

            bool hasMainMesh = instance.GetComponentInChildren<Renderer>(true) != null;
            if (part.category == PartCategory.TopGear)
                _topGearHasArmMesh = hasMainMesh;
            else if (part.category == PartCategory.BottomGear)
                _bottomGearHasLegMesh = hasMainMesh;

            Transform gearCenter = instance.transform.Find("center");
            Transform charCenter = FindNode("center");
            if (gearCenter != null)
            {
                // Capture exact bind-pose offsets from the gear's own skeleton BEFORE merging into CharacterRoot
                CaptureMechaShinRestOffsets(gearCenter);
                CaptureGearUnitRestOffsets(gearCenter);

                // Exact port of SkinMeshUtility.mergeSkeleton: recursively merge ALL missing bones & @opt_* sockets
                if (charCenter != null)
                    MergeSkeletonRecursive(charCenter, gearCenter, spawned);

                // Remove the remaining duplicate static skeleton under gearCenter if it contains no Renderers
                if (gearCenter.GetComponentInChildren<Renderer>(true) == null)
                    UnityEngine.Object.Destroy(gearCenter.gameObject);
            }

            spawned.Add(instance);
        }

        private void CaptureGearUnitRestOffsets(Transform gearCenter)
        {
            var mechaSync = CharacterRoot.GetComponent<MechaBoneSync>();
            if (mechaSync == null || gearCenter == null) return;

            Transform gearBust = null, gearArmUnit = null;
            Transform gearHip = null, gearLegUnit = null;
            foreach (var tr in gearCenter.GetComponentsInChildren<Transform>(true))
            {
                if (tr.name == "Body_3_bust") gearBust = tr;
                else if (tr.name == "arm_unit_root") gearArmUnit = tr;
                else if (tr.name == "Body_1_hip") gearHip = tr;
                else if (tr.name == "leg_unit_root") gearLegUnit = tr;
            }

            if (gearBust != null && gearArmUnit != null && !gearArmUnit.IsChildOf(gearBust))
            {
                Vector3 relPos = gearBust.InverseTransformPoint(gearArmUnit.position);
                Quaternion relRot = Quaternion.Inverse(gearBust.rotation) * gearArmUnit.rotation;
                mechaSync.SetArmUnitRestOffset(relPos, relRot);
            }

            if (gearHip != null && gearLegUnit != null && !gearLegUnit.IsChildOf(gearHip))
            {
                Vector3 relPos = gearHip.InverseTransformPoint(gearLegUnit.position);
                Quaternion relRot = Quaternion.Inverse(gearHip.rotation) * gearLegUnit.rotation;
                mechaSync.SetLegUnitRestOffset(relPos, relRot);
            }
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

        private static bool IsGearSkillPropSocket(string socketName)
        {
            if (string.IsNullOrEmpty(socketName)) return false;
            string lower = socketName.ToLowerInvariant();
            // Skill-summoned hand weapons / orbs / FX placeholders inside arm1_*_opt and leg1_*_opt
            return lower.Contains("_hand") ||
                   lower.EndsWith("_ball") ||
                   lower == "sp_eff" ||
                   lower.StartsWith("sp_eff_");
        }

        public void SetTopGearOpen(bool open, bool instant = false)
        {
            TopGearOpen = open;
            DriveGearAnimators(_topGearAnimators, open, isTop: true, instant: instant);
        }

        public void SetBottomGearOpen(bool open, bool instant = false)
        {
            BottomGearOpen = open;
            DriveGearAnimators(_bottomGearAnimators, open, isTop: false, instant: instant);
        }

        private static bool TrySetTrigger(Animator anim, string paramName)
        {
            foreach (var p in anim.parameters)
            {
                if (p.type == AnimatorControllerParameterType.Trigger && p.name == paramName)
                {
                    anim.SetTrigger(paramName);
                    return true;
                }
            }
            return false;
        }

        private static void TryResetTrigger(Animator anim, string paramName)
        {
            foreach (var p in anim.parameters)
            {
                if (p.type == AnimatorControllerParameterType.Trigger && p.name == paramName)
                {
                    anim.ResetTrigger(paramName);
                    return;
                }
            }
        }

        private static void DriveGearAnimators(List<Animator> animators, bool open, bool isTop, bool instant)
        {
            string p = isTop ? "k" : "l";
            string closedIdle = p + "01";
            string openTrans = p + "02";
            string openIdle = p + "03";
            string closeTrans = p + "04";

            for (int i = animators.Count - 1; i >= 0; i--)
            {
                Animator anim = animators[i];
                if (anim == null || anim.runtimeAnimatorController == null)
                {
                    animators.RemoveAt(i);
                    continue;
                }
                if (!anim.gameObject.activeInHierarchy) continue;

                anim.enabled = true;
                anim.speed = 1f;
                TryResetTrigger(anim, "on");
                TryResetTrigger(anim, "off");

                if (open)
                {
                    if (instant)
                    {
                        if (anim.HasState(0, Animator.StringToHash(openIdle)))
                            anim.Play(openIdle, 0, 0f);
                        else if (anim.HasState(0, Animator.StringToHash("moveBlendTree")))
                            anim.Play("moveBlendTree", 0, 0f);
                        else if (anim.HasState(0, Animator.StringToHash(openTrans)))
                            anim.Play(openTrans, 0, 1f);
                    }
                    else
                    {
                        if (anim.HasState(0, Animator.StringToHash(openTrans)))
                            anim.CrossFade(openTrans, 0.05f, 0, 0f);
                        else if (!TrySetTrigger(anim, "on") && anim.HasState(0, Animator.StringToHash(openIdle)))
                            anim.Play(openIdle, 0, 0f);
                    }
                }
                else
                {
                    if (instant)
                    {
                        if (anim.HasState(0, Animator.StringToHash(closedIdle)))
                            anim.Play(closedIdle, 0, 0f);
                    }
                    else
                    {
                        if (anim.HasState(0, Animator.StringToHash(closeTrans)))
                            anim.CrossFade(closeTrans, 0.05f, 0, 0f);
                        else if (!TrySetTrigger(anim, "off") && anim.HasState(0, Animator.StringToHash(closedIdle)))
                            anim.Play(closedIdle, 0, 0f);
                    }
                }
            }
        }

        private void AttachGearOptionPart(GameObject optPrefab, PartCategory category, List<GameObject> spawned)
        {
            GameObject instance = UnityEngine.Object.Instantiate(optPrefab);
            instance.name = optPrefab.name;

            // Apply shaders before reparenting children away from the prefab root
            ApplyShaders(instance);

            var targetAnimList = category == PartCategory.TopGear ? _topGearAnimators
                               : category == PartCategory.BottomGear ? _bottomGearAnimators
                               : null;

            // Each direct child is named after its target socket (e.g. @opt_arm_L, @opt_arm_R, @opt_arm_L_arm,
            // @opt_leg_back, @opt_leg_L_thigh, @opt_leg_R_thigh, @opt_leg_L_mecha_shin)
            var children = new List<Transform>();
            for (int i = 0; i < instance.transform.childCount; i++)
                children.Add(instance.transform.GetChild(i));

            bool reparentedAny = false;
            foreach (var ch in children)
            {
                bool isSkillProp = IsGearSkillPropSocket(ch.name);
                bool hasLocalAnimator = ch.GetComponent<Animator>() != null || ch.GetComponent<Animation>() != null;
                Transform target = FindNode(ch.name);
                if (target != null)
                {
                    // Preserve GameObjects carrying a native gear AnimatorController (ctrl_arm1_* / ctrl_leg1_*)
                    // so Top/Bottom Gear Open/Close states (k01..k04 / l01..l04) animate properly!
                    if (!hasLocalAnimator && ch.GetComponent<Renderer>() == null && ch.childCount > 0)
                    {
                        var grandChildren = new List<Transform>(ch.childCount);
                        for (int c = 0; c < ch.childCount; c++)
                            grandChildren.Add(ch.GetChild(c));
                        foreach (var gc in grandChildren)
                        {
                            gc.SetParent(target, false);
                            spawned.Add(gc.gameObject);
                            if (isSkillProp)
                                _gearSkillPropObjects.Add(gc.gameObject);
                            RegisterGearAnimators(gc.gameObject, targetAnimList);
                        }
                        UnityEngine.Object.Destroy(ch.gameObject);
                    }
                    else
                    {
                        ch.SetParent(target, false);
                        ch.localPosition = Vector3.zero;
                        ch.localRotation = Quaternion.identity;
                        ch.localScale = Vector3.one;
                        spawned.Add(ch.gameObject);
                        if (isSkillProp)
                            _gearSkillPropObjects.Add(ch.gameObject);
                        RegisterGearAnimators(ch.gameObject, targetAnimList);
                    }
                    reparentedAny = true;
                }
            }

            if (reparentedAny)
            {
                UnityEngine.Object.Destroy(instance);
            }
            else
            {
                Transform fallback = CharacterRoot.transform;
                instance.transform.SetParent(fallback, false);
                instance.transform.localPosition = Vector3.zero;
                instance.transform.localRotation = Quaternion.identity;
                instance.transform.localScale = Vector3.one;
                spawned.Add(instance);
                RegisterGearAnimators(instance, targetAnimList);
            }

            // Re-apply current Open/Close preference if user already toggled it
            if (category == PartCategory.TopGear && TopGearOpen && _topGearAnimators.Count > 0)
                DriveGearAnimators(_topGearAnimators, true, isTop: true, instant: true);
            else if (category == PartCategory.BottomGear && BottomGearOpen && _bottomGearAnimators.Count > 0)
                DriveGearAnimators(_bottomGearAnimators, true, isTop: false, instant: true);
        }

        private static void RegisterGearAnimators(GameObject root, List<Animator> list)
        {
            if (root == null || list == null) return;
            foreach (var anim in root.GetComponentsInChildren<Animator>(true))
            {
                if (anim != null && anim.runtimeAnimatorController != null && !list.Contains(anim))
                    list.Add(anim);
            }
        }

        /// <summary>
        /// Universal multi-socket attachment matching Alice Gear Aegis's native prefab layout:
        /// Every direct child of a Weapon (shw1/fiw1), Accessory (acs1), SP Gear (spa1), or Vernier (ver1)
        /// prefab is named after its target skeleton socket (e.g. wep_R, wep_L, acs_top, acs_front, acs_hip,
        /// Arm_L_4_hand, Arm_R_4_hand, @opt_leg_L, @ver_01). Attaches ALL sockets properly — fixing right-hand
        /// 2H Swords/Hammers/Lances, dual-hand Pistols & Sword+Shield weapons, and multi-socket Accessories!
        /// </summary>
        private void AttachMultiSocketPart(GameObject prefab, string fallbackNodeName, List<GameObject> spawned)
        {
            GameObject instance = UnityEngine.Object.Instantiate(prefab);
            instance.name = prefab.name;
            ApplyShaders(instance);

            if (instance.transform.childCount == 0)
            {
                Transform fb = FindNode(fallbackNodeName) ?? FindNode("wep_R") ?? FindNode("Face_root") ?? CharacterRoot.transform;
                instance.transform.SetParent(fb, false);
                instance.transform.localPosition = Vector3.zero;
                instance.transform.localRotation = Quaternion.identity;
                instance.transform.localScale = Vector3.one;
                spawned.Add(instance);
                return;
            }

            var socketChildren = new List<Transform>(instance.transform.childCount);
            for (int i = 0; i < instance.transform.childCount; i++)
                socketChildren.Add(instance.transform.GetChild(i));

            bool attachedAny = false;
            for (int s = 0; s < socketChildren.Count; s++)
            {
                Transform socketChild = socketChildren[s];
                if (socketChild == null) continue;

                string sockName = socketChild.name;
                bool hasRenderers = socketChild.GetComponentInChildren<Renderer>(true) != null;

                // Skip empty non-visual helper sockets (e.g. ui, sp_eff, empty forearm stubs) when no child meshes exist
                if (socketChild.childCount == 0 && !hasRenderers)
                    continue;

                Transform dstNode = FindNode(sockName);
                if (dstNode == null)
                {
                    if (string.Equals(sockName, "wep_R", StringComparison.OrdinalIgnoreCase))
                        dstNode = FindNode("Arm_R_4_hand");
                    else if (string.Equals(sockName, "wep_L", StringComparison.OrdinalIgnoreCase))
                        dstNode = FindNode("Arm_L_4_hand");
                }
                if (dstNode == null)
                {
                    // Don't dump unknown marker nodes like "sp_eff" or "ui" onto fallback if they have no renderers
                    if (!hasRenderers) continue;
                    dstNode = FindNode(fallbackNodeName) ?? FindNode("wep_R") ?? FindNode("Face_root") ?? CharacterRoot.transform;
                }

                GameObject holder = new GameObject($"{prefab.name}_{sockName}");
                holder.transform.SetParent(dstNode, false);
                holder.transform.localPosition = Vector3.zero;
                holder.transform.localRotation = Quaternion.identity;
                holder.transform.localScale = Vector3.one;

                var grandChildren = new List<Transform>(socketChild.childCount);
                for (int c = 0; c < socketChild.childCount; c++)
                    grandChildren.Add(socketChild.GetChild(c));
                for (int c = 0; c < grandChildren.Count; c++)
                    grandChildren[c].SetParent(holder.transform, false);

                spawned.Add(holder);
                attachedAny = true;
            }

            if (attachedAny)
            {
                UnityEngine.Object.Destroy(instance);
            }
            else
            {
                Transform fb = FindNode(fallbackNodeName) ?? FindNode("wep_R") ?? FindNode("Face_root") ?? CharacterRoot.transform;
                instance.transform.SetParent(fb, false);
                instance.transform.localPosition = Vector3.zero;
                instance.transform.localRotation = Quaternion.identity;
                instance.transform.localScale = Vector3.one;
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
                    // Update gear unit / mecha_shin / @opt_* socket rest local transforms when swapping between different gears
                    if (srcChild.name == "Leg_L_mecha_shin" || srcChild.name == "Leg_R_mecha_shin" ||
                        srcChild.name == "arm_unit_root" || srcChild.name == "leg_unit_root" ||
                        srcChild.name.StartsWith("@opt_", StringComparison.OrdinalIgnoreCase))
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

                    // Register srcChild AND all of its descendant sockets (e.g. arm_unit_root/@opt_arm_L, @opt_arm_R)
                    foreach (var desc in srcChild.GetComponentsInChildren<Transform>(true))
                    {
                        if (!_boneMap.ContainsKey(desc.name))
                            _boneMap[desc.name] = desc;
                    }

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
                        string currLower = currName.ToLowerInvariant();

                        // Properly fix energy/glow/particle VFX materials attached to gears, weapons, and accessories
                        if (currLower.Contains("fx_standard") || currLower.Contains("eff_") ||
                            currLower.Contains("distortionplane") || currLower.Contains("particles/") ||
                            rend is ParticleSystemRenderer || rend is TrailRenderer || rend is LineRenderer)
                        {
                            AnimationEffectPlayer.FixFxMaterial(mat, _bundles, rend);
                            fixedMats.Add(mat);
                            continue;
                        }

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
                                if (mn.Contains("glass") || mat.HasProperty("_GlassColor"))
                                    hint = "Alice/SimpleGlasses";
                                else if (mn.StartsWith("xx_") || mn.Contains("eyebrow"))
                                    hint = "Alice/Alice_Toon_Line_01_Eyebrows";
                                else if (mn.Contains("_mc_") || mn.Contains("matcap"))
                                    hint = "Alice/Alice_Toon_Line_01_Matcap_Home";
                                else if (mn.Contains("alpha"))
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

                    // Tag anime face & hair meshes so Gakuen Idolmaster shading uses smooth face normals & anisotropic hair sheen
                    string rName = rend.gameObject.name.ToLowerInvariant();
                    string mName = mat.name.ToLowerInvariant();
                    if (mat.HasProperty("_IsFaceMesh"))
                    {
                        bool isFace = (rName.Contains("face") || mName.StartsWith("fce")) && !mName.Contains("eyebrow");
                        mat.SetFloat("_IsFaceMesh", isFace ? 1f : 0f);
                    }
                    if (mat.HasProperty("_IsHairMesh"))
                    {
                        bool isHair = rName.Contains("hair") || mName.Contains("hair") || mName.StartsWith("hir");
                        mat.SetFloat("_IsHairMesh", isHair ? 1f : 0f);
                    }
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
            // Case-insensitive fallback (handles occasional prefab casing like @opt_Leg_L_mecha_shin vs @opt_leg_L_mecha_shin)
            foreach (var kv in _boneMap)
            {
                if (kv.Value != null && string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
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
            HomeFaceObject = null;
            _btlFaceObjects.Clear();
            if (CharacterRoot == null) return;

            // Collect native Home face (mesh_face_hom) and Battle swap faces (mesh_face_01/02/03_btl)
            foreach (var r in CharacterRoot.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                string lower = r.gameObject.name.ToLowerInvariant();
                if (lower == "mesh_face_hom")
                    HomeFaceObject = r.gameObject;
                else if (lower.StartsWith("mesh_face_") && lower.EndsWith("_btl"))
                    _btlFaceObjects.Add(r.gameObject);
            }
            _btlFaceObjects.Sort((a, b) => string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase));

            // Prefer the SkinnedMeshRenderer with the most blendshapes (mesh_face_hom has 19)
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

        public void ApplyGearRecolor()
        {
            ApplyGearRecolorForCategory(PartCategory.ShotWeapon, ShotWeaponPaint);
            ApplyGearRecolorForCategory(PartCategory.MeleeWeapon, MeleeWeaponPaint);
            ApplyGearRecolorForCategory(PartCategory.TopGear, TopGearPaint);
            ApplyGearRecolorForCategory(PartCategory.BottomGear, BottomGearPaint);
        }

        private void ApplyGearRecolorForCategory(PartCategory cat, GearRecolorSettings s)
        {
            if (!_attachedParts.TryGetValue(cat, out var instances) || instances == null)
                return;

            _gearPaintMpb.Clear();
            if (s != null && s.Enabled)
            {
                _gearPaintMpb.SetFloat("_GearRecolorActive", 1f);
                _gearPaintMpb.SetColor("_GearColorA", s.ColorA);
                _gearPaintMpb.SetColor("_GearColorB", s.ColorB);
                _gearPaintMpb.SetColor("_GearColorC", s.ColorC);
                _gearPaintMpb.SetColor("_GearColorD", s.ColorD);
                _gearPaintMpb.SetVector("_GearRecolorParams", new Vector4(
                    s.HueShift / 360f,
                    Mathf.Clamp(s.Saturation, 0f, 2f),
                    Mathf.Clamp(s.Brightness, 0.35f, 1.75f),
                    Mathf.Clamp(s.Finish, 0, 2)));
                _gearPaintMpb.SetFloat("_GearProtectSkin", s.ProtectSkin ? 1f : 0f);
            }
            else
            {
                _gearPaintMpb.SetFloat("_GearRecolorActive", 0f);
            }

            for (int i = 0; i < instances.Count; i++)
            {
                var go = instances[i];
                if (go == null) continue;
                var renderers = go.GetComponentsInChildren<Renderer>(true);
                for (int r = 0; r < renderers.Length; r++)
                {
                    var rend = renderers[r];
                    if (rend == null) continue;
                    if (rend is ParticleSystemRenderer || rend is TrailRenderer || rend is LineRenderer) continue;
                    rend.SetPropertyBlock(_gearPaintMpb);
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
                case PartCategory.TopGear: CurrentTopGear = part; TopGearPaint.Reset(); ApplyGearRecolor(); break;
                case PartCategory.BottomGear: CurrentBottomGear = part; BottomGearPaint.Reset(); ApplyGearRecolor(); break;
                case PartCategory.ShotWeapon: CurrentShotWeapon = part; ShotWeaponPaint.Reset(); ApplyGearRecolor(); break;
                case PartCategory.MeleeWeapon: CurrentMeleeWeapon = part; MeleeWeaponPaint.Reset(); ApplyGearRecolor(); break;
                case PartCategory.Accessory: _accessorySlots[0] = part; break;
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
            for (int i = 0; i < MaxAccessorySlots; i++)
            {
                if (_attachedAccessorySlots[i] != null)
                {
                    foreach (var go in _attachedAccessorySlots[i])
                        if (go != null) UnityEngine.Object.Destroy(go);
                    _attachedAccessorySlots[i].Clear();
                    _attachedAccessorySlots[i] = null;
                }
                _accessorySlots[i] = null;
            }
            _bodyArmMeshes.Clear();
            _bodyLegMeshes.Clear();
            _gearSkillPropObjects.Clear();
            _topGearAnimators.Clear();
            _bottomGearAnimators.Clear();
            TopGearOpen = false;
            BottomGearOpen = false;
            _topGearHasArmMesh = false;
            _bottomGearHasLegMesh = false;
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
            HomeFaceObject = null;
            _btlFaceObjects.Clear();
            CurrentBody = CurrentFace = CurrentHair = CurrentTopGear = CurrentBottomGear = CurrentShotWeapon = CurrentMeleeWeapon = null;
        }
    }
}
