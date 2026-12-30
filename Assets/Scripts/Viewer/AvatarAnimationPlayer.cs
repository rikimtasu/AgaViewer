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
        private GameObject _homeFaceObject;
        private IReadOnlyList<GameObject> _btlFaceObjects;
        private GameObject _btlFace02;
        private GameObject _btlFace03;
        private bool _usingNativeLowPolyBattleFace;

        // Cached BlendShape indices on mesh_face_hom for O(1) per-frame auto expression animation
        private int _bsBrowJoy = -1, _bsBrowSad = -1, _bsBrowAngry = -1, _bsBrowHuh = -1;
        private int _bsEyesPati = -1, _bsEyesJoy = -1, _bsEyesSurprised = -1, _bsEyesHuh = -1, _bsEyesWobbly = -1;
        private int _bsMouthSmile = -1, _bsMouthJoy = -1, _bsMouthSad = -1, _bsMouthSurprised = -1, _bsMouthPaku1 = -1, _bsMouthPaku2 = -1;
        private float[] _autoWeights;
        private float[] _autoTargets;
        private float _blinkTimer;
        private float _nextBlinkInterval = 3.2f;

        public string ActiveAutoExpressionLabel { get; private set; } = "Neutral";

        public AnimationClip PrimaryClip { get; private set; }
        public AnimationClip LoopClip { get; private set; }
        public AnimationClip ArmClip { get; private set; }
        public AnimationClip LegClip { get; private set; }
        public string CurrentClipBundleFile { get; private set; }
        public string CurrentClipAssetPath { get; private set; }
        public IReadOnlyDictionary<int, float> BlendShapeOverrides => _blendShapeOverrides;
        // Temporary weights stay separate so an autosave during preview only stores committed edits.
        internal Dictionary<int, float> ExpressionPreview;

        public AnimationClip CurrentClip => _inSecondaryLoop && LoopClip != null ? LoopClip : PrimaryClip;
        public string CurrentClipName => PrimaryClip != null ? PrimaryClip.name : "(None)";
        public bool IsInSecondaryLoop => _inSecondaryLoop;
        public ClipLabelInfo PrimaryClipInfo { get; private set; }
        public ClipLabelInfo ActiveClipInfo => _inSecondaryLoop && LoopClip != null ? AnimationLabeler.Describe(LoopClip.name) : PrimaryClipInfo;

        public string ActiveStageLabel
        {
            get
            {
                if (PrimaryClip == null) return "(None)";

                // Describe the clip that is ACTUALLY driving the rig right now (loop clip once chained), not always the entry clip.
                bool looping = _inSecondaryLoop && LoopClip != null;
                AnimationClip playing = looping ? LoopClip : PrimaryClip;
                string label = AnimationLabeler.Describe(playing.name).DisplayLabel;

                if (LoopClip != null)
                    label += looping ? $"  [Loop stage, entry: {PrimaryClip.name}]" : $"  [Entry stage, then loops: {LoopClip.name}]";

                // Gear layers are reported independently of looping (previously hidden whenever a loop clip existed).
                if (_hasArmLayer && _hasLegLayer) label += $"  [+TopGear {ArmClip.name} | +BtmGear {LegClip.name}]";
                else if (_hasArmLayer) label += $"  [+TopGear {ArmClip.name}]";
                else if (_hasLegLayer) label += $"  [+BtmGear {LegClip.name}]";
                return label;
            }
        }

        public bool IsPlaying { get; private set; } = true;
        public bool Loop { get; set; } = true;
        public bool AutoChainEntryToLoop { get; set; } = true;
        public bool SyncGearTracks { get; set; } = true;
        public bool AutoPairedFaceExpression { get; set; } = true;
        public float PlaybackSpeed { get; set; } = 1.0f;

        public bool PreviewRange { get; private set; }
        public float PreviewStart { get; private set; }
        public float PreviewEnd { get; private set; }
        private float SampleInterval => 1f / Mathf.Max(1f, CurrentClip.frameRate);

        private void CancelEntryFade()
        {
            if (!_isBlendingToSecondary) return;
            _isBlendingToSecondary = false;
            _blendElapsed = 0f;
            _baseMixer.SetInputWeight(0, 1f);
            _baseMixer.SetInputWeight(1, 0f);
        }

        public void MarkPreview(bool start)
        {
            if (!_graphValid || CurrentClip == null) return;
            float step = Mathf.Min(Duration, SampleInterval);
            if (!PreviewRange) { PreviewStart = 0f; PreviewEnd = Duration; }
            if (start)
            {
                PreviewStart = Mathf.Clamp(CurrentTime, 0f, Duration - step);
                if (PreviewEnd - PreviewStart < step) PreviewEnd = Duration;
            }
            else
            {
                PreviewEnd = Mathf.Clamp(CurrentTime, step, Duration);
                if (PreviewEnd - PreviewStart < step) PreviewStart = 0f;
            }
            PreviewRange = true;
            CancelEntryFade();
            CurrentTime = Mathf.Clamp(CurrentTime, PreviewStart, PreviewEnd);
        }

        public void ClearPreview() => PreviewRange = false;

        public void StepSample(int direction)
        {
            if (!_graphValid || CurrentClip == null) return;
            IsPlaying = false;
            CancelEntryFade();
            CurrentTime = Mathf.Clamp(CurrentTime + direction * SampleInterval,
                PreviewRange ? PreviewStart : 0f, PreviewRange ? PreviewEnd : Duration);
        }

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

        public void BindFaceRenderer(SkinnedMeshRenderer face, GameObject homeFace = null, IReadOnlyList<GameObject> btlFaces = null)
        {
            ExpressionPreview = null;
            _faceRenderer = face;
            _homeFaceObject = homeFace != null ? homeFace : (face != null ? face.gameObject : null);
            _btlFaceObjects = btlFaces;
            _btlFace02 = null;
            _btlFace03 = null;
            if (btlFaces != null)
            {
                for (int i = 0; i < btlFaces.Count; i++)
                {
                    if (btlFaces[i] == null) continue;
                    string n = btlFaces[i].name.ToLowerInvariant();
                    if (n.StartsWith("mesh_face_02")) _btlFace02 = btlFaces[i];
                    else if (n.StartsWith("mesh_face_03")) _btlFace03 = btlFaces[i];
                }
            }
            CacheBlendShapeIndices();
            _blendShapeOverrides.Clear();
        }

        private void CacheBlendShapeIndices()
        {
            _bsBrowJoy = _bsBrowSad = _bsBrowAngry = _bsBrowHuh = -1;
            _bsEyesPati = _bsEyesJoy = _bsEyesSurprised = _bsEyesHuh = _bsEyesWobbly = -1;
            _bsMouthSmile = _bsMouthJoy = _bsMouthSad = _bsMouthSurprised = _bsMouthPaku1 = _bsMouthPaku2 = -1;
            _autoWeights = null;
            _autoTargets = null;

            if (_faceRenderer == null || _faceRenderer.sharedMesh == null) return;
            var mesh = _faceRenderer.sharedMesh;
            int cnt = mesh.blendShapeCount;
            if (cnt <= 0) return;

            _autoWeights = new float[cnt];
            _autoTargets = new float[cnt];

            _bsBrowJoy = mesh.GetBlendShapeIndex("brow_joy");
            _bsBrowSad = mesh.GetBlendShapeIndex("brow_sad");
            _bsBrowAngry = mesh.GetBlendShapeIndex("brow_angry");
            _bsBrowHuh = mesh.GetBlendShapeIndex("brow_huh");
            _bsEyesPati = mesh.GetBlendShapeIndex("eyes_pati");
            _bsEyesJoy = mesh.GetBlendShapeIndex("eyes_joy");
            _bsEyesSurprised = mesh.GetBlendShapeIndex("eyes_surprised");
            _bsEyesHuh = mesh.GetBlendShapeIndex("eyes_huh");
            _bsEyesWobbly = mesh.GetBlendShapeIndex("eyes_wobbly");
            _bsMouthSmile = mesh.GetBlendShapeIndex("mouth_smile");
            _bsMouthJoy = mesh.GetBlendShapeIndex("mouth_joy");
            _bsMouthSad = mesh.GetBlendShapeIndex("mouth_sad");
            _bsMouthSurprised = mesh.GetBlendShapeIndex("mouth_surprised");
            _bsMouthPaku1 = mesh.GetBlendShapeIndex("mouth_paku1");
            _bsMouthPaku2 = mesh.GetBlendShapeIndex("mouth_paku2");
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

            if (primary.empty)
            {
                onStatus?.Invoke($"Empty placeholder clip in game files (0 curves): {primary.name}");
                yield break;
            }

            // Use Unity's exact native motion type (covers all 17,995 clips accurately, including non-humanoid _hom stubs)
            bool needsHumanoid = primary.isHumanMotion;

            // 1. Auto-load paired seamless Loop clip for Home Entry (nXX->oXX, pXX->qXX)
            AnimationClip pairedLoop = null;
            if (AutoChainEntryToLoop && catalog != null)
            {
                if (catalog.TryFindPairedLoopClip(clipAssetPath, out string loopBundle, out string loopPath))
                {
                    yield return LoadClipCachedAsync(bundles, loopBundle, loopPath, c => pairedLoop = c, null);
                    if (pairedLoop != null && pairedLoop.empty)
                        pairedLoop = null;
                }
            }

            // 2. For Battle/Hangar _chr_ clips, auto-load companion _arm_ and _leg_ gear clips!
            AnimationClip armClip = null;
            AnimationClip legClip = null;
            if (!needsHumanoid && SyncGearTracks && catalog != null)
            {
                catalog.FindCompanionGearClips(clipAssetPath, out string armBundle, out string armPath, out string legBundle, out string legPath);
                if (!string.IsNullOrEmpty(armPath))
                {
                    yield return LoadClipCachedAsync(bundles, armBundle, armPath, c => armClip = c, null);
                    if (armClip != null && armClip.empty) armClip = null;
                }
                if (!string.IsNullOrEmpty(legPath))
                {
                    yield return LoadClipCachedAsync(bundles, legBundle, legPath, c => legClip = c, null);
                    if (legClip != null && legClip.empty) legClip = null;
                }
            }

            // 3. Auto-switch DisplayMode cleanly, one way only:
            //    - Battle/Generic clips switch Home -> Battle so _btl skirt/sleeves/gear animate properly
            //    - Battle is sticky: Home Humanoid clips (poses, auto-played home pose after a body
            //      load, stage poses, scene-restore clip replay, ...) must NOT switch Battle -> Home,
            //      otherwise any part/pose/scene change silently drops the user out of Battle mode.
            //      Battle persists until the user manually switches to Home (Home Mode button, or a
            //      scene restore whose saved mode is Home). The Humanoid/Generic animator rig below
            //      still follows the clip itself, independent of the display outfit set.
            if (!needsHumanoid && assembler.DisplayMode == AvatarDisplayMode.Home)
            {
                assembler.SetDisplayMode(AvatarDisplayMode.Battle);
            }

            // 3b. Auto-pair facial expression rig with the animation clip:
            //     - Home Humanoid clips (_hom) drive 19 BlendShapes directly on mesh_face_hom
            //     - Battle / Hangar / Intro / Win / Skill clips (_chr_) drive smooth matched 19-BlendShape expressions
            //       on mesh_face_hom synced to the clip's live f01/f02/f03 m_IsActive signals + clip action mood!
            if (AutoPairedFaceExpression)
            {
                ClearBlendShapeOverrides();
                bool useHomRig = needsHumanoid || assembler.UseBlendShapeFaceInBattle;
                assembler.SetFaceRigMode(useHomeBlendShapeFace: useHomRig);
                BindFaceRenderer(assembler.FaceRenderer, assembler.HomeFaceObject, assembler.BattleFaceObjects);
                _usingNativeLowPolyBattleFace = !needsHumanoid && !useHomRig && _btlFaceObjects != null && _btlFaceObjects.Count > 0;
                _blinkTimer = 0f;
            }
            else
            {
                _usingNativeLowPolyBattleFace = !needsHumanoid && !assembler.UseBlendShapeFaceInBattle && _btlFaceObjects != null && _btlFaceObjects.Count > 0;
            }

            // 3c. Auto-toggle overlapping Shot vs Melee weapon visibility when both are equipped simultaneously
            ClipLabelInfo primaryInfo = AnimationLabeler.Describe(primary.name);
            string pCode = primaryInfo.Code ?? string.Empty;
            bool isShotAnim = pCode.StartsWith("a") || pCode.StartsWith("b") || pCode.StartsWith("y") ||
                              pCode == "u01" || pCode == "u02" || pCode == "u101";
            bool isMeleeAnim = pCode.StartsWith("c") || pCode.StartsWith("d") || pCode.StartsWith("x");
            assembler.SyncWeaponVisibilityForClip(isShotAnim, isMeleeAnim);

            // 4. Switch Animator rig (Humanoid for Home clips, dynamic Generic Avatar for Battle clips) & Rebind
            assembler.EnsureAvatarRig(needsHumanoid);
            _mechaSync = assembler.CharacterRoot != null ? assembler.CharacterRoot.GetComponent<MechaBoneSync>() : null;

            PlayClips(assembler.Animator, primary, pairedLoop, armClip, legClip, bundles.MaskArm, bundles.MaskLeg);
            CurrentClipBundleFile = bundleFile;
            CurrentClipAssetPath = clipAssetPath;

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
            PrimaryClipInfo = AnimationLabeler.Describe(primary.name);
            LoopClip = pairedLoop;
            ArmClip = armClip;
            LegClip = legClip;

            _hasSecondary = pairedLoop != null;
            _hasArmLayer = armClip != null;
            _hasLegLayer = legClip != null;
            _isBlendingToSecondary = false;
            _inSecondaryLoop = false;
            _blendElapsed = 0f;

            // Yield MechaBoneSync to _arm_/_leg_ clips both on companion layers AND standalone gear skill clips
            if (_mechaSync != null)
            {
                string pLower = primary.name.ToLowerInvariant();
                bool primaryIsArm = pLower.Contains("_arm_") || pLower.EndsWith("_arm");
                bool primaryIsLeg = pLower.Contains("_leg_") || pLower.EndsWith("_leg");
                _mechaSync.YieldToArmClip = _hasArmLayer || primaryIsArm;
                _mechaSync.YieldToLegClip = _hasLegLayer || primaryIsLeg;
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
            if (PreviewRange) { CurrentTime = PreviewStart; IsPlaying = true; return; }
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
            ClearPreview();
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
            _usingNativeLowPolyBattleFace = false;
            ActiveAutoExpressionLabel = "Neutral";
            PrimaryClip = null;
            LoopClip = null;
            ArmClip = null;
            LegClip = null;
            CurrentClipBundleFile = null;
            CurrentClipAssetPath = null;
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

                if (PreviewRange)
                {
                    float t = CurrentTime;
                    CurrentTime = PreviewStart + Mathf.Repeat(Mathf.Max(0f, t - PreviewStart) + dt, PreviewEnd - PreviewStart);
                    return; // CurrentTime evaluates the graph and synchronizes the gear layers.
                }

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

                        double clampedPrimary = Math.Min(pTime, pLen);
                        _primaryPlayable.SetTime(clampedPrimary);
                        SyncGearLayerTimes(clampedPrimary);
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
                        SyncGearLayerTimes(sTime);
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
            var weights = ExpressionPreview ?? _blendShapeOverrides;
            if (weights.Count > 0)
            {
                // Manual Face tab preset/slider overrides take priority
                if (_homeFaceObject != null && !_homeFaceObject.activeSelf)
                    _homeFaceObject.SetActive(true);
                if (_btlFaceObjects != null)
                {
                    for (int i = 0; i < _btlFaceObjects.Count; i++)
                    {
                        if (_btlFaceObjects[i] != null && _btlFaceObjects[i].activeSelf)
                            _btlFaceObjects[i].SetActive(false);
                    }
                }

                if (_faceRenderer != null && _faceRenderer.sharedMesh != null)
                {
                    int count = _faceRenderer.sharedMesh.blendShapeCount;
                    foreach (var kv in weights)
                    {
                        if (kv.Key >= 0 && kv.Key < count)
                            _faceRenderer.SetBlendShapeWeight(kv.Key, kv.Value);
                    }
                }
                ActiveAutoExpressionLabel = "Manual Override";
                return;
            }

            if (!_graphValid || PrimaryClip == null)
                return;

            if (PrimaryClip.isHumanMotion)
            {
                // Home Humanoid clips natively animate all 19 BlendShapes directly via PlayableGraph
                ActiveAutoExpressionLabel = "Native Home BlendShapes";
                return;
            }

            if (_usingNativeLowPolyBattleFace && _btlFaceObjects != null && _btlFaceObjects.Count > 0)
            {
                // Raw low-poly native _btl face swap mode (optional)
                if (_homeFaceObject != null && _homeFaceObject.activeSelf)
                    _homeFaceObject.SetActive(false);

                bool anyActive = false;
                for (int i = 0; i < _btlFaceObjects.Count; i++)
                {
                    if (_btlFaceObjects[i] != null && _btlFaceObjects[i].activeSelf)
                    {
                        anyActive = true;
                        break;
                    }
                }
                if (!anyActive && _btlFaceObjects[0] != null)
                    _btlFaceObjects[0].SetActive(true);
                ActiveAutoExpressionLabel = "Native Battle Swap Mesh";
                return;
            }

            if (AutoPairedFaceExpression && _faceRenderer != null && _autoWeights != null && _autoTargets != null)
            {
                UpdateAutoBattleBlendShapeExpression();
            }
        }

        private void UpdateAutoBattleBlendShapeExpression()
        {
            Array.Clear(_autoTargets, 0, _autoTargets.Length);

            ClipLabelInfo info = ActiveClipInfo;
            string code = info.Code ?? string.Empty;
            float normT = Duration > 0.08f ? Mathf.Clamp01(CurrentTime / Duration) : 0.5f;

            // Live frame-by-frame expression signals baked into Battle clips (mesh_face_02_btl / mesh_face_03_btl m_IsActive)
            bool f02Active = _btlFace02 != null && _btlFace02.activeSelf;
            bool f03Active = _btlFace03 != null && _btlFace03.activeSelf;

            bool allowBlink = false;

            if (info.IsBattleWin || code == "b31" || code == "b32" || code == "b33" || code == "b34" || code == "u02")
            {
                // Battle Win & Victory Result Loops: joyful victory smile (extra bright when f03 smile track triggers!)
                // Note: AGA's eyes_joy / mouth_joy / mouth_smile are discrete swap morphs and must be 0 or 100
                // (partial weights like 30 or 85 leave the open/closed eye or mouth geometry half-clipped into the face).
                if (f03Active || code == "b31")
                {
                    SetAutoTarget(_bsBrowJoy, 100f);
                    SetAutoTarget(_bsEyesJoy, 100f);
                    SetAutoTarget(_bsMouthJoy, 100f);
                    ActiveAutoExpressionLabel = "Victory Joy (Synced)";
                }
                else if (f02Active && (code == "b28" || code == "b29" || code == "b30"))
                {
                    SetAutoTarget(_bsBrowJoy, 80f);
                    SetAutoTarget(_bsMouthSmile, 100f);
                    allowBlink = true;
                    ActiveAutoExpressionLabel = "Victory Smile (Wing)";
                }
                else
                {
                    SetAutoTarget(_bsBrowJoy, 80f);
                    SetAutoTarget(_bsMouthSmile, 100f);
                    allowBlink = true;
                    ActiveAutoExpressionLabel = "Victory Smile";
                }
            }
            else if (info.IsBattleIntro || code == "u01" || code == "u101")
            {
                // Battle Intro (Stage Start): confident determined launch look
                SetAutoTarget(_bsBrowAngry, f02Active ? 75f : 50f);
                SetAutoTarget(_bsMouthSmile, f02Active ? 0f : 100f);
                allowBlink = !f02Active;
                ActiveAutoExpressionLabel = "Battle Intro (Determined)";
            }
            else if (code == "b19" || code == "b22" || code == "b35")
            {
                // Stagger / Hit / Knockback: wince expression
                SetAutoTarget(_bsBrowSad, 100f);
                SetAutoTarget(_bsEyesPati, 100f);
                SetAutoTarget(_bsMouthSad, 100f);
                ActiveAutoExpressionLabel = "Hit / Wince";
            }
            else if (code.StartsWith("d") || code.StartsWith("x"))
            {
                // Melee Combo Slashes & SP Melee: intense battle shout peaking mid-swing!
                float peak = Mathf.Sin(normT * Mathf.PI);
                SetAutoTarget(_bsBrowAngry, 100f);
                SetAutoTarget(_bsMouthPaku2, 95f * peak);
                ActiveAutoExpressionLabel = "Melee Battle Shout";
            }
            else if (code == "b11" || code == "b12" || code.StartsWith("y"))
            {
                // Charge Shot / SP Shot: intense focus + firing shout
                float peak = Mathf.Sin(normT * Mathf.PI);
                SetAutoTarget(_bsBrowAngry, 90f);
                SetAutoTarget(_bsMouthPaku2, 85f * peak);
                ActiveAutoExpressionLabel = "Charge Shot Shout";
            }
            else if (code.StartsWith("e") || code.StartsWith("s") || code.StartsWith("r") || code.StartsWith("v") || code.StartsWith("w"))
            {
                // SP / Active Skills: honor live f02/f03 keyframes with dramatic skill shout!
                if (f03Active)
                {
                    SetAutoTarget(_bsBrowAngry, 100f);
                    SetAutoTarget(_bsMouthPaku2, 100f);
                    ActiveAutoExpressionLabel = "SP Skill Climax (Synced)";
                }
                else if (f02Active)
                {
                    SetAutoTarget(_bsBrowAngry, 90f);
                    SetAutoTarget(_bsEyesPati, 100f);
                    ActiveAutoExpressionLabel = "SP Skill Focus (Synced)";
                }
                else
                {
                    float peak = Mathf.Sin(normT * Mathf.PI);
                    SetAutoTarget(_bsBrowAngry, 85f);
                    SetAutoTarget(_bsMouthPaku1, 70f * peak);
                    ActiveAutoExpressionLabel = "Skill / SP Focus";
                }
            }
            else if (info.Category == AnimCategory.BattleAttack || code.StartsWith("b0"))
            {
                // Shot Fire Bursts / Rapid Fire: focused combat expression
                SetAutoTarget(_bsBrowAngry, 75f);
                SetAutoTarget(_bsMouthPaku1, 45f);
                ActiveAutoExpressionLabel = "Shot Fire Focus";
            }
            else if (info.Category == AnimCategory.Hangar || code == "b37")
            {
                // Hangar Casual / Gear & Area Standby: friendly calm smile + natural blink
                SetAutoTarget(_bsBrowJoy, 50f);
                SetAutoTarget(_bsMouthSmile, 100f);
                allowBlink = true;
                ActiveAutoExpressionLabel = "Hangar Smile";
            }
            else
            {
                // Battle Flight / Boost / Melee Stance / Guard / Hover Idle
                if (f02Active)
                {
                    SetAutoTarget(_bsBrowAngry, 85f);
                    ActiveAutoExpressionLabel = "Combat Ready (Synced)";
                }
                else
                {
                    SetAutoTarget(_bsBrowAngry, 55f);
                    allowBlink = true;
                    ActiveAutoExpressionLabel = "Battle Focus";
                }
            }

            // Add subtle natural eye blink on calm / idle / victory / stance poses
            if (allowBlink && _bsEyesPati >= 0 && (_bsEyesJoy < 0 || _autoTargets[_bsEyesJoy] < 50f))
            {
                _blinkTimer += Time.deltaTime;
                if (_blinkTimer >= _nextBlinkInterval)
                {
                    float bt = _blinkTimer - _nextBlinkInterval;
                    const float blinkDur = 0.16f;
                    if (bt < blinkDur)
                    {
                        float blinkWeight = Mathf.Sin((bt / blinkDur) * Mathf.PI) * 100f;
                        _autoTargets[_bsEyesPati] = Mathf.Max(_autoTargets[_bsEyesPati], blinkWeight);
                    }
                    else
                    {
                        _blinkTimer = 0f;
                        _nextBlinkInterval = 2.6f + ((Time.frameCount * 37) % 20) * 0.12f;
                    }
                }
            }

            float step = Mathf.Max(20f, Time.deltaTime * 750f);
            int count = Mathf.Min(_autoWeights.Length, _faceRenderer.sharedMesh.blendShapeCount);
            for (int i = 0; i < count; i++)
            {
                // Snap discrete swap-mesh BlendShapes (eyes_joy/surprised/huh/wobbly, mouth_joy/smile/sad/surprised)
                // directly to 0 or 100 so they never linger half-clipped inside the face mesh during transitions.
                bool isDiscreteSwap =
                    i == _bsEyesJoy || i == _bsEyesSurprised || i == _bsEyesHuh || i == _bsEyesWobbly ||
                    i == _bsMouthJoy || i == _bsMouthSmile || i == _bsMouthSad || i == _bsMouthSurprised;

                _autoWeights[i] = isDiscreteSwap
                    ? (_autoTargets[i] >= 50f ? 100f : 0f)
                    : Mathf.MoveTowards(_autoWeights[i], _autoTargets[i], step);
                _faceRenderer.SetBlendShapeWeight(i, _autoWeights[i]);
            }
        }

        private void SetAutoTarget(int index, float weight)
        {
            if (index >= 0 && _autoTargets != null && index < _autoTargets.Length)
                _autoTargets[index] = Mathf.Clamp(weight, 0f, 100f);
        }

        private void OnDestroy()
        {
            Stop();
            _clipCache.Clear();
        }
    }
}
