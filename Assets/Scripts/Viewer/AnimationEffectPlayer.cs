using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using AgaViewer.Core;
using UnityEngine;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Spawns and synchronizes native Alice Gear Aegis special GFX effects (hd/avatar/dynamiceffect
    /// and hd/effect prefabs) paired with animations, with an instant on/off toggle and DX11 shader fixup.
    /// </summary>
    public sealed class AnimationEffectPlayer : MonoBehaviour
    {
        private AssetBundleManager _bundles;
        private AgaCatalog _catalog;
        private AvatarAssembler _assembler;
        private AvatarAnimationPlayer _animPlayer;

        private readonly List<GameObject> _activeEffects = new List<GameObject>();
        private readonly List<Material> _ownedFxMaterials = new List<Material>();
        private readonly List<Vector3> _activeBaseScales = new List<Vector3>();
        private readonly List<GameObject> _gearSocketEffects = new List<GameObject>();
        private readonly List<Vector3> _gearSocketBaseScales = new List<Vector3>();
        private readonly List<Material> _gearSocketFxMaterials = new List<Material>();
        private readonly Dictionary<Renderer, float> _baseWidths = new Dictionary<Renderer, float>();
        private readonly HashSet<ParticleSystem> _pausedSystems = new HashSet<ParticleSystem>();
        private bool _particlesPaused;
        private Coroutine _spawnRoutine;
        private Coroutine _gearSocketRoutine;
        private string _lastClipPath;
        private float _lastAnimTime;
        private AnimationClip _lastAnimClip;
        private int _effectVariantOffset;
        private int _gearSocketVariantOffset;

        public bool EffectsEnabled { get; private set; } = true;
        public bool GearSocketFxEnabled { get; private set; } = false;
        public float EffectScaleMultiplier { get; private set; } = 1.0f;
        public string ActiveEffectId { get; private set; } = string.Empty;
        public string ActiveGearSocketFxId { get; private set; } = string.Empty;
        /// <summary>Effect id + the catalog role it was matched by (effects are auto-matched, not authored per clip).</summary>
        public string ActiveEffectLabel { get; private set; } = string.Empty;
        public string ActiveGearSocketFxLabel { get; private set; } = string.Empty;

        private static string DescribeEffect(IndexedEffect eff, string context)
        {
            if (eff == null) return string.Empty;
            string role = string.IsNullOrEmpty(eff.role) ? "general" : eff.role.ToLowerInvariant();
            string roleLabel;
            switch (role)
            {
                case "melee": roleLabel = "Melee"; break;
                case "shot": roleLabel = "Shot"; break;
                case "skill": roleLabel = "Skill"; break;
                case "dynamic": roleLabel = "Avatar Dynamic"; break;
                default: roleLabel = "General"; break;
            }
            return string.IsNullOrEmpty(context) ? $"{eff.effectId} [{roleLabel}]" : $"{eff.effectId} [{roleLabel}, {context}]";
        }

        public void SetEffectScale(float scale)
        {
            EffectScaleMultiplier = Mathf.Clamp(scale, 0.1f, 3.0f);
            for (int i = 0; i < _activeEffects.Count && i < _activeBaseScales.Count; i++)
            {
                if (_activeEffects[i] != null)
                    _activeEffects[i].transform.localScale = _activeBaseScales[i] * EffectScaleMultiplier;
            }
            for (int i = 0; i < _gearSocketEffects.Count && i < _gearSocketBaseScales.Count; i++)
            {
                if (_gearSocketEffects[i] != null)
                    _gearSocketEffects[i].transform.localScale = _gearSocketBaseScales[i] * EffectScaleMultiplier;
            }
            ApplyWidthScale();
        }

        public void SetGearSocketFxEnabled(bool enabled)
        {
            if (GearSocketFxEnabled == enabled) return;
            GearSocketFxEnabled = enabled;
            if (!GearSocketFxEnabled)
                StopGearSocketFx();
            else
                RefreshGearSocketFx();
        }

        public void CycleGearSocketFx()
        {
            _gearSocketVariantOffset++;
            if (!GearSocketFxEnabled) GearSocketFxEnabled = true;
            RefreshGearSocketFx();
        }

        public void RefreshGearSocketFx()
        {
            StopGearSocketFx();
            if (!GearSocketFxEnabled || _bundles == null || _catalog == null || _assembler == null || _assembler.CharacterRoot == null)
                return;
            if (_assembler.DisplayMode != AvatarDisplayMode.Battle)
                return;
            _gearSocketRoutine = StartCoroutine(SpawnGearSocketFxAsync(_gearSocketVariantOffset));
        }

        public void StopGearSocketFx()
        {
            if (_gearSocketRoutine != null)
            {
                StopCoroutine(_gearSocketRoutine);
                _gearSocketRoutine = null;
            }
            for (int i = 0; i < _gearSocketEffects.Count; i++)
            {
                if (_gearSocketEffects[i] != null)
                {
                    ForgetWidths(_gearSocketEffects[i]);
                    Destroy(_gearSocketEffects[i]);
                }
            }
            _gearSocketEffects.Clear();
            _gearSocketBaseScales.Clear();
            for (int i = 0; i < _gearSocketFxMaterials.Count; i++)
            {
                if (_gearSocketFxMaterials[i] != null)
                    Destroy(_gearSocketFxMaterials[i]);
            }
            _gearSocketFxMaterials.Clear();
            ActiveGearSocketFxId = string.Empty;
            ActiveGearSocketFxLabel = string.Empty;
        }

        public void SetParticlesPaused(bool paused)
        {
            if (_particlesPaused == paused) return;
            _particlesPaused = paused;
            if (paused)
            {
                _pausedSystems.Clear();
                CollectAndPause(_activeEffects);
                CollectAndPause(_gearSocketEffects);
            }
            else
            {
                // Resume only what we froze; finished one-shot systems must not restart.
                foreach (var ps in _pausedSystems)
                {
                    if (ps != null && ps.isPaused) ps.Play(false);
                }
                _pausedSystems.Clear();
            }
        }

        public void StepParticles(float dt)
        {
            if (dt <= 0f) return;
            StepList(_activeEffects, dt);
            StepList(_gearSocketEffects, dt);
        }

        private void CollectAndPause(List<GameObject> list)
        {
            _pausedSystems.RemoveWhere(p => p == null);
            for (int i = 0; i < list.Count; i++)
            {
                GameObject go = list[i];
                if (go == null) continue;
                foreach (var ps in go.GetComponentsInChildren<ParticleSystem>(true))
                    PauseSystem(ps);
            }
        }

        private void PauseSystem(ParticleSystem ps)
        {
            // Only freeze systems that are actually running so unpausing never restarts finished one-shots.
            if (ps == null || !ps.isPlaying) return;
            ps.Pause(false);
            _pausedSystems.Add(ps);
        }

        private void PauseIfFrozen(ParticleSystem[] systems)
        {
            if (!_particlesPaused || systems == null) return;
            _pausedSystems.RemoveWhere(p => p == null);
            for (int i = 0; i < systems.Length; i++)
                PauseSystem(systems[i]);
        }

        private void RegisterWidths(GameObject instance, float normalizeScale)
        {
            // Trail/Line widths ignore transform scale, so remember the base width to follow SetEffectScale later.
            foreach (var tr in instance.GetComponentsInChildren<TrailRenderer>(true))
            {
                float w = tr.widthMultiplier * normalizeScale;
                _baseWidths[tr] = w;
                tr.widthMultiplier = w * EffectScaleMultiplier;
            }
            foreach (var lr in instance.GetComponentsInChildren<LineRenderer>(true))
            {
                float w = lr.widthMultiplier * normalizeScale;
                _baseWidths[lr] = w;
                lr.widthMultiplier = w * EffectScaleMultiplier;
            }
        }

        private void ApplyWidthScale()
        {
            foreach (var kv in _baseWidths)
            {
                if (kv.Key is TrailRenderer tr && tr != null) tr.widthMultiplier = kv.Value * EffectScaleMultiplier;
                else if (kv.Key is LineRenderer lr && lr != null) lr.widthMultiplier = kv.Value * EffectScaleMultiplier;
            }
        }

        private void ForgetWidths(GameObject go)
        {
            if (go == null || _baseWidths.Count == 0) return;
            foreach (var tr in go.GetComponentsInChildren<TrailRenderer>(true)) _baseWidths.Remove(tr);
            foreach (var lr in go.GetComponentsInChildren<LineRenderer>(true)) _baseWidths.Remove(lr);
        }

        private static void StepList(List<GameObject> list, float dt)
        {
            for (int i = 0; i < list.Count; i++)
            {
                GameObject go = list[i];
                if (go == null) continue;
                foreach (var ps in go.GetComponentsInChildren<ParticleSystem>(true))
                {
                    if (ps == null) continue;
                    // Every system is enumerated individually; withChildren=false avoids advancing sub-emitters 2-3x per step.
                    if (ps.isStopped && ps.particleCount == 0) continue;
                    ps.Simulate(dt, false, false, false);
                }
            }
        }

        private IEnumerator SpawnGearSocketFxAsync(int variantOffset)
        {
            var sockets = _assembler.GetGearEffectSockets();
            if (sockets == null || sockets.Count == 0)
                yield break;

            // Cap to at most 4 primary sockets (e.g. @arm_eff_01/02 + @leg_eff_01/02) so viewport stays crisp
            int count = Mathf.Min(sockets.Count, 4);
            string role = sockets[0].StartsWith("shw_", StringComparison.OrdinalIgnoreCase) ? "shot" : "melee";
            int seed = 101 + variantOffset;
            if (!_catalog.TryFindEffectForRole(role, seed, out var eff) || eff == null)
            {
                if (!_catalog.TryFindEffectForRole("general", seed, out eff) || eff == null)
                    yield break;
            }

            AssetBundle bundle = null;
            yield return _bundles.LoadBundleAsync(eff.bundleFile, persistent: false, b => bundle = b);
            if (bundle == null || !GearSocketFxEnabled || _assembler == null || _assembler.CharacterRoot == null)
                yield break;

            var req = bundle.LoadAssetAsync<GameObject>(eff.assetPath);
            yield return req;
            if (!(req.asset is GameObject prefab) || !GearSocketFxEnabled || _assembler == null || _assembler.CharacterRoot == null)
                yield break;

            for (int s = 0; s < count; s++)
            {
                Transform parent = _assembler.FindBone(sockets[s]);
                if (parent == null) continue;

                GameObject instance = Instantiate(prefab, parent, false);
                instance.name = $"[GearFX] {eff.effectId}_{sockets[s]}";
                instance.transform.localPosition = Vector3.zero;
                instance.transform.localRotation = Quaternion.identity;

                var particleSystems = instance.GetComponentsInChildren<ParticleSystem>(true);
                float maxExtent = 0f;
                foreach (var ps in particleSystems)
                {
                    var main = ps.main;
                    main.scalingMode = ParticleSystemScalingMode.Hierarchy;
                    main.loop = true;
                    main.playOnAwake = true;
                    float psSize = main.startSize3D
                        ? Mathf.Max(main.startSizeX.constantMax, Mathf.Max(main.startSizeY.constantMax, main.startSizeZ.constantMax))
                        : main.startSize.constantMax;
                    if (psSize > maxExtent) maxExtent = psSize;
                    if (ps.shape.enabled && ps.shape.radius > maxExtent)
                        maxExtent = ps.shape.radius * 2f;
                }
                foreach (var mr in instance.GetComponentsInChildren<MeshRenderer>(true))
                {
                    float ext = mr.bounds.size.magnitude;
                    if (ext > maxExtent) maxExtent = ext;
                }

                // Gear socket FX should be tight, jewel-like energy emitters (~0.35m)
                float normalizeScale = maxExtent > 0.35f
                    ? Mathf.Clamp(0.35f / maxExtent, 0.03f, 0.24f)
                    : 0.20f;
                Vector3 pScale = parent.lossyScale;
                Vector3 baseScale = new Vector3(
                    normalizeScale / Mathf.Max(0.05f, Mathf.Abs(pScale.x)),
                    normalizeScale / Mathf.Max(0.05f, Mathf.Abs(pScale.y)),
                    normalizeScale / Mathf.Max(0.05f, Mathf.Abs(pScale.z)));
                instance.transform.localScale = baseScale * EffectScaleMultiplier;
                RegisterWidths(instance, normalizeScale);

                // Gear FX materials are tracked separately: StopEffects() (clip change) must not destroy them.
                ApplyFxShaders(instance, _gearSocketFxMaterials);
                foreach (var ps in particleSystems)
                {
                    ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    ps.Play(true);
                }
                PauseIfFrozen(particleSystems);

                _gearSocketEffects.Add(instance);
                _gearSocketBaseScales.Add(baseScale);
            }

            ActiveGearSocketFxId = eff.effectId;
            ActiveGearSocketFxLabel = DescribeEffect(eff, $"{_gearSocketEffects.Count} socket{(_gearSocketEffects.Count == 1 ? "" : "s")}");
            _gearSocketRoutine = null;
        }

        public void Initialize(
            AssetBundleManager bundles,
            AgaCatalog catalog,
            AvatarAssembler assembler,
            AvatarAnimationPlayer animPlayer)
        {
            _bundles = bundles;
            _catalog = catalog;
            _assembler = assembler;
            _animPlayer = animPlayer;
        }

        public void SetEffectsEnabled(bool enabled)
        {
            if (EffectsEnabled == enabled) return;
            EffectsEnabled = enabled;
            if (!EffectsEnabled)
            {
                StopEffects();
            }
            else if (!string.IsNullOrEmpty(_lastClipPath) && _animPlayer != null && _animPlayer.IsPlaying)
            {
                OnClipPlayed(_lastClipPath);
            }
        }

        public void OnClipPlayed(string clipPath)
        {
            _lastClipPath = clipPath;
            _lastAnimTime = 0f;
            _effectVariantOffset = 0;

            StopEffects();
            if (!EffectsEnabled || string.IsNullOrEmpty(clipPath) || _bundles == null || _catalog == null || _assembler == null)
                return;

            _spawnRoutine = StartCoroutine(SpawnMatchingEffectAsync(clipPath, 0));
        }

        public void CycleEffectVariant()
        {
            if (!EffectsEnabled || string.IsNullOrEmpty(_lastClipPath)) return;
            _effectVariantOffset++;
            StopEffects();
            _spawnRoutine = StartCoroutine(SpawnMatchingEffectAsync(_lastClipPath, _effectVariantOffset));
        }

        public void StopEffects()
        {
            if (_spawnRoutine != null)
            {
                StopCoroutine(_spawnRoutine);
                _spawnRoutine = null;
            }
            for (int i = 0; i < _activeEffects.Count; i++)
            {
                if (_activeEffects[i] != null)
                {
                    ForgetWidths(_activeEffects[i]);
                    Destroy(_activeEffects[i]);
                }
            }
            _activeEffects.Clear();
            _activeBaseScales.Clear();
            for (int i = 0; i < _ownedFxMaterials.Count; i++)
            {
                if (_ownedFxMaterials[i] != null)
                    Destroy(_ownedFxMaterials[i]);
            }
            _ownedFxMaterials.Clear();
            ActiveEffectId = string.Empty;
            ActiveEffectLabel = string.Empty;
        }

        public void ReplayActiveEffects()
        {
            for (int i = 0; i < _activeEffects.Count; i++)
            {
                GameObject go = _activeEffects[i];
                if (go == null) continue;
                foreach (var ps in go.GetComponentsInChildren<ParticleSystem>(true))
                {
                    ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    ps.Play(true);
                }
                foreach (var tr in go.GetComponentsInChildren<TrailRenderer>(true))
                {
                    tr.Clear();
                }
                foreach (var anim in go.GetComponentsInChildren<Animator>(true))
                {
                    anim.Rebind();
                    anim.Update(0f);
                }
            }
            if (_particlesPaused)
                CollectAndPause(_activeEffects);
        }

        private void Update()
        {
            if (!EffectsEnabled || _activeEffects.Count == 0 || _animPlayer == null || !_animPlayer.IsPlaying)
                return;

            float t = _animPlayer.CurrentTime;
            AnimationClip clip = _animPlayer.CurrentClip;
            // Entry -> loop chaining resets time to 0 on a DIFFERENT clip; that is not a wrap, so don't re-burst mid-motion.
            if (clip != _lastAnimClip)
            {
                _lastAnimClip = clip;
                _lastAnimTime = t;
                return;
            }
            // Detect animation loop wrap-around and re-trigger burst particles cleanly
            if (t + 0.08f < _lastAnimTime && _animPlayer.Duration > 0.25f)
            {
                ReplayActiveEffects();
            }
            _lastAnimTime = t;
        }

        private IEnumerator SpawnMatchingEffectAsync(string clipPath, int variantOffset)
        {
            string stem = Path.GetFileNameWithoutExtension(clipPath).ToLowerInvariant();

            // 1. Check exact avatar_dynamic_effect rules first (Home / Special prop & aura FX)
            if (variantOffset == 0 && _catalog.DynamicEffectRules != null && _catalog.DynamicEffectRules.Count > 0)
            {
                string compactState = ExtractCompactStateCode(stem);
                foreach (var rule in _catalog.DynamicEffectRules)
                {
                    if (rule == null || string.IsNullOrEmpty(rule.animationState)) continue;
                    string rState = rule.animationState.ToLowerInvariant();
                    if (rState == compactState || stem.Contains("_" + rState + "_"))
                    {
                        if (_catalog.TryFindEffectById(rule.dynamicEffectId, out var dynEff))
                        {
                            if (rule.delay > 0.01f)
                                yield return new WaitForSeconds(Mathf.Min(rule.delay, 1.5f));
                            yield return SpawnEffectPrefabAsync(dynEff, rule.attachNode, Vector3.zero);
                            yield break;
                        }
                    }
                }
            }

            // 2. Classify Battle / Skill / Demo clips into native hd/effect roles & sockets
            if (!TryClassifyClipEffect(stem, out string role, out string attachBone, out Vector3 localOffset))
            {
                // Quiet standing Home / Hangar poses intentionally stay clean unless user cycles FX manually
                if (variantOffset <= 0)
                    yield break;
                role = "general";
                attachBone = "center";
                localOffset = new Vector3(0f, 0.9f, 0f);
            }

            int seed = StableHash(stem) + variantOffset;
            if (!_catalog.TryFindEffectForRole(role, seed, out var eff) || eff == null)
                yield break;

            yield return SpawnEffectPrefabAsync(eff, attachBone, localOffset);
        }

        private IEnumerator SpawnEffectPrefabAsync(IndexedEffect eff, string preferredBone, Vector3 localOffset)
        {
            if (eff == null || _bundles == null || _assembler == null || _assembler.CharacterRoot == null)
                yield break;

            AssetBundle bundle = null;
            yield return _bundles.LoadBundleAsync(eff.bundleFile, persistent: false, b => bundle = b);
            if (bundle == null || !EffectsEnabled || _assembler.CharacterRoot == null)
                yield break;

            var req = bundle.LoadAssetAsync<GameObject>(eff.assetPath);
            yield return req;
            if (!(req.asset is GameObject prefab) || !EffectsEnabled || _assembler.CharacterRoot == null)
                yield break;

            Transform parent = ResolveAttachTransform(preferredBone);
            GameObject instance = Instantiate(prefab, parent, false);
            instance.name = $"[FX] {eff.effectId}";
            instance.transform.localPosition = localOffset;
            instance.transform.localRotation = Quaternion.identity;

            // Force Hierarchy scaling on all ParticleSystems so scaling the effect root shrinks particles & bursts too
            var particleSystems = instance.GetComponentsInChildren<ParticleSystem>(true);
            float maxExtent = 0f;
            foreach (var ps in particleSystems)
            {
                var main = ps.main;
                main.scalingMode = ParticleSystemScalingMode.Hierarchy;
                main.playOnAwake = true;
                float psSize = main.startSize3D
                    ? Mathf.Max(main.startSizeX.constantMax, Mathf.Max(main.startSizeY.constantMax, main.startSizeZ.constantMax))
                    : main.startSize.constantMax;
                if (psSize > maxExtent) maxExtent = psSize;
                if (ps.shape.enabled && ps.shape.radius > maxExtent)
                    maxExtent = ps.shape.radius * 2f;
            }

            foreach (var mr in instance.GetComponentsInChildren<MeshRenderer>(true))
            {
                float ext = mr.bounds.size.magnitude;
                if (ext > maxExtent) maxExtent = ext;
            }

            // Battle hd/effect prefabs are authored at large arena scale; normalize them to crisp character proportions (~0.75m)
            bool isDynamicAvatarFx = string.Equals(eff.role, "dynamic", StringComparison.OrdinalIgnoreCase);
            float normalizeScale;
            if (isDynamicAvatarFx)
            {
                normalizeScale = 1.0f;
            }
            else
            {
                normalizeScale = maxExtent > 0.75f
                    ? Mathf.Clamp(0.75f / maxExtent, 0.05f, 0.38f)
                    : 0.30f;
            }

            // Compensate for any non-uniform parent bone scale
            Vector3 pScale = parent != null ? parent.lossyScale : Vector3.one;
            Vector3 baseScale = new Vector3(
                normalizeScale / Mathf.Max(0.05f, Mathf.Abs(pScale.x)),
                normalizeScale / Mathf.Max(0.05f, Mathf.Abs(pScale.y)),
                normalizeScale / Mathf.Max(0.05f, Mathf.Abs(pScale.z)));

            instance.transform.localScale = baseScale * EffectScaleMultiplier;

            // Dynamic avatar FX keep native width but still follow the user scale slider (like their transform does).
            RegisterWidths(instance, isDynamicAvatarFx ? 1.0f : normalizeScale);

            ApplyFxShaders(instance, _ownedFxMaterials);

            foreach (var ps in particleSystems)
            {
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                ps.Play(true);
            }
            PauseIfFrozen(particleSystems);

            _activeEffects.Add(instance);
            _activeBaseScales.Add(baseScale);
            ActiveEffectId = eff.effectId;
            ActiveEffectLabel = DescribeEffect(eff, parent != null ? $"@{parent.name}" : null);
        }

        private Transform ResolveAttachTransform(string preferredBone)
        {
            if (_assembler == null || _assembler.CharacterRoot == null) return transform;

            if (!string.IsNullOrEmpty(preferredBone))
            {
                Transform exact = _assembler.FindBone(preferredBone);
                if (exact != null && exact != _assembler.CharacterRoot.transform)
                    return exact;
            }

            // Fallback socket chain for melee/shot/body effects
            if (string.Equals(preferredBone, "fiw_eff_01", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(preferredBone, "shw_eff_01", StringComparison.OrdinalIgnoreCase))
            {
                Transform wepR = _assembler.FindBone("wep_R");
                if (wepR != null) return wepR;
            }

            Transform center = _assembler.FindBone("center");
            return center != null ? center : _assembler.CharacterRoot.transform;
        }

        private void ApplyFxShaders(GameObject root, List<Material> owned)
        {
            if (root == null || owned == null) return;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                Material[] mats = r.materials;
                bool isOpaqueToonProp = false;
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] == null) continue;
                    owned.Add(mats[i]);
                    bool keptAsToon = FixFxMaterial(mats[i], _bundles, r);
                    if (keptAsToon) isOpaqueToonProp = true;
                }
                r.materials = mats;

                // Also fix ParticleSystemRenderer trail materials (previously left pink/broken!)
                if (r is ParticleSystemRenderer psr && psr.trailMaterial != null)
                {
                    Material trailMat = new Material(psr.trailMaterial);
                    owned.Add(trailMat);
                    FixFxMaterial(trailMat, _bundles, null);
                    psr.trailMaterial = trailMat;
                }

                if (!isOpaqueToonProp)
                {
                    r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    r.receiveShadows = false;
                }
            }
        }

        /// <summary>
        /// Repairs native AGA VFX / DynamicEffect / StageFX materials for DX11, DX12, and Vulkan:
        /// - Keeps opaque Toon/Matcap props (deff1_* bowls/whisks/props) on Toon shaders instead of additive FX!
        /// - Disables DistortionPlane screen-grab quads that have no _MainTex (eliminating solid white squares).
        /// - Preserves exact Alice/FX_Standard blend states (_BlendSrc/_BlendDst/_BlendOp/_Cull/_ZWrite),
        ///   distortion, UV scrolling gating (_Use_Dist_And_Scr), dissolve clipping, and sanitizes NaN floats.
        /// - Maps legacy Alice/eff_* (Add, Alpha, PreMultiplied, Distotion, Fresnel, Animate) accurately.
        /// Returns true if the material is an opaque Toon/Map prop (not a transparent VFX).
        /// </summary>
        /// <summary>
        /// Transparent FX with ZWrite off left in a Geometry/AlphaTest queue get painted over by the skybox
        /// (and sort wrongly against other FX). Move them into the transparent range.
        /// </summary>
        private static void EnsureTransparentQueue(Material mat)
        {
            if (mat == null) return;
            bool zWrite = mat.HasProperty("_ZWrite") && mat.GetFloat("_ZWrite") > 0.5f;
            if (!zWrite && mat.renderQueue <= (int)UnityEngine.Rendering.RenderQueue.GeometryLast)
                mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
        }

        /// <summary>
        /// True for materials no port can draw on a scene mesh: screen-grab DistortionPlane quads (no _MainTex;
        /// would be a giant white square) and full-screen post/blit shaders (Glitch, *PostFx, FeedbackBlur,
        /// ScreenOverlay, ColorCorrection, Kino bloom...). Renderers using them must stay disabled.
        /// The original shader is left on the material, so this can be re-checked later (e.g. display-mode switches).
        /// </summary>
        public static bool IsUndrawableOnMesh(Material mat)
        {
            if (mat == null || mat.shader == null) return false;
            string shName = mat.shader.name;
            string shLower = shName.ToLowerInvariant();
            return AssetBundleManager.IsScreenSpaceFxShader(shName) ||
                   shLower.Contains("distortionplane") ||
                   (shLower.Contains("distort") && !mat.HasProperty("_MainTex"));
        }

        public static bool FixFxMaterial(Material mat, AssetBundleManager bundles, Renderer ownerRenderer = null)
        {
            if (mat == null) return false;
            string shName = mat.shader != null ? mat.shader.name : string.Empty;
            string shLower = shName.ToLowerInvariant();
            string matLower = mat.name.ToLowerInvariant();

            // 1. Opaque/alpha-toon props inside hd/avatar/dynamiceffect (e.g. deff_whisk, deff_bowl, deff_cream)
            if (shLower.Contains("toon") || shLower.Contains("eyebrows") || shLower.Contains("simpleglasses") || shLower.Contains("alice_map_01"))
            {
                Shader toonSh = bundles != null ? bundles.FindShader(shName) : AssetBundleManager.FindCompatShader(shName);
                if (toonSh != null)
                    mat.shader = toonSh;
                if (mat.HasProperty("_AmbientColor") && mat.GetColor("_AmbientColor").maxColorComponent < 0.01f)
                    mat.SetColor("_AmbientColor", Color.white);
                return !shLower.Contains("alpha");
            }

            // 2. Screen-grab DistortionPlane quads and full-screen post/blit shaders can't be drawn on a mesh.
            if (IsUndrawableOnMesh(mat))
            {
                if (ownerRenderer != null)
                    ownerRenderer.enabled = false;
                return false;
            }

            // 3. Determine whether this material needs DX11/DX12/Vulkan FX shader replacement
            bool isOpenGLCore = SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.OpenGLCore;
            bool isAlreadyCompat = shName.StartsWith("AgaViewer/", StringComparison.Ordinal);
            bool needsReplace = !isAlreadyCompat && (
                mat.shader == null ||
                !mat.shader.isSupported ||
                !isOpenGLCore ||
                shLower.Contains("error") ||
                shLower.Contains("hidden/") ||
                shLower.Contains("alice") ||
                shLower.Contains("fx_") ||
                shLower.Contains("eff_"));

            if (!needsReplace)
                return false;

            Shader fxShader = Shader.Find("AgaViewer/Alice_FX_Standard")
                ?? Shader.Find("AgaViewer/Alice_Map_Transparent")
                ?? Shader.Find("Sprites/Default");
            if (fxShader == null)
                return false;

            bool isFxStandard = shLower.Contains("fx_standard") || matLower.EndsWith("_fxs") || mat.HasProperty("_BlendSrc");

            if (isFxStandard)
            {
                // Preserve exact Alice/FX_Standard properties by swapping directly to matching property names
                mat.shader = fxShader;

                // Ensure _TintColor stays neutral white so it never darkens _Color
                if (mat.HasProperty("_TintColor"))
                    mat.SetColor("_TintColor", Color.white);

                // Sanitize invalid/NaN floats present in official AGA bundles (e.g. eff_2132_tex_explosion01_fxs _Cutoff=NaN)
                SanitizeFloat(mat, "_Cutoff", 0.5f, 0f, 1f);
                SanitizeFloat(mat, "_Clipping", 0f, 0f, 1f);
                SanitizeFloat(mat, "_ClippingEdgeWidth", 0.03f, 0.005f, 1f);
                SanitizeFloat(mat, "_DistPwr", 0f, -2f, 2f);
                SanitizeFloat(mat, "_RgbBurst", 1f, 0.05f, 6f);
                SanitizeFloat(mat, "_OverExpPwr", 7f, 1f, 32f);
                SanitizeFloat(mat, "_OverExpScl", 0f, 0f, 4f);

                // Validate blend modes
                float bSrc = mat.HasProperty("_BlendSrc") ? mat.GetFloat("_BlendSrc") : 5f;
                float bDst = mat.HasProperty("_BlendDst") ? mat.GetFloat("_BlendDst") : 1f;
                if (float.IsNaN(bSrc) || bSrc < 0f || bSrc > 10f) mat.SetFloat("_BlendSrc", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                if (float.IsNaN(bDst) || bDst < 0f || bDst > 10f) mat.SetFloat("_BlendDst", (float)UnityEngine.Rendering.BlendMode.One);
                EnsureTransparentQueue(mat);
                return false;
            }

            // 4. Legacy Alice/eff_* (eff_Add_*, eff_Alpha_*, eff_PreMultiplied_*, Distotion, Fresnel, Animate) & Particles/*
            Texture mainTex = mat.HasProperty("_MainTex") ? mat.GetTexture("_MainTex") : null;
            Vector2 mainScale = mat.HasProperty("_MainTex") ? mat.GetTextureScale("_MainTex") : Vector2.one;
            Vector2 mainOffset = mat.HasProperty("_MainTex") ? mat.GetTextureOffset("_MainTex") : Vector2.zero;
            Texture distTex = mat.HasProperty("_DistotionTex") ? mat.GetTexture("_DistotionTex")
                            : (mat.HasProperty("_DistTex") ? mat.GetTexture("_DistTex") : null);
            float distPwr = mat.HasProperty("_DistotionPower") ? mat.GetFloat("_DistotionPower") : 0f;
            Vector4 uvAnim = mat.HasProperty("_UV_Anim_Vec") ? mat.GetVector("_UV_Anim_Vec")
                           : (mat.HasProperty("_ScrSpd") ? mat.GetVector("_ScrSpd") : Vector4.zero);
            Color baseCol = mat.HasProperty("_Color") ? mat.GetColor("_Color") : Color.white;
            bool hadTintColor = mat.HasProperty("_TintColor");
            Color tintCol = hadTintColor ? mat.GetColor("_TintColor") : Color.white;
            Color addCol = mat.HasProperty("_AddColor") ? mat.GetColor("_AddColor") : Color.clear;
            Color emisCol = mat.HasProperty("_EmissionColor") ? mat.GetColor("_EmissionColor") : Color.clear;
            float emisBurst = mat.HasProperty("_Emission_Burst") ? mat.GetFloat("_Emission_Burst") : 1f;
            float fresnelExp = mat.HasProperty("_Fresnel_Exp") ? mat.GetFloat("_Fresnel_Exp") : 0f;
            float fresnelPwr = mat.HasProperty("_Fresnel_Power") ? mat.GetFloat("_Fresnel_Power") : 0f;

            // Resolve true blend mode from original shader name first, then material name suffixes
            bool isPreMul = shLower.Contains("premultipl") || matLower.Contains("_pre");
            bool isSub = shLower.Contains("subtract") || shLower.Contains("_sub") || shLower.Contains("/sub") || matLower.EndsWith("_sub");
            bool isMul = shLower.Contains("multiply") || matLower.EndsWith("_mul");
            bool isAlpha = shLower.Contains("eff_alpha") || shLower.Contains("alpha blended") || shLower.Contains("transparent") ||
                           matLower.Contains("_alp") || matLower.Contains("smoke") || matLower.Contains("dust") || matLower.Contains("shadow") || matLower.Contains("dark");
            bool isAdd = shLower.Contains("eff_add") || shLower.Contains("additive") || shLower.Contains("_add") || matLower.Contains("_add");
            bool useCull = shLower.Contains("cull");
            bool useZWrite = shLower.Contains("zwrite");
            bool useFresnel = shLower.Contains("fresnel") && (Mathf.Abs(fresnelExp) > 0.05f || Mathf.Abs(fresnelPwr) > 0.05f);
            bool useDist = distTex != null && (shLower.Contains("distot") || shLower.Contains("distort")) && Mathf.Abs(distPwr) > 0.001f;
            bool useAnim = (shLower.Contains("animate") || matLower.Contains("_ani")) && uvAnim.sqrMagnitude > 0.0001f;

            // Unity Legacy Particles/Additive uses 2x * _TintColor (where 0.5 gray = 1.0x)
            // Only the _TintColor variants use the 2x convention; Particles/Standard Unlit uses _Color and would go overbright.
            bool isLegacyParticle = shLower.Contains("particles/") && hadTintColor;
            if (isLegacyParticle)
                tintCol = new Color(tintCol.r * 2f, tintCol.g * 2f, tintCol.b * 2f, Mathf.Clamp01(tintCol.a * 2f));

            mat.shader = fxShader;
            if (mainTex != null)
            {
                mat.SetTexture("_MainTex", mainTex);
                mat.SetTextureScale("_MainTex", mainScale);
                mat.SetTextureOffset("_MainTex", mainOffset);
            }
            mat.SetColor("_Color", baseCol);
            mat.SetColor("_TintColor", tintCol);
            mat.SetColor("_AddColor", addCol);
            mat.SetColor("_EmissionColor", emisCol);

            float burstVal = (float.IsNaN(emisBurst) || emisBurst <= 0.05f) ? 1f : Mathf.Clamp(emisBurst, 0.25f, 3.5f);
            mat.SetFloat("_RgbBurst", burstVal);
            mat.SetFloat("_OverExpScl", 0f);
            mat.SetFloat("_Use_Cutoff", 0f);
            mat.SetFloat("_Use_Clipping", 0f);
            mat.SetFloat("_MoveAlphaToRGB", 0f);
            mat.SetFloat("_ClampTex", 0f);
            mat.SetFloat("_Cull", useCull ? (float)UnityEngine.Rendering.CullMode.Back : (float)UnityEngine.Rendering.CullMode.Off);
            mat.SetFloat("_ZWrite", useZWrite ? 1f : 0f);

            if (isPreMul)
            {
                mat.SetFloat("_BlendSrc", (float)UnityEngine.Rendering.BlendMode.One);
                mat.SetFloat("_BlendDst", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                mat.SetFloat("_BlendOp", (float)UnityEngine.Rendering.BlendOp.Add);
                mat.SetFloat("_MulRGB2A", 1f);
            }
            else if (isSub)
            {
                mat.SetFloat("_BlendSrc", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                mat.SetFloat("_BlendDst", (float)UnityEngine.Rendering.BlendMode.One);
                mat.SetFloat("_BlendOp", (float)UnityEngine.Rendering.BlendOp.ReverseSubtract);
                mat.SetFloat("_MulRGB2A", 0f);
            }
            else if (isMul)
            {
                mat.SetFloat("_BlendSrc", (float)UnityEngine.Rendering.BlendMode.DstColor);
                mat.SetFloat("_BlendDst", (float)UnityEngine.Rendering.BlendMode.Zero);
                mat.SetFloat("_BlendOp", (float)UnityEngine.Rendering.BlendOp.Add);
                mat.SetFloat("_MulRGB2A", 0f);
            }
            else if (isAlpha && !isAdd)
            {
                mat.SetFloat("_BlendSrc", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                mat.SetFloat("_BlendDst", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                mat.SetFloat("_BlendOp", (float)UnityEngine.Rendering.BlendOp.Add);
                mat.SetFloat("_MulRGB2A", 0f);
            }
            else
            {
                // Default luminous energy additive
                mat.SetFloat("_BlendSrc", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                mat.SetFloat("_BlendDst", (float)UnityEngine.Rendering.BlendMode.One);
                mat.SetFloat("_BlendOp", (float)UnityEngine.Rendering.BlendOp.Add);
                mat.SetFloat("_MulRGB2A", 0f);
            }

            EnsureTransparentQueue(mat);

            if (useDist || useAnim)
            {
                mat.SetFloat("_Use_Dist_And_Scr", 1f);
                if (useDist)
                {
                    mat.SetTexture("_DistTex", distTex);
                    mat.SetFloat("_DistPwr", Mathf.Clamp(float.IsNaN(distPwr) ? 0f : distPwr * 0.25f, -0.5f, 0.5f));
                }
                else
                {
                    mat.SetFloat("_DistPwr", 0f);
                }
                mat.SetVector("_ScrSpd", useAnim ? new Vector4(uvAnim.x, uvAnim.y, uvAnim.x * 0.5f, uvAnim.y * 0.5f) : Vector4.zero);
            }
            else
            {
                mat.SetFloat("_Use_Dist_And_Scr", 0f);
                mat.SetFloat("_DistPwr", 0f);
                mat.SetVector("_ScrSpd", Vector4.zero);
            }

            if (useFresnel)
            {
                mat.SetFloat("_Rim_BB_Mode", 1f);
                mat.SetVector("_RimParam", new Vector4(Mathf.Max(0.5f, Mathf.Abs(fresnelExp)), fresnelPwr, 1f, 0f));
            }
            else
            {
                mat.SetFloat("_Rim_BB_Mode", 0f);
            }
            return false;
        }

        private static void SanitizeFloat(Material mat, string prop, float fallback, float minVal, float maxVal)
        {
            if (!mat.HasProperty(prop)) return;
            float v = mat.GetFloat(prop);
            if (float.IsNaN(v) || float.IsInfinity(v))
                mat.SetFloat(prop, fallback);
            else if (v < minVal || v > maxVal)
                mat.SetFloat(prop, Mathf.Clamp(v, minVal, maxVal));
        }

        private static bool TryClassifyClipEffect(string stem, out string role, out string attachBone, out Vector3 localOffset)
        {
            role = null;
            attachBone = "center";
            localOffset = Vector3.zero;

            if (string.IsNullOrEmpty(stem)) return false;

            // Quiet Home / Hangar idle & dialogue clips don't auto-spawn battle FX
            if (stem.Contains("_hom_") || stem.StartsWith("anim_n") || stem.StartsWith("anim_o") ||
                stem.StartsWith("anim_p") || stem.StartsWith("anim_q") || stem.StartsWith("anim_h"))
                return false;

            // Melee combos & slashes (d01..d14, s05..s09)
            if (stem.StartsWith("anim_d") || stem.Contains("_fiw_"))
            {
                role = "melee";
                attachBone = "fiw_eff_01";
                localOffset = new Vector3(0f, 0f, 0.15f);
                return true;
            }

            // Shot / gun / rifle / bazooka firing (a01..a19, b01..b19)
            if (stem.StartsWith("anim_a") || stem.Contains("_shw_") ||
                (stem.StartsWith("anim_b0") || stem.StartsWith("anim_b1")))
            {
                role = "shot";
                attachBone = "shw_eff_01";
                localOffset = new Vector3(0f, 0f, 0.20f);
                return true;
            }

            // SP Skills, Gear Skills, Counter/Specials, Battle Intro & Win Demos
            if (stem.StartsWith("anim_e") || stem.StartsWith("anim_f") || stem.StartsWith("anim_s") ||
                stem.StartsWith("anim_u01") || stem.StartsWith("anim_u02") ||
                stem.StartsWith("anim_b23") || stem.StartsWith("anim_b24") || stem.StartsWith("anim_b25") ||
                stem.StartsWith("anim_b26") || stem.StartsWith("anim_b27") || stem.StartsWith("anim_b28") ||
                stem.StartsWith("anim_b29") || stem.StartsWith("anim_b30"))
            {
                role = "melee";
                attachBone = "Body_3_bust";
                localOffset = new Vector3(0f, 0f, 0.10f);
                return true;
            }

            return false;
        }

        private static string ExtractCompactStateCode(string stem)
        {
            // e.g. anim_n05_005_hom_001 -> n0505 or n05005
            string[] segs = stem.Split('_');
            if (segs.Length >= 3 && segs[0] == "anim")
            {
                string varPart = segs[2].TrimStart('0');
                if (varPart.Length == 1) varPart = "0" + varPart;
                return segs[1] + varPart;
            }
            return stem;
        }

        private static int StableHash(string s)
        {
            unchecked
            {
                int hash = 23;
                for (int i = 0; i < s.Length; i++)
                    hash = hash * 31 + s[i];
                return hash & 0x7FFFFFFF;
            }
        }

        private void OnDestroy()
        {
            StopEffects();
            StopGearSocketFx();
        }
    }
}
