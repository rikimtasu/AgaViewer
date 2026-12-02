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
        private readonly List<Vector3> _activeBaseScales = new List<Vector3>();
        private Coroutine _spawnRoutine;
        private string _lastClipPath;
        private float _lastAnimTime;
        private int _effectVariantOffset;

        public bool EffectsEnabled { get; private set; } = true;
        public float EffectScaleMultiplier { get; private set; } = 1.0f;
        public string ActiveEffectId { get; private set; } = string.Empty;

        public void SetEffectScale(float scale)
        {
            EffectScaleMultiplier = Mathf.Clamp(scale, 0.1f, 3.0f);
            for (int i = 0; i < _activeEffects.Count && i < _activeBaseScales.Count; i++)
            {
                if (_activeEffects[i] != null)
                    _activeEffects[i].transform.localScale = _activeBaseScales[i] * EffectScaleMultiplier;
            }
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
                    Destroy(_activeEffects[i]);
            }
            _activeEffects.Clear();
            _activeBaseScales.Clear();
            ActiveEffectId = string.Empty;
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
        }

        private void Update()
        {
            if (!EffectsEnabled || _activeEffects.Count == 0 || _animPlayer == null || !_animPlayer.IsPlaying)
                return;

            float t = _animPlayer.CurrentTime;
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

            if (!isDynamicAvatarFx)
            {
                foreach (var tr in instance.GetComponentsInChildren<TrailRenderer>(true))
                    tr.widthMultiplier *= normalizeScale * EffectScaleMultiplier;
                foreach (var lr in instance.GetComponentsInChildren<LineRenderer>(true))
                    lr.widthMultiplier *= normalizeScale * EffectScaleMultiplier;
            }

            ApplyFxShaders(instance);

            foreach (var ps in particleSystems)
            {
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                ps.Play(true);
            }

            _activeEffects.Add(instance);
            _activeBaseScales.Add(baseScale);
            ActiveEffectId = eff.effectId;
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

        private void ApplyFxShaders(GameObject root)
        {
            Shader fxShader = Shader.Find("AgaViewer/Alice_FX_Standard")
                ?? Shader.Find("AgaViewer/Alice_Map_Transparent")
                ?? Shader.Find("Sprites/Default");
            if (fxShader == null) return;

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                Material[] mats = r.materials;
                for (int i = 0; i < mats.Length; i++)
                {
                    Material mat = mats[i];
                    if (mat == null) continue;

                    string shName = mat.shader != null ? mat.shader.name : string.Empty;
                    bool needsReplace = mat.shader == null ||
                        !mat.shader.isSupported ||
                        shName.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        shName.IndexOf("Alice", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        shName.IndexOf("FX_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        shName.IndexOf("eff_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        shName.IndexOf("Hidden/", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (needsReplace)
                    {
                        Texture mainTex = mat.HasProperty("_MainTex") ? mat.GetTexture("_MainTex") : null;
                        Color col = Color.white;
                        if (mat.HasProperty("_Color")) col = mat.GetColor("_Color");
                        else if (mat.HasProperty("_TintColor")) col = mat.GetColor("_TintColor");

                        Vector4 scrSpd = mat.HasProperty("_ScrSpd") ? mat.GetVector("_ScrSpd") : Vector4.zero;

                        mat.shader = fxShader;
                        if (mainTex != null && mat.HasProperty("_MainTex"))
                            mat.SetTexture("_MainTex", mainTex);
                        if (mat.HasProperty("_Color"))
                            mat.SetColor("_Color", col);
                        if (mat.HasProperty("_ScrSpd"))
                            mat.SetVector("_ScrSpd", scrSpd);

                        string mn = mat.name.ToLowerInvariant();
                        bool useAlphaBlend = mn.Contains("smoke") || mn.Contains("dust") || mn.Contains("alpha") || mn.Contains("shadow") || mn.Contains("dark");
                        if (mat.HasProperty("_SrcBlend") && mat.HasProperty("_DstBlend"))
                        {
                            mat.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                            mat.SetFloat("_DstBlend", (float)(useAlphaBlend
                                ? UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha
                                : UnityEngine.Rendering.BlendMode.One));
                        }
                    }
                }
                r.materials = mats;
            }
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
        }
    }
}
