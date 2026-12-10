using System;
using System.Collections;
using AgaViewer.Core;
using UnityEngine;

namespace AgaViewer.Viewer
{
    public enum DemoCameraMode
    {
        None,
        BattleIntro,
        BattleWin,
        NativeCutDemo,
        StageCutscene
    }

    /// <summary>
    /// Synchronized cinematic camera controller for Alice Gear Aegis Battle Intro (StageStart),
    /// Battle Win (StageEnd / Victory), native hd/cutdemo camera rigs (_cam), and Gacha Cut-in
    /// stage cameras (CamAnimNode). Automatically yields back to OrbitCameraController if the user
    /// drags or scrolls the mouse.
    /// </summary>
    [DefaultExecutionOrder(60)]
    public sealed class DemoCameraDirector : MonoBehaviour
    {
        public bool AutoDemoCameraEnabled = false;
        public DemoCameraMode ActiveMode { get; private set; } = DemoCameraMode.None;
        public string ActiveCameraLabel { get; private set; } = string.Empty;

        private Camera _cam;
        private OrbitCameraController _orbit;
        private AvatarAnimationPlayer _targetPlayer;
        private Transform _targetAnchor;
        private float _savedFov = 35f;
        private bool _hasSavedFov;

        // Optional native hd/cutdemo or stage camera rig
        private GameObject _nativeCutRoot;
        private Transform _nativeCamNode;
        private Camera _nativeCamComp;
        private Animator _nativeAnimator;
        private float _cutElapsed;

        public void Init(Camera mainCam, OrbitCameraController orbit)
        {
            _cam = mainCam;
            _orbit = orbit;
        }

        public void BindClipPlayback(AvatarAnimationPlayer player, Transform anchor)
        {
            _targetPlayer = player;
            _targetAnchor = anchor;

            if (!AutoDemoCameraEnabled || player == null || player.PrimaryClip == null)
            {
                if (ActiveMode == DemoCameraMode.BattleIntro || ActiveMode == DemoCameraMode.BattleWin)
                    StopDemoCamera();
                return;
            }

            ClipLabelInfo info = player.PrimaryClipInfo;
            if (info.IsBattleIntro)
            {
                StartChoreographedCamera(DemoCameraMode.BattleIntro, "Battle Intro Demo Cam");
            }
            else if (info.IsBattleWin)
            {
                StartChoreographedCamera(DemoCameraMode.BattleWin, "Battle Win Demo Cam");
            }
            else if (ActiveMode == DemoCameraMode.BattleIntro || ActiveMode == DemoCameraMode.BattleWin)
            {
                StopDemoCamera();
            }
        }

        /// <summary>
        /// Loads and plays a native hd/cutdemo bundle (e.g. cut_StageStart_001 / cut_StageEnd_002)
        /// anchored to the active actress's transform, driving Main Camera directly from the game's
        /// official _cam animation track!
        /// </summary>
        public IEnumerator PlayNativeCutDemoAsync(
            AssetBundleManager bundles,
            IndexedCutDemo cutDemo,
            Transform anchor,
            Action<string> onStatus = null)
        {
            StopDemoCamera();
            if (bundles == null || cutDemo == null) yield break;

            _targetAnchor = anchor;
            onStatus?.Invoke($"Loading cutscene camera: {cutDemo.displayName}...");

            AssetBundle bundle = null;
            yield return bundles.LoadBundleAsync(cutDemo.bundleFile, persistent: false, b => bundle = b);
            if (bundle == null)
            {
                onStatus?.Invoke($"Failed to load cutscene bundle: {cutDemo.bundleFile}");
                yield break;
            }

            if (!string.IsNullOrEmpty(cutDemo.prefabPath))
            {
                var req = bundle.LoadAssetAsync<GameObject>(cutDemo.prefabPath);
                yield return req;
                if (req.asset is GameObject prefab)
                {
                    _nativeCutRoot = UnityEngine.Object.Instantiate(prefab);
                    _nativeCutRoot.name = $"CutDemo_{cutDemo.demoId}";
                    if (anchor != null)
                    {
                        _nativeCutRoot.transform.position = anchor.position;
                        _nativeCutRoot.transform.rotation = anchor.rotation;
                    }

                    // Disable embedded cameras/audio so Main Camera renders cleanly using the animated transform
                    foreach (var al in _nativeCutRoot.GetComponentsInChildren<AudioListener>(true))
                        al.enabled = false;
                    foreach (var c in _nativeCutRoot.GetComponentsInChildren<Camera>(true))
                    {
                        if (_nativeCamComp == null)
                        {
                            _nativeCamComp = c;
                            _nativeCamNode = c.transform;
                        }
                        c.enabled = false;
                    }

                    if (_nativeCamNode == null)
                    {
                        foreach (var tr in _nativeCutRoot.GetComponentsInChildren<Transform>(true))
                        {
                            string n = tr.name.ToLowerInvariant();
                            if (n.Contains("cam"))
                            {
                                _nativeCamNode = tr;
                                break;
                            }
                        }
                    }

                    _nativeAnimator = _nativeCutRoot.GetComponentInChildren<Animator>(true);
                    if (_nativeAnimator != null)
                    {
                        _nativeAnimator.enabled = true;
                        _nativeAnimator.speed = 1f;
                        _nativeAnimator.Rebind();
                    }
                }
            }

            if (_nativeCamNode != null)
            {
                SaveFovIfNeeded();
                ActiveMode = DemoCameraMode.NativeCutDemo;
                ActiveCameraLabel = cutDemo.displayName;
                _cutElapsed = 0f;
                if (_orbit != null) _orbit.ExternalControl = true;
                onStatus?.Invoke($"Playing official cutscene camera: {cutDemo.displayName}");
            }
            else
            {
                DestroyNativeCutRoot();
                onStatus?.Invoke($"Cutscene {cutDemo.demoId} has no camera node; using built-in Demo Cam.");
            }
        }

        /// <summary>
        /// Replays an embedded stage cutscene camera (e.g. cut_gacha_chr_*'s CamAnimNode / StageCamera).
        /// </summary>
        public bool PlayStageCutsceneCamera(GameObject stageRoot, string stageLabel)
        {
            StopDemoCamera();
            if (stageRoot == null) return false;

            Transform camNode = null;
            Camera camComp = null;
            foreach (var c in stageRoot.GetComponentsInChildren<Camera>(true))
            {
                camComp = c;
                camNode = c.transform;
                c.enabled = false;
                break;
            }
            if (camNode == null)
            {
                foreach (var tr in stageRoot.GetComponentsInChildren<Transform>(true))
                {
                    if (tr.name.Equals("CamAnimNode", StringComparison.OrdinalIgnoreCase) ||
                        tr.name.Equals("StageCamera", StringComparison.OrdinalIgnoreCase))
                    {
                        camNode = tr;
                        break;
                    }
                }
            }

            if (camNode == null) return false;

            var anim = stageRoot.GetComponentInChildren<Animator>(true);
            if (anim != null)
            {
                anim.enabled = true;
                anim.Rebind();
                anim.Update(0f);
            }

            SaveFovIfNeeded();
            _nativeCamNode = camNode;
            _nativeCamComp = camComp;
            _nativeAnimator = anim;
            ActiveMode = DemoCameraMode.StageCutscene;
            ActiveCameraLabel = $"Stage Cam: {stageLabel}";
            _cutElapsed = 0f;
            if (_orbit != null) _orbit.ExternalControl = true;
            return true;
        }

        public void StopDemoCamera()
        {
            // Only hand the camera back (and re-aim it at the actress) when a demo camera was actually driving it.
            // Load Body / Home Pose / Stop and every cutscene start call this; when idle it used to turn the user's
            // camera toward the actress, reset roll, and clear ExternalControl owned by a playing camera path.
            bool wasActive = ActiveMode != DemoCameraMode.None;
            ActiveMode = DemoCameraMode.None;
            ActiveCameraLabel = string.Empty;
            if (_orbit != null && wasActive)
            {
                _orbit.ExternalControl = false;
                if (_cam != null)
                    SyncOrbitToCurrentCamera();
            }
            if (_hasSavedFov && _cam != null)
            {
                _cam.fieldOfView = _savedFov;
                _hasSavedFov = false;
            }
            DestroyNativeCutRoot();
            _nativeCamNode = null;
            _nativeCamComp = null;
            _nativeAnimator = null;
        }

        private void StartChoreographedCamera(DemoCameraMode mode, string label)
        {
            DestroyNativeCutRoot();
            _nativeCamNode = null;
            _nativeCamComp = null;
            _nativeAnimator = null;

            SaveFovIfNeeded();
            ActiveMode = mode;
            ActiveCameraLabel = label;
            _cutElapsed = 0f;
            if (_orbit != null)
                _orbit.ExternalControl = true;
        }

        private void SaveFovIfNeeded()
        {
            if (!_hasSavedFov && _cam != null)
            {
                _savedFov = _cam.fieldOfView;
                _hasSavedFov = true;
            }
        }

        private void DestroyNativeCutRoot()
        {
            if (_nativeCutRoot != null)
            {
                Destroy(_nativeCutRoot);
                _nativeCutRoot = null;
            }
        }

        private void LateUpdate()
        {
            if (ActiveMode == DemoCameraMode.None || _cam == null)
                return;

            // Release cleanly if the user grabbed the mouse/scroll to orbit manually
            if (_orbit != null && (_orbit.UserTookControlThisFrame || !_orbit.ExternalControl))
            {
                ActiveMode = DemoCameraMode.None;
                ActiveCameraLabel = string.Empty;
                if (_hasSavedFov)
                {
                    _cam.fieldOfView = _savedFov;
                    _hasSavedFov = false;
                }
                DestroyNativeCutRoot();
                _nativeCamNode = null;
                _nativeCamComp = null;
                _nativeAnimator = null;
                return;
            }

            if (ActiveMode == DemoCameraMode.NativeCutDemo || ActiveMode == DemoCameraMode.StageCutscene)
            {
                if (_nativeCamNode == null)
                {
                    StopDemoCamera();
                    return;
                }
                _cam.transform.position = _nativeCamNode.position;
                _cam.transform.rotation = _nativeCamNode.rotation;
                if (_nativeCamComp != null && _nativeCamComp.fieldOfView > 5f && _nativeCamComp.fieldOfView < 120f)
                    _cam.fieldOfView = _nativeCamComp.fieldOfView;
                return;
            }

            if (_targetPlayer == null || _targetPlayer.CurrentClip == null)
            {
                StopDemoCamera();
                return;
            }

            float dur = Mathf.Max(0.1f, _targetPlayer.Duration);
            float t = Mathf.Clamp01(_targetPlayer.CurrentTime / dur);
            Vector3 anchorPos = _targetAnchor != null ? _targetAnchor.position : Vector3.zero;
            float baseFrontYaw = (_targetAnchor != null ? _targetAnchor.eulerAngles.y : 0f) + 180f;

            if (ActiveMode == DemoCameraMode.BattleIntro)
            {
                EvaluateBattleIntroCamera(anchorPos, baseFrontYaw, t);
            }
            else if (ActiveMode == DemoCameraMode.BattleWin)
            {
                bool inVictoryLoop = _targetPlayer.IsInSecondaryLoop ||
                    (_targetPlayer.ActiveClipInfo.Code == "b32" ||
                     _targetPlayer.ActiveClipInfo.Code == "b33" ||
                     _targetPlayer.ActiveClipInfo.Code == "b34");

                if (inVictoryLoop)
                {
                    _cutElapsed += Time.deltaTime * (_targetPlayer.IsPlaying ? _targetPlayer.PlaybackSpeed : 0f);
                    EvaluateBattleWinLoopCamera(anchorPos, baseFrontYaw, _cutElapsed);
                }
                else
                {
                    EvaluateBattleWinEntryCamera(anchorPos, baseFrontYaw, t);
                }
            }
        }

        private void EvaluateBattleIntroCamera(Vector3 anchorPos, float frontYaw, float t)
        {
            // AGA StageStart-inspired 3-beat dynamic launch camera:
            // Beat 1 (0.00-0.30): low dramatic side angle sweep past thrusters
            // Beat 2 (0.30-0.72): hero orbital sweep across front + closing in
            // Beat 3 (0.72-1.00): lock-on push-in framing upper body & face
            float yawOff, pitch, dist, targetY, roll, fov;

            if (t < 0.30f)
            {
                float u = SmoothStep01(t / 0.30f);
                yawOff = Mathf.Lerp(-72f, -42f, u);
                pitch = Mathf.Lerp(-6f, 2f, u);
                dist = Mathf.Lerp(3.35f, 2.75f, u);
                targetY = Mathf.Lerp(0.75f, 0.90f, u);
                roll = Mathf.Lerp(-5.5f, -3.0f, u);
                fov = Mathf.Lerp(43f, 39f, u);
            }
            else if (t < 0.72f)
            {
                float u = SmoothStep01((t - 0.30f) / 0.42f);
                yawOff = Mathf.Lerp(-42f, 20f, u);
                pitch = Mathf.Lerp(2f, 7f, u);
                dist = Mathf.Lerp(2.75f, 1.90f, u);
                targetY = Mathf.Lerp(0.90f, 1.02f, u);
                roll = Mathf.Lerp(-3.0f, 1.5f, u);
                fov = Mathf.Lerp(39f, 33f, u);
            }
            else
            {
                float u = SmoothStep01((t - 0.72f) / 0.28f);
                yawOff = Mathf.Lerp(20f, 6f, u);
                pitch = Mathf.Lerp(7f, 4f, u);
                dist = Mathf.Lerp(1.90f, 1.48f, u);
                targetY = Mathf.Lerp(1.02f, 1.12f, u);
                roll = Mathf.Lerp(1.5f, 0f, u);
                fov = Mathf.Lerp(33f, 30f, u);
            }

            ApplyOrbitShot(anchorPos, frontYaw + yawOff, pitch, dist, targetY, roll, fov);
        }

        private void EvaluateBattleWinEntryCamera(Vector3 anchorPos, float frontYaw, float t)
        {
            // AGA StageEnd-inspired victory celebration camera:
            // Beat 1 (0.00-0.45): high wide hero sweep around the actress
            // Beat 2 (0.45-0.82): dip to dramatic low-to-eye hero shot
            // Beat 3 (0.82-1.00): settle into triumphant portrait framing
            float yawOff, pitch, dist, targetY, roll, fov;

            if (t < 0.45f)
            {
                float u = SmoothStep01(t / 0.45f);
                yawOff = Mathf.Lerp(54f, 14f, u);
                pitch = Mathf.Lerp(15f, 6f, u);
                dist = Mathf.Lerp(3.10f, 2.25f, u);
                targetY = Mathf.Lerp(0.85f, 0.96f, u);
                roll = Mathf.Lerp(3.5f, 0.5f, u);
                fov = Mathf.Lerp(39f, 34f, u);
            }
            else if (t < 0.82f)
            {
                float u = SmoothStep01((t - 0.45f) / 0.37f);
                yawOff = Mathf.Lerp(14f, -14f, u);
                pitch = Mathf.Lerp(6f, 2f, u);
                dist = Mathf.Lerp(2.25f, 1.72f, u);
                targetY = Mathf.Lerp(0.96f, 1.04f, u);
                roll = Mathf.Lerp(0.5f, -1.5f, u);
                fov = Mathf.Lerp(34f, 31f, u);
            }
            else
            {
                float u = SmoothStep01((t - 0.82f) / 0.18f);
                yawOff = Mathf.Lerp(-14f, -6f, u);
                pitch = Mathf.Lerp(2f, 5f, u);
                dist = Mathf.Lerp(1.72f, 1.60f, u);
                targetY = Mathf.Lerp(1.04f, 1.06f, u);
                roll = Mathf.Lerp(-1.5f, 0f, u);
                fov = Mathf.Lerp(31f, 32f, u);
            }

            ApplyOrbitShot(anchorPos, frontYaw + yawOff, pitch, dist, targetY, roll, fov);
        }

        private void EvaluateBattleWinLoopCamera(Vector3 anchorPos, float frontYaw, float elapsed)
        {
            // Gentle victory result showcase orbit matching AGA's post-battle results screen
            float yawOff = -6f + Mathf.Sin(elapsed * 0.42f) * 16f;
            float pitch = 5f + Mathf.Sin(elapsed * 0.28f) * 2.5f;
            float dist = 1.65f + Mathf.Sin(elapsed * 0.35f) * 0.12f;
            ApplyOrbitShot(anchorPos, frontYaw + yawOff, pitch, dist, 1.04f, 0f, 32f);
        }

        private void ApplyOrbitShot(Vector3 anchorPos, float yaw, float pitch, float dist, float targetY, float roll, float fov)
        {
            Vector3 target = anchorPos + new Vector3(0f, targetY, 0f);
            Quaternion rot = Quaternion.Euler(pitch, yaw, roll);
            _cam.transform.rotation = rot;
            _cam.transform.position = target - (rot * Vector3.forward * dist);
            _cam.fieldOfView = fov;
        }

        private void SyncOrbitToCurrentCamera()
        {
            if (_orbit == null || _cam == null) return;
            Vector3 anchor = _targetAnchor != null ? _targetAnchor.position + new Vector3(0f, 0.95f, 0f) : _orbit.Target;
            _orbit.AlignToInGameCamera(_cam.transform.position, anchor);
        }

        private static float SmoothStep01(float x)
        {
            x = Mathf.Clamp01(x);
            return x * x * (3f - 2f * x);
        }

        private void OnDestroy()
        {
            DestroyNativeCutRoot();
        }
    }
}
