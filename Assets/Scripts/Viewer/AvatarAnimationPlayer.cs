using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using AgaViewer.Core;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Plays native Unity AnimationClips via Playables API with:
    /// 1) Automatic rig switching: Humanoid Avatar for Home clips (130 muscle curves + 19 facial blendshapes),
    ///    dynamically rebuilt Generic Avatar for Battle/Hangar clips (covering all merged gear/opt bones).
    /// 2) Seamless crossfade from Home Entry clips (anim_nXX / anim_pXX) into paired Loop clips (anim_oXX / anim_qXX).
    /// 3) Simultaneous 3-layer Battle playback (Layer 0: Body _chr_, Layer 1: Top Gear _arm_, Layer 2: Bottom Gear _leg_)
    ///    so wings, pods, and mecha shins animate in perfect sync with the character!
    /// 4) In-memory AnimationClip caching and manual facial BlendShape overrides in LateUpdate.
    /// </summary>
    public sealed class AvatarAnimationPlayer : MonoBehaviour
    {
        private const float CrossfadeDuration = 0.20f;

        private PlayableGraph _graph;
        private AnimationLayerMixerPlayable _layerMixer;
        private AnimationMixerPlayable _baseMixer;
        private AnimationClipPlayable _primaryPlayable;
        private AnimationClipPlayable _secondaryPlayable;
        private AnimationClipPlayable _armPlayable;
        private AnimationClipPlayable _legPlayable;

        private bool _graphValid;
        private bool _hasSecondary;
        private bool _hasArmLayer;
        private bool _hasLegLayer;
        private bool _isBlendingToSecondary;
        private bool _inSecondaryLoop;
        private float _blendElapsed;

        private MechaBoneSync _mechaSync;

        private readonly Dictionary<string, AnimationClip> _clipCache = new Dictionary<string, AnimationClip>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, float> _blendShapeOverrides = new Dictionary<int, float>();
        private SkinnedMeshRenderer _faceRenderer;

        public AnimationClip PrimaryClip { get; private set; }
        public AnimationClip LoopClip { get; private set; }
        public AnimationClip ArmClip { get; private set; }
        public AnimationClip LegClip { get; private set; }

        public AnimationClip CurrentClip => _inSecondaryLoop && LoopClip != null ? LoopClip : PrimaryClip;
        public string CurrentClipName => PrimaryClip != null ? PrimaryClip.name : "(None)";

        public string ActiveStageLabel
        {
            get
            {
                if (PrimaryClip == null) return "(None)";
                string nice = AnimationLabeler.Describe(PrimaryClip.name).DisplayLabel;
                if (LoopClip != null)
                    return _inSecondaryLoop ? $"{nice} → Looping ({LoopClip.name})" : $"{nice} → Auto-Loop ({LoopClip.name})";
                if (_hasArmLayer || _hasLegLayer)
                    return $"{nice} [+Gear Sync]";
                return nice;
            }
        }

        public bool IsPlaying { get; private set; } = true;
        public bool Loop { get; set; } = true;
        public bool AutoChainEntryToLoop { get; set; } = true;
        public bool SyncGearTracks { get; set; } = true;
        public float PlaybackSpeed { get; set; } = 1.0f;

        public float Duration
        {
            get
            {
                var c = CurrentClip;
                return c != null ? Mathf.Max(0.001f, c.length) : 0f;
            }
        }

        public float CurrentTime
        {
            get
            {
                if (!_graphValid) return 0f;
                var active = _inSecondaryLoop && _hasSecondary ? _secondaryPlayable : _primaryPlayable;
                return active.IsValid() ? (float)active.GetTime() : 0f;
            }
            set
            {
                if (!_graphValid || CurrentClip == null) return;
                float clamped = Mathf.Clamp(value, 0f, Duration);
                var active = _inSecondaryLoop && _hasSecondary ? _secondaryPlayable : _primaryPlayable;
                if (active.IsValid())
                    active.SetTime(clamped);
                SyncGearLayerTimes(clamped);
                _graph.Evaluate(0f);
            }
        }

        public void BindFaceRenderer(SkinnedMeshRenderer face)
        {
            _faceRenderer = face;
            _blendShapeOverrides.Clear();
        }

        public void SetBlendShapeOverride(int index, float weight)
        {
            _blendShapeOverrides[index] = Mathf.Clamp(weight, 0f, 100f);
            if (_faceRenderer != null && index >= 0 && _faceRenderer.sharedMesh != null && index < _faceRenderer.sharedMesh.blendShapeCount)
                _faceRenderer.SetBlendShapeWeight(index, _blendShapeOverrides[index]);
        }

        public void ClearBlendShapeOverrides()
        {
            if (_faceRenderer != null && _faceRenderer.sharedMesh != null)
            {
                int count = _faceRenderer.sharedMesh.blendShapeCount;
                for (int i = 0; i < count; i++)
                    _faceRenderer.SetBlendShapeWeight(i, 0f);
            }
            _blendShapeOverrides.Clear();
        }

        public IEnumerator LoadAndPlayClipAsync(
            AssetBundleManager bundles,
            AgaCatalog catalog,
            AvatarAssembler assembler,
            string bundleFile,
            string clipAssetPath,
            Action<string> onStatus = null)
        {
            if (assembler == null || assembler.Animator == null)
            {
                onStatus?.Invoke("Load a character first before playing animations.");
                yield break;
            }

            AnimationClip primary = null;
            yield return LoadClipCachedAsync(bundles, bundleFile, clipAssetPath, c => primary = c, onStatus);
            if (primary == null)
            {
                onStatus?.Invoke($"AnimationClip not found: {clipAssetPath}");
                yield break;
            }

            bool needsHumanoid = primary.isHumanMotion || AnimationLabeler.Describe(primary.name).IsHomeHumanoid;

            // 1. For Home Entry clips (anim_nXX / anim_pXX), auto-load paired seamless Loop clip (anim_oXX / anim_qXX)
            AnimationClip pairedLoop = null;
            if (needsHumanoid && AutoChainEntryToLoop && catalog != null)
            {
                if (catalog.TryFindPairedLoopClip(clipAssetPath, out string loopBundle, out string loopPath))
                {
                    yield return LoadClipCachedAsync(bundles, loopBundle, loopPath, c => pairedLoop = c, null);
                }
            }

            // 2. For Battle/Hangar _chr_ clips, auto-load companion _arm_ and _leg_ gear clips!
            AnimationClip armClip = null;
            AnimationClip legClip = null;
            if (!needsHumanoid && SyncGearTracks && catalog != null)
            {
                catalog.FindCompanionGearClips(clipAssetPath, out string armBundle, out string armPath, out string legBundle, out string legPath);
                if (!string.IsNullOrEmpty(armPath))
                    yield return LoadClipCachedAsync(bundles, armBundle, armPath, c => armClip = c, null);
                if (!string.IsNullOrEmpty(legPath))
                    yield return LoadClipCachedAsync(bundles, legBundle, legPath, c => legClip = c, null);
            }

            // 3. Auto-switch mesh to Battle Mode for Battle _chr_ clips so _btl skirt/sleeves animate properly
            if (!needsHumanoid && assembler.DisplayMode == AvatarDisplayMode.Home)
            {
                assembler.SetDisplayMode(AvatarDisplayMode.Battle);
            }

            // 4. Switch Animator rig (Humanoid for Home clips, dynamic Generic Avatar for Battle clips) & Rebind
            assembler.EnsureAvatarRig(needsHumanoid);
            _mechaSync = assembler.CharacterRoot != null ? assembler.CharacterRoot.GetComponent<MechaBoneSync>() : null;

            PlayClips(assembler.Animator, primary, pairedLoop, armClip, legClip, bundles.MaskArm, bundles.MaskLeg);

            string rigTag = (assembler.Animator.avatar != null && assembler.Animator.avatar.isHuman) ? "Humanoid" : "Generic";
            if (pairedLoop != null)
                onStatus?.Invoke($"Playing ({rigTag}): {primary.name} → loop {pairedLoop.name}");
            else if (armClip != null || legClip != null)
                onStatus?.Invoke($"Playing ({rigTag}+Gear): {primary.name} ({primary.length:F2}s)");
            else
                onStatus?.Invoke($"Playing ({rigTag}): {primary.name} ({primary.length:F2}s)");
        }

        private IEnumerator LoadClipCachedAsync(
            AssetBundleManager bundles,
            string bundleFile,
            string clipAssetPath,
            Action<AnimationClip> onLoaded,
            Action<string> onStatus)
        {
            string cacheKey = $"{bundleFile}|{clipAssetPath}";
            if (_clipCache.TryGetValue(cacheKey, out AnimationClip cached) && cached != null)
            {
                onLoaded?.Invoke(cached);
                yield break;
            }

            onStatus?.Invoke($"Loading clip: {Path.GetFileNameWithoutExtension(clipAssetPath)}...");
            AssetBundle bundle = null;
            yield return bundles.LoadBundleAsync(bundleFile, persistent: false, b => bundle = b);
            if (bundle == null)
            {
                onLoaded?.Invoke(null);
                yield break;
            }

            var req = bundle.LoadAssetAsync<AnimationClip>(clipAssetPath);
            yield return req;

            var clip = req.asset as AnimationClip;
            if (clip != null)
                _clipCache[cacheKey] = clip;
            onLoaded?.Invoke(clip);
        }

        public void PlayClips(
            Animator animator,
            AnimationClip primary,
            AnimationClip pairedLoop = null,
            AnimationClip armClip = null,
            AnimationClip legClip = null,
            AvatarMask armMask = null,
            AvatarMask legMask = null)
        {
            Stop();
            if (animator == null || primary == null)
                return;

            PrimaryClip = primary;
            LoopClip = pairedLoop;
            ArmClip = armClip;
            LegClip = legClip;

            _hasSecondary = pairedLoop != null;
            _hasArmLayer = armClip != null;
            _hasLegLayer = legClip != null;
            _isBlendingToSecondary = false;
            _inSecondaryLoop = false;
            _blendElapsed = 0f;

            // Yield MechaBoneSync to _arm_/_leg_ clips when they are actively driving gear bones
            if (_mechaSync != null)
            {
                _mechaSync.YieldToArmClip = _hasArmLayer;
                _mechaSync.YieldToLegClip = _hasLegLayer;
            }

            _graph = PlayableGraph.Create("AgaViewerAnimGraph");
            _graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);

            var output = AnimationPlayableOutput.Create(_graph, "Animation", animator);

            int layerCount = 1 + (_hasArmLayer ? 1 : 0) + (_hasLegLayer ? 1 : 0);
            _layerMixer = AnimationLayerMixerPlayable.Create(_graph, layerCount);
            output.SetSourcePlayable(_layerMixer);

            // Layer 0: Base body (or Entry -> Loop mixer for Home poses)
            _baseMixer = AnimationMixerPlayable.Create(_graph, _hasSecondary ? 2 : 1);
            _primaryPlayable = AnimationClipPlayable.Create(_graph, primary);
            _primaryPlayable.SetApplyFootIK(false);
            _primaryPlayable.SetApplyPlayableIK(false);
            _graph.Connect(_primaryPlayable, 0, _baseMixer, 0);
            _baseMixer.SetInputWeight(0, 1f);

            if (_hasSecondary)
            {
                _secondaryPlayable = AnimationClipPlayable.Create(_graph, pairedLoop);
                _secondaryPlayable.SetApplyFootIK(false);
                _secondaryPlayable.SetApplyPlayableIK(false);
                _graph.Connect(_secondaryPlayable, 0, _baseMixer, 1);
                _baseMixer.SetInputWeight(1, 0f);
                _secondaryPlayable.SetTime(0.0);
            }

            _graph.Connect(_baseMixer, 0, _layerMixer, 0);
            _layerMixer.SetInputWeight(0, 1f);

            // Optional Layer 1: Top Gear (_arm_)
            int nextLayer = 1;
            if (_hasArmLayer)
            {
                _armPlayable = AnimationClipPlayable.Create(_graph, armClip);
                _armPlayable.SetApplyFootIK(false);
                _armPlayable.SetApplyPlayableIK(false);
                _graph.Connect(_armPlayable, 0, _layerMixer, nextLayer);
                _layerMixer.SetInputWeight(nextLayer, 1f);
                if (armMask != null && armMask.transformCount > 0)
                    _layerMixer.SetLayerMaskFromAvatarMask((uint)nextLayer, armMask);
                _armPlayable.SetTime(0.0);
                nextLayer++;
            }

            // Optional Layer 2: Bottom Gear (_leg_)
            if (_hasLegLayer)
            {
                _legPlayable = AnimationClipPlayable.Create(_graph, legClip);
                _legPlayable.SetApplyFootIK(false);
                _legPlayable.SetApplyPlayableIK(false);
                _graph.Connect(_legPlayable, 0, _layerMixer, nextLayer);
                _layerMixer.SetInputWeight(nextLayer, 1f);
                if (legMask != null && legMask.transformCount > 0)
                    _layerMixer.SetLayerMaskFromAvatarMask((uint)nextLayer, legMask);
                _legPlayable.SetTime(0.0);
            }

            _graph.Play();
            _graphValid = true;
            IsPlaying = true;
            _primaryPlayable.SetTime(0.0);
            _graph.Evaluate(0f);
        }

        public void ReplayFromStart()
        {
            if (!_graphValid || PrimaryClip == null) return;
            _isBlendingToSecondary = false;
            _inSecondaryLoop = false;
            _blendElapsed = 0f;
            _primaryPlayable.SetTime(0.0);
            _baseMixer.SetInputWeight(0, 1f);
            if (_hasSecondary)
            {
                _secondaryPlayable.SetTime(0.0);
                _baseMixer.SetInputWeight(1, 0f);
            }
            SyncGearLayerTimes(0.0);
            IsPlaying = true;
            _graph.Evaluate(0f);
        }

        public void SetPlaying(bool playing)
        {
            IsPlaying = playing;
        }

        public void Stop()
        {
            if (_mechaSync != null)
            {
                _mechaSync.YieldToArmClip = false;
                _mechaSync.YieldToLegClip = false;
            }

            if (_graphValid && _graph.IsValid())
                _graph.Destroy();
            _graphValid = false;
            _hasSecondary = false;
            _hasArmLayer = false;
            _hasLegLayer = false;
            _isBlendingToSecondary = false;
            _inSecondaryLoop = false;
            PrimaryClip = null;
            LoopClip = null;
            ArmClip = null;
            LegClip = null;
        }

        public void ClearCache()
        {
            _clipCache.Clear();
        }

        private void SyncGearLayerTimes(double bodyTime)
        {
            if (_hasArmLayer && _armPlayable.IsValid() && ArmClip != null)
            {
                double len = Math.Max(0.001, ArmClip.length);
                _armPlayable.SetTime(Loop ? (bodyTime % len) : Math.Min(bodyTime, len));
            }
            if (_hasLegLayer && _legPlayable.IsValid() && LegClip != null)
            {
                double len = Math.Max(0.001, LegClip.length);
                _legPlayable.SetTime(Loop ? (bodyTime % len) : Math.Min(bodyTime, len));
            }
        }

        private void Update()
        {
            if (!_graphValid || !_graph.IsValid() || PrimaryClip == null)
                return;

            if (IsPlaying)
            {
                float dt = Time.deltaTime * PlaybackSpeed;

                if (_hasSecondary && LoopClip != null)
                {
                    if (!_inSecondaryLoop)
                    {
                        double pLen = Math.Max(0.001, PrimaryClip.length);
                        double pTime = _primaryPlayable.GetTime() + dt;
                        float fadeDur = Mathf.Min(CrossfadeDuration, (float)pLen * 0.35f);

                        if (!_isBlendingToSecondary && pTime >= pLen - fadeDur)
                        {
                            _isBlendingToSecondary = true;
                            _blendElapsed = 0f;
                            _secondaryPlayable.SetTime(0.0);
                        }

                        if (_isBlendingToSecondary)
                        {
                            _blendElapsed += dt;
                            float w = fadeDur > 0.001f ? Mathf.Clamp01(_blendElapsed / fadeDur) : 1f;
                            _baseMixer.SetInputWeight(0, 1f - w);
                            _baseMixer.SetInputWeight(1, w);

                            double sLen = Math.Max(0.001, LoopClip.length);
                            double sTime = (_secondaryPlayable.GetTime() + dt) % sLen;
                            _secondaryPlayable.SetTime(sTime);

                            if (w >= 1f)
                            {
                                _inSecondaryLoop = true;
                                _isBlendingToSecondary = false;
                                _baseMixer.SetInputWeight(0, 0f);
                                _baseMixer.SetInputWeight(1, 1f);
                            }
                        }

                        _primaryPlayable.SetTime(Math.Min(pTime, pLen));
                    }
                    else
                    {
                        double sLen = Math.Max(0.001, LoopClip.length);
                        double sTime = _secondaryPlayable.GetTime() + dt;
                        if (Loop)
                        {
                            sTime %= sLen;
                            if (sTime < 0) sTime += sLen;
                        }
                        else if (sTime > sLen)
                        {
                            sTime = sLen;
                            IsPlaying = false;
                        }
                        _secondaryPlayable.SetTime(sTime);
                    }
                }
                else
                {
                    double len = PrimaryClip.length;
                    if (len <= 0.08)
                    {
                        // Static 1-2 frame reference poses (e.g. anim_a01 0.07s, anim_i01 0.00s): hold cleanly at frame 0 without jitter
                        _primaryPlayable.SetTime(0.0);
                        SyncGearLayerTimes(0.0);
                    }
                    else
                    {
                        double nextTime = _primaryPlayable.GetTime() + dt;
                        if (Loop)
                        {
                            nextTime %= len;
                            if (nextTime < 0) nextTime += len;
                        }
                        else if (nextTime > len)
                        {
                            nextTime = len;
                            IsPlaying = false;
                        }
                        _primaryPlayable.SetTime(nextTime);
                        SyncGearLayerTimes(nextTime);
                    }
                }
            }

            _graph.Evaluate(0f);
        }

        private void LateUpdate()
        {
            if (_faceRenderer != null && _faceRenderer.sharedMesh != null && _blendShapeOverrides.Count > 0)
            {
                int count = _faceRenderer.sharedMesh.blendShapeCount;
                foreach (var kv in _blendShapeOverrides)
                {
                    if (kv.Key >= 0 && kv.Key < count)
                        _faceRenderer.SetBlendShapeWeight(kv.Key, kv.Value);
                }
            }
        }

        private void OnDestroy()
        {
            Stop();
            _clipCache.Clear();
        }
    }
}
