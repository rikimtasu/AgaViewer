using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using AgaViewer.Core;
using UnityEngine;
using UnityEngine.XR;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Native PCVR (OpenXR) runtime controller for AgaViewer.
    /// Manages on-demand OpenXR session start/stop via Unity XR Plug-in Management,
    /// 6DoF HMD & controller tracking, thumbstick locomotion, snap/smooth turning,
    /// world scale, eye height offset, and one-click recentering in front of the active actress.
    /// </summary>
    public sealed class NativeVrController : MonoBehaviour
    {
        public bool IsVrActive { get; private set; }
        public bool IsInitializing { get; private set; }
        public string StatusMessage { get; private set; } = "VR Inactive";
        public string ActiveHmdName { get; private set; } = string.Empty;

        // Comfort & tuning settings
        public float VrRenderScale = 1.0f;
        public float WorldScale = 1.0f;       // 1.0 = true 1:1 life-size, 0.5 = tabletop miniature, 2.0 = giant
        public float HeightOffset = 0.0f;     // meters added to CameraOffset.y (useful for seated VR)
        public float MoveSpeed = 1.8f;        // m/s
        public bool SnapTurn = true;
        public float SnapTurnAngle = 30f;     // degrees
        public float SmoothTurnSpeed = 90f;   // deg/s
        public bool ShowControllers = true;

        /// <summary>
        /// Optional anchor transform (active actress root) used by RecenterToCharacter().
        /// </summary>
        public Transform CharacterAnchor;

        /// <summary>
        /// Invoked whenever VR status or active state changes so the UI can mirror the status message.
        /// </summary>
        public Action<string> OnStatusChanged;

        /// <summary>
        /// Invoked after VR shuts down so desktop systems (FoV, ViewportSupersampler) can resync cleanly.
        /// </summary>
        public Action OnVrExited;

        private Camera _mainCam;
        private OrbitCameraController _orbitCam;
        private Transform _origCamParent;
        private float _origNearClip = 0.05f;
        private float _origFov = 35f;
        private Vector3 _preVrCamPos;
        private Vector3 _preVrLookTarget;
        private bool _hasPreVrPose;

        private GameObject _vrRig;
        private Transform _cameraOffset;
        private GameObject _leftHandVisual;
        private GameObject _rightHandVisual;

        private bool _snapTurnArmed = true;
        private bool _prevRecenterBtn;
        private Coroutine _initRoutine;
        private Coroutine _restoreDesktopRoutine;

        public void Init(Camera mainCamera, OrbitCameraController orbitCam)
        {
            if (_orbitCam != null)
                _orbitCam.OnCameraReframed -= HandleCameraReframed;

            _mainCam = mainCamera;
            _orbitCam = orbitCam;

            if (_orbitCam != null)
                _orbitCam.OnCameraReframed += HandleCameraReframed;

            // Keep stereoTargetEye = None while in desktop mode so Unity never applies stale XR matrices
            if (_mainCam != null && !IsVrActive)
                _mainCam.stereoTargetEye = StereoTargetEyeMask.None;
        }

        private void HandleCameraReframed(Vector3 camWorldPos, Vector3 lookAtWorldPos)
        {
            if (IsVrActive)
                AlignRigToViewpoint(camWorldPos, lookAtWorldPos);
        }

        public void ToggleVr()
        {
            if (IsInitializing) return;
            if (IsVrActive)
                ExitVr();
            else
                EnterVr();
        }

        public void EnterVr()
        {
            if (IsVrActive || IsInitializing) return;
            if (_restoreDesktopRoutine != null)
            {
                StopCoroutine(_restoreDesktopRoutine);
                _restoreDesktopRoutine = null;
            }
            if (_initRoutine != null) StopCoroutine(_initRoutine);
            _initRoutine = StartCoroutine(EnterVrRoutine());
        }

        public void ExitVr()
        {
            if (_initRoutine != null)
            {
                StopCoroutine(_initRoutine);
                _initRoutine = null;
            }
            if (_restoreDesktopRoutine != null)
            {
                StopCoroutine(_restoreDesktopRoutine);
                _restoreDesktopRoutine = null;
            }
            IsInitializing = false;
            IsVrActive = false;

            Application.onBeforeRender -= UpdateHeadPoseBeforeRender;

            // Capture current world pose before tearing down rig/XR so desktop view resumes smoothly here
            Vector3 exitPos = _mainCam != null ? _mainCam.transform.position : Vector3.zero;
            Quaternion exitRot = _mainCam != null ? _mainCam.transform.rotation : Quaternion.identity;

            // 1. Stop & deinitialize OpenXR FIRST so XRDisplaySubsystem stops overriding camera projection/aspect
            StopAndDeinitializeXrManager();

            // 2. Detach camera from VR rig & restore desktop camera settings/matrices
            if (_mainCam != null)
            {
                _mainCam.transform.SetParent(_origCamParent, worldPositionStays: true);
                _mainCam.transform.localScale = Vector3.one;
                _mainCam.nearClipPlane = _origNearClip;
                _mainCam.fieldOfView = _origFov;
                _mainCam.stereoTargetEye = StereoTargetEyeMask.None;
                ResetDesktopCameraMatrices(_mainCam);
            }

            if (_orbitCam != null)
            {
                _orbitCam.VrActive = false;
                if (_mainCam != null)
                    _orbitCam.SyncFromTransform(exitPos, exitRot, 0f);
            }

            SetHandVisualsActive(false);

            ActiveHmdName = string.Empty;
            OnVrExited?.Invoke();

            // 3. Re-reset aspect & projection over the next 3 frames after render-thread XR teardown finishes
            if (isActiveAndEnabled && gameObject.activeInHierarchy)
                _restoreDesktopRoutine = StartCoroutine(RestoreDesktopCameraRoutine());

            SetStatus("VR: OFF (returned to desktop mode)");
            AgaDebugLog.Info("VR", "Exited native VR session.");
            Debug.Log("[AgaViewer VR] Exited native VR session and restored desktop camera.");
        }

        private static void ResetDesktopCameraMatrices(Camera cam)
        {
            if (cam == null) return;
            cam.stereoTargetEye = StereoTargetEyeMask.None;
            cam.rect = new Rect(0f, 0f, 1f, 1f);
            cam.ResetWorldToCameraMatrix();
            cam.ResetStereoViewMatrices();
            cam.ResetStereoProjectionMatrices();
            // Explicitly force desktop aspect then ResetAspect() so Unity recalculates from live pixelRect/Screen
            if (Screen.width > 0 && Screen.height > 0)
                cam.aspect = (float)Screen.width / Screen.height;
            cam.ResetAspect();
            cam.ResetProjectionMatrix();
        }

        private IEnumerator RestoreDesktopCameraRoutine()
        {
            for (int frame = 0; frame < 3; frame++)
            {
                yield return null;
                if (IsVrActive || IsInitializing)
                {
                    _restoreDesktopRoutine = null;
                    yield break;
                }
                if (_mainCam != null)
                {
                    _mainCam.fieldOfView = _origFov;
                    ResetDesktopCameraMatrices(_mainCam);
                }
                OnVrExited?.Invoke();
            }
            _restoreDesktopRoutine = null;
        }

        public void SetVrRenderScale(float scale)
        {
            VrRenderScale = Mathf.Clamp(scale, 0.6f, 2.0f);
            if (IsVrActive)
                XRSettings.eyeTextureResolutionScale = VrRenderScale;
        }

        public void AlignRigToViewpoint(Vector3 cameraWorldPos, Vector3 lookAtWorldPos)
        {
            if (_vrRig == null) return;

            float floorY = CharacterAnchor != null
                ? CharacterAnchor.position.y
                : Mathf.Max(0f, cameraWorldPos.y - 1.45f);

            Vector3 desiredRigPos = new Vector3(cameraWorldPos.x, floorY, cameraWorldPos.z);

            Vector3 lookDirXZ = lookAtWorldPos - cameraWorldPos;
            lookDirXZ.y = 0f;
            float targetFacingYaw = lookDirXZ.sqrMagnitude > 0.0001f
                ? Quaternion.LookRotation(lookDirXZ.normalized, Vector3.up).eulerAngles.y
                : (CharacterAnchor != null ? CharacterAnchor.eulerAngles.y + 180f : 180f);

            PositionRigForHeadXZAndYaw(desiredRigPos, targetFacingYaw);
        }

        public void RecenterToCharacter(float distanceMeters = 1.55f)
        {
            if (_vrRig == null) return;

            Vector3 anchorPos = CharacterAnchor != null ? CharacterAnchor.position : Vector3.zero;
            float anchorYaw = CharacterAnchor != null ? CharacterAnchor.eulerAngles.y : 0f;

            // Stand in front of the actress facing her
            Quaternion charForwardRot = Quaternion.Euler(0f, anchorYaw, 0f);
            Vector3 frontDir = charForwardRot * Vector3.forward;
            Vector3 desiredRigPos = anchorPos + frontDir * distanceMeters;
            desiredRigPos.y = anchorPos.y;

            PositionRigForHeadXZAndYaw(desiredRigPos, anchorYaw + 180f);
            SetStatus($"VR Recentered ({ActiveHmdName})");
        }

        private void PositionRigForHeadXZAndYaw(Vector3 desiredRigPos, float targetFacingYaw)
        {
            // Account for current HMD local yaw & horizontal offset so the user's head lands cleanly at the viewpoint
            InputDevice head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
            float hmdYaw = 0f;
            Vector3 hmdLocalPos = Vector3.zero;
            if (head.isValid)
            {
                if (head.TryGetFeatureValue(CommonUsages.centerEyeRotation, out Quaternion hmdRot) ||
                    head.TryGetFeatureValue(CommonUsages.deviceRotation, out hmdRot))
                {
                    hmdYaw = hmdRot.eulerAngles.y;
                }
                if (head.TryGetFeatureValue(CommonUsages.centerEyePosition, out Vector3 hp) ||
                    head.TryGetFeatureValue(CommonUsages.devicePosition, out hp))
                {
                    hmdLocalPos = hp;
                }
            }

            float rigYaw = targetFacingYaw - hmdYaw;
            _vrRig.transform.rotation = Quaternion.Euler(0f, rigYaw, 0f);

            float invScale = 1f / Mathf.Clamp(WorldScale, 0.25f, 2.5f);
            _vrRig.transform.localScale = Vector3.one * invScale;

            Vector3 headWorldOffsetXZ = _vrRig.transform.rotation * new Vector3(hmdLocalPos.x * invScale, 0f, hmdLocalPos.z * invScale);
            _vrRig.transform.position = desiredRigPos - headWorldOffsetXZ;

            if (_cameraOffset != null)
                _cameraOffset.localPosition = new Vector3(0f, HeightOffset, 0f);
        }

        private IEnumerator EnterVrRoutine()
        {
            IsInitializing = true;
            SetStatus("VR: Initializing OpenXR...");
            AgaDebugLog.Info("VR", "Starting native OpenXR initialization...");

            object manager = GetXrManagerSettings(out string diagError);
            if (manager == null)
            {
                IsInitializing = false;
                SetStatus($"VR unavailable: {diagError}");
                AgaDebugLog.Warn("VR", $"XRManagerSettings unavailable: {diagError}");
                yield break;
            }

            // Initialize active XR loader (OpenXR)
            MethodInfo initMethod = manager.GetType().GetMethod("InitializeLoader", BindingFlags.Public | BindingFlags.Instance);
            if (initMethod == null)
            {
                IsInitializing = false;
                SetStatus("VR unavailable: XRManagerSettings.InitializeLoader not found.");
                yield break;
            }

            IEnumerator loaderEnum = null;
            try
            {
                loaderEnum = initMethod.Invoke(manager, null) as IEnumerator;
            }
            catch (Exception ex)
            {
                IsInitializing = false;
                SetStatus($"VR init failed: {ex.InnerException?.Message ?? ex.Message}");
                AgaDebugLog.Error("VR", $"InitializeLoader exception: {ex}");
                yield break;
            }

            if (loaderEnum != null)
                yield return loaderEnum;

            PropertyInfo activeLoaderProp = manager.GetType().GetProperty("activeLoader", BindingFlags.Public | BindingFlags.Instance);
            object activeLoader = activeLoaderProp?.GetValue(manager);
            if (activeLoader == null)
            {
                IsInitializing = false;
                SetStatus("VR: No headset / OpenXR runtime detected (start SteamVR, Quest Link, or Virtual Desktop).");
                AgaDebugLog.Warn("VR", "OpenXR InitializeLoader completed with activeLoader == null. Ensure an OpenXR runtime and headset are connected.");
                yield break;
            }

            MethodInfo startMethod = manager.GetType().GetMethod("StartSubsystems", BindingFlags.Public | BindingFlags.Instance);
            try
            {
                startMethod?.Invoke(manager, null);
            }
            catch (Exception ex)
            {
                StopAndDeinitializeXrManager();
                IsInitializing = false;
                SetStatus($"VR StartSubsystems failed: {ex.InnerException?.Message ?? ex.Message}");
                AgaDebugLog.Error("VR", $"StartSubsystems exception: {ex}");
                yield break;
            }

            // Wait one frame for XRSettings and devices to settle
            yield return null;

            SetupVrRigAndCamera();

            XRSettings.eyeTextureResolutionScale = Mathf.Clamp(VrRenderScale, 0.6f, 2.0f);
            XRSettings.gameViewRenderMode = GameViewRenderMode.LeftEye;

            InputDevice head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
            ActiveHmdName = head.isValid && !string.IsNullOrEmpty(head.name)
                ? head.name
                : (!string.IsNullOrEmpty(XRSettings.loadedDeviceName) ? XRSettings.loadedDeviceName : "OpenXR HMD");

            IsInitializing = false;
            IsVrActive = true;
            Application.onBeforeRender += UpdateHeadPoseBeforeRender;

            if (_hasPreVrPose)
                AlignRigToViewpoint(_preVrCamPos, _preVrLookTarget);
            else
                RecenterToCharacter();

            SetStatus($"VR Active: {ActiveHmdName} ({XRSettings.eyeTextureWidth}×{XRSettings.eyeTextureHeight}/eye) — Press [F9] to exit");
            AgaDebugLog.Info("VR", $"Native VR started: {ActiveHmdName}, eyeTex={XRSettings.eyeTextureWidth}x{XRSettings.eyeTextureHeight}, scale={XRSettings.eyeTextureResolutionScale:F2}");
            Debug.Log($"[AgaViewer VR] Native VR started: {ActiveHmdName} ({XRSettings.eyeTextureWidth}x{XRSettings.eyeTextureHeight}/eye)");
            _initRoutine = null;
        }

        private void SetupVrRigAndCamera()
        {
            if (_vrRig == null)
            {
                _vrRig = new GameObject("AgaVrRig");
                var offsetGo = new GameObject("CameraOffset");
                offsetGo.transform.SetParent(_vrRig.transform, false);
                _cameraOffset = offsetGo.transform;

                _leftHandVisual = CreateControllerVisual("LeftHandVisual", new Color(0.25f, 0.72f, 1f, 0.9f));
                _rightHandVisual = CreateControllerVisual("RightHandVisual", new Color(1f, 0.45f, 0.65f, 0.9f));
            }

            if (_mainCam != null)
            {
                _preVrCamPos = _mainCam.transform.position;
                _preVrLookTarget = _orbitCam != null
                    ? _orbitCam.Target
                    : _mainCam.transform.position + _mainCam.transform.forward * 2.0f;
                _hasPreVrPose = true;

                _origCamParent = _mainCam.transform.parent;
                _origNearClip = _mainCam.nearClipPlane;
                _origFov = _mainCam.fieldOfView;

                _mainCam.targetTexture = null;
                _mainCam.nearClipPlane = 0.02f;
                _mainCam.stereoTargetEye = StereoTargetEyeMask.Both;
                _mainCam.transform.SetParent(_cameraOffset, false);
                _mainCam.transform.localPosition = Vector3.zero;
                _mainCam.transform.localRotation = Quaternion.identity;
                _mainCam.transform.localScale = Vector3.one;
            }

            if (_orbitCam != null)
            {
                _orbitCam.SetMouseLookMode(false);
                _orbitCam.VrActive = true;
            }

            SetHandVisualsActive(ShowControllers);
        }

        private GameObject CreateControllerVisual(string name, Color color)
        {
            var root = new GameObject(name);
            root.transform.SetParent(_cameraOffset, false);

            var grip = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            grip.name = "Grip";
            grip.transform.SetParent(root.transform, false);
            grip.transform.localScale = new Vector3(0.055f, 0.055f, 0.055f);
            var col = grip.GetComponent<Collider>();
            if (col != null) Destroy(col);

            var ray = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            ray.name = "Pointer";
            ray.transform.SetParent(root.transform, false);
            ray.transform.localPosition = new Vector3(0f, 0f, 0.12f);
            ray.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            ray.transform.localScale = new Vector3(0.008f, 0.12f, 0.008f);
            var rcol = ray.GetComponent<Collider>();
            if (rcol != null) Destroy(rcol);

            Shader sh = Shader.Find("Unlit/Color") ?? Shader.Find("Standard");
            if (sh != null)
            {
                var mat = new Material(sh) { color = color };
                var r1 = grip.GetComponent<Renderer>();
                var r2 = ray.GetComponent<Renderer>();
                if (r1 != null) r1.sharedMaterial = mat;
                if (r2 != null) r2.sharedMaterial = mat;
            }

            root.SetActive(false);
            return root;
        }

        private void SetHandVisualsActive(bool active)
        {
            if (_leftHandVisual != null) _leftHandVisual.SetActive(active);
            if (_rightHandVisual != null) _rightHandVisual.SetActive(active);
        }

        private void Update()
        {
            if (!IsVrActive || _vrRig == null) return;

            // Keep scale and height offset synced with live UI sliders
            float invScale = 1f / Mathf.Clamp(WorldScale, 0.25f, 2.5f);
            _vrRig.transform.localScale = Vector3.one * invScale;
            if (_cameraOffset != null)
                _cameraOffset.localPosition = new Vector3(0f, HeightOffset, 0f);

            UpdateHeadPose();
            UpdateControllersAndLocomotion();
        }

        private void UpdateHeadPoseBeforeRender()
        {
            if (!IsVrActive) return;
            UpdateHeadPose();
        }

        private void UpdateHeadPose()
        {
            if (_mainCam == null) return;
            InputDevice head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
            if (!head.isValid) return;

            if (head.TryGetFeatureValue(CommonUsages.centerEyePosition, out Vector3 pos) ||
                head.TryGetFeatureValue(CommonUsages.devicePosition, out pos))
            {
                _mainCam.transform.localPosition = pos;
            }
            if (head.TryGetFeatureValue(CommonUsages.centerEyeRotation, out Quaternion rot) ||
                head.TryGetFeatureValue(CommonUsages.deviceRotation, out rot))
            {
                _mainCam.transform.localRotation = rot;
            }
        }

        private void UpdateControllersAndLocomotion()
        {
            float dt = Time.unscaledDeltaTime;
            InputDevice left = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
            InputDevice right = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);

            // Update hand visuals
            UpdateSingleHandVisual(left, _leftHandVisual);
            UpdateSingleHandVisual(right, _rightHandVisual);

            // Determine HMD horizontal forward & right in world space
            Transform headTf = _mainCam != null ? _mainCam.transform : _vrRig.transform;
            Vector3 fwd = headTf.forward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.0001f) fwd = _vrRig.transform.forward;
            fwd.Normalize();
            Vector3 rightDir = Vector3.Cross(Vector3.up, fwd).normalized;

            float speedMult = 1f;
            if (left.isValid && left.TryGetFeatureValue(CommonUsages.triggerButton, out bool leftTrig) && leftTrig)
                speedMult = 2.5f;
            if (right.isValid && right.TryGetFeatureValue(CommonUsages.gripButton, out bool rightGrip) && rightGrip)
                speedMult = 0.35f;

            Vector3 moveDelta = Vector3.zero;

            // Left thumbstick: horizontal movement
            if (left.isValid && left.TryGetFeatureValue(CommonUsages.primary2DAxis, out Vector2 leftStick))
            {
                if (leftStick.sqrMagnitude > 0.02f)
                    moveDelta += (fwd * leftStick.y + rightDir * leftStick.x) * (MoveSpeed * speedMult * dt);
            }

            // Right thumbstick: X = snap/smooth turn, Y = vertical elevation
            if (right.isValid && right.TryGetFeatureValue(CommonUsages.primary2DAxis, out Vector2 rightStick))
            {
                if (Mathf.Abs(rightStick.y) > 0.2f)
                    moveDelta += Vector3.up * (rightStick.y * MoveSpeed * 0.65f * speedMult * dt);

                if (SnapTurn)
                {
                    if (_snapTurnArmed && Mathf.Abs(rightStick.x) > 0.65f)
                    {
                        float angle = rightStick.x > 0f ? SnapTurnAngle : -SnapTurnAngle;
                        RotateRigAroundHead(angle);
                        _snapTurnArmed = false;
                    }
                    else if (Mathf.Abs(rightStick.x) < 0.25f)
                    {
                        _snapTurnArmed = true;
                    }
                }
                else if (Mathf.Abs(rightStick.x) > 0.15f)
                {
                    RotateRigAroundHead(rightStick.x * SmoothTurnSpeed * dt);
                }
            }

            // Primary button (A / X) to recenter in front of actress
            bool recenterPressed = false;
            if (right.isValid && right.TryGetFeatureValue(CommonUsages.primaryButton, out bool rPrim) && rPrim)
                recenterPressed = true;
            if (left.isValid && left.TryGetFeatureValue(CommonUsages.primaryButton, out bool lPrim) && lPrim)
                recenterPressed = true;
            if (recenterPressed && !_prevRecenterBtn)
                RecenterToCharacter();
            _prevRecenterBtn = recenterPressed;

            // Keyboard fallback for seated VR users (WASD + Q/E + F/R)
            if (GUIUtility.keyboardControl == 0)
            {
                float kbMult = 1f;
                if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) kbMult = 2.5f;
                else if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) kbMult = 0.3f;

                Vector3 kbMove = Vector3.zero;
                if (Input.GetKey(KeyCode.W)) kbMove += fwd;
                if (Input.GetKey(KeyCode.S)) kbMove -= fwd;
                if (Input.GetKey(KeyCode.D)) kbMove += rightDir;
                if (Input.GetKey(KeyCode.A)) kbMove -= rightDir;
                if (Input.GetKey(KeyCode.E) || Input.GetKey(KeyCode.Space)) kbMove += Vector3.up;
                if (Input.GetKey(KeyCode.Q) || Input.GetKey(KeyCode.C)) kbMove -= Vector3.up;
                if (kbMove.sqrMagnitude > 0.0001f)
                    moveDelta += kbMove.normalized * (MoveSpeed * kbMult * dt);

                if (Input.GetKeyDown(KeyCode.F) || Input.GetKeyDown(KeyCode.R))
                    RecenterToCharacter();
            }

            if (moveDelta.sqrMagnitude > 0f)
                _vrRig.transform.position += moveDelta;
        }

        private void UpdateSingleHandVisual(InputDevice dev, GameObject visual)
        {
            if (visual == null) return;
            if (!ShowControllers || !dev.isValid)
            {
                if (visual.activeSelf) visual.SetActive(false);
                return;
            }

            bool hasPos = dev.TryGetFeatureValue(CommonUsages.devicePosition, out Vector3 pos);
            bool hasRot = dev.TryGetFeatureValue(CommonUsages.deviceRotation, out Quaternion rot);
            if (hasPos || hasRot)
            {
                if (!visual.activeSelf) visual.SetActive(true);
                if (hasPos) visual.transform.localPosition = pos;
                if (hasRot) visual.transform.localRotation = rot;
            }
            else if (visual.activeSelf)
            {
                visual.SetActive(false);
            }
        }

        private void RotateRigAroundHead(float angleDeg)
        {
            if (_vrRig == null) return;
            Vector3 pivot = _mainCam != null ? _mainCam.transform.position : _vrRig.transform.position;
            _vrRig.transform.RotateAround(pivot, Vector3.up, angleDeg);
        }

        private void SetStatus(string msg)
        {
            StatusMessage = msg;
            OnStatusChanged?.Invoke(msg);
        }

        private static object GetXrManagerSettings(out string error)
        {
            error = string.Empty;
            Type generalType = Type.GetType("UnityEngine.XR.Management.XRGeneralSettings, Unity.XR.Management");
            if (generalType == null)
            {
                error = "XR Plug-in Management package not loaded (open project in Unity to resolve OpenXR packages).";
                return null;
            }

            PropertyInfo instProp = generalType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
            object inst = instProp?.GetValue(null);
            if (inst == null)
            {
                error = "XRGeneralSettings not configured (run AgaViewer -> Setup Native VR (OpenXR) in Unity Editor).";
                return null;
            }

            PropertyInfo mgrProp = generalType.GetProperty("Manager", BindingFlags.Public | BindingFlags.Instance);
            object mgr = mgrProp?.GetValue(inst);
            if (mgr == null)
            {
                error = "XRManagerSettings is null (run AgaViewer -> Setup Native VR (OpenXR) in Unity Editor).";
                return null;
            }

            return mgr;
        }

        private static void StopAndDeinitializeXrManager()
        {
            object mgr = GetXrManagerSettings(out _);
            if (mgr != null)
            {
                try
                {
                    PropertyInfo activeLoaderProp = mgr.GetType().GetProperty("activeLoader", BindingFlags.Public | BindingFlags.Instance);
                    if (activeLoaderProp?.GetValue(mgr) != null)
                    {
                        mgr.GetType().GetMethod("StopSubsystems", BindingFlags.Public | BindingFlags.Instance)?.Invoke(mgr, null);
                        mgr.GetType().GetMethod("DeinitializeLoader", BindingFlags.Public | BindingFlags.Instance)?.Invoke(mgr, null);
                    }
                }
                catch (Exception ex)
                {
                    AgaDebugLog.Warn("VR", $"Error stopping XR subsystems: {ex.Message}");
                    Debug.LogWarning($"[AgaViewer VR] Error stopping XR subsystems: {ex.Message}");
                }
            }

            // Belt-and-suspenders: ensure no XR display/input subsystems remain running
            try
            {
                var displays = new List<XRDisplaySubsystem>();
                SubsystemManager.GetSubsystems(displays);
                for (int i = 0; i < displays.Count; i++)
                {
                    if (displays[i] != null && displays[i].running)
                        displays[i].Stop();
                }

                var inputs = new List<XRInputSubsystem>();
                SubsystemManager.GetSubsystems(inputs);
                for (int i = 0; i < inputs.Count; i++)
                {
                    if (inputs[i] != null && inputs[i].running)
                        inputs[i].Stop();
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AgaViewer VR] Fallback subsystem stop warning: {ex.Message}");
            }
        }

        private void OnDestroy()
        {
            if (_orbitCam != null)
                _orbitCam.OnCameraReframed -= HandleCameraReframed;
            if (IsVrActive || IsInitializing)
                ExitVr();
        }

        private void OnApplicationQuit()
        {
            if (IsVrActive || IsInitializing)
                ExitVr();
        }
    }
}
