using UnityEngine;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Smooth orbit / pan / zoom camera controller for inspecting 3D characters.
    /// Left-drag: orbit | Right-drag or Middle-drag: pan | Scroll: zoom.
    /// Framing helpers automatically anchor relative to the character's current world position & facing.
    /// </summary>
    public sealed class OrbitCameraController : MonoBehaviour
    {
        public Vector3 Target = new Vector3(0f, 0.85f, 0f);
        public float Distance = 2.6f;
        public float Yaw = 180f;
        public float Pitch = 8f;
        public float Roll = 0f;

        public float MinDistance = 0.35f;
        public float MaxDistance = 25f;
        public float OrbitSensitivity = 0.35f;
        public float PanSensitivity = 0.0022f;
        public float ZoomSensitivity = 1.6f;

        // Free-Roam Camera, Mouse Look (no-click rotate), Smooth Damping & Hand-Held Shake
        public bool FreeCamMode;
        public bool MouseLookMode { get; private set; }
        public float MouseLookSensitivity = 3.5f;
        public float FreeCamSpeed = 2.4f;
        public float CameraDamping = 0.0f;      // 0 = instant, up to 0.92 = cinematic smooth
        public float ShakeStrength = 0.0f;      // 0..1 handheld sway
        public float ShakeFrequency = 1.4f;     // Hz
        public float RollSensitivity = 45f;     // deg/sec with Z/X in FreeCam

        private Vector3 _freePos;
        private Vector3 _smoothPos;
        private Quaternion _smoothRot = Quaternion.identity;
        private bool _smoothInitialized;

        /// <summary>
        /// Optional anchor transform (the assembled character root) so framing presets follow the actress anywhere in a 3D stage.
        /// </summary>
        public Transform CharacterAnchor;

        /// <summary>
        /// Set by the UI layer to block camera input while pointer is over IMGUI panels.
        /// </summary>
        public System.Func<Vector2, bool> IsPointerOverUI;

        /// <summary>
        /// Set by DemoCameraDirector while a Battle Intro / Battle Win / Cutscene camera is driving the camera.
        /// User mouse drag/scroll automatically releases ExternalControl back to manual orbit.
        /// </summary>
        public bool ExternalControl;

        /// <summary>
        /// Set while native VR (OpenXR) is active so the XR Rig and HMD own the camera transform.
        /// </summary>
        public bool VrActive;

        /// <summary>
        /// Invoked whenever a framing helper (AlignToInGameCamera, FocusFullBody, FocusBust, FocusFace, FocusGroup)
        /// moves the camera to a new viewpoint, passing (cameraWorldPos, lookAtWorldPos).
        /// Used by NativeVrController to reposition the XR Rig on stage/spot switches.
        /// </summary>
        public System.Action<Vector3, Vector3> OnCameraReframed;

        /// <summary>
        /// Set while the user is in Move Actress mode (or holding Shift to reposition) so mouse input moves the actress instead of the camera.
        /// </summary>
        public bool InputSuppressed;

        /// <summary>
        /// True on any frame where the user starts dragging or scrolling outside the UI.
        /// </summary>
        public bool UserTookControlThisFrame { get; private set; }

        private bool _draggingOrbit;
        private bool _draggingPan;
        private Vector3 _lastMousePos;
        private bool _skipNextMouseLookFrame;

        private Vector3 AnchorPos => CharacterAnchor != null ? CharacterAnchor.position : Vector3.zero;
        private float AnchorFrontYaw => CharacterAnchor != null ? CharacterAnchor.eulerAngles.y + 180f : 180f;

        private Vector3 ComputeOrbitWorldPos()
        {
            Quaternion orbitRot = Quaternion.Euler(Pitch, Yaw, 0f);
            return Target + orbitRot * new Vector3(0f, 0f, -Distance);
        }

        private void CommitReframe()
        {
            ExternalControl = false;
            _freePos = ComputeOrbitWorldPos();
            _smoothInitialized = false;
            if (!VrActive)
                ApplyTransform();
            OnCameraReframed?.Invoke(_freePos, Target);
        }

        public void FocusFullBody()
        {
            Target = AnchorPos + new Vector3(0f, 0.85f, 0f);
            Distance = 2.6f;
            Yaw = AnchorFrontYaw;
            Pitch = 8f;
            Roll = 0f;
            CommitReframe();
        }

        public void FocusBust()
        {
            Target = AnchorPos + new Vector3(0f, 1.25f, 0f);
            Distance = 1.15f;
            Yaw = AnchorFrontYaw;
            Pitch = 5f;
            Roll = 0f;
            CommitReframe();
        }

        public void FocusFace()
        {
            Target = AnchorPos + new Vector3(0f, 1.42f, 0f);
            Distance = 0.65f;
            Yaw = AnchorFrontYaw;
            Pitch = 3f;
            Roll = 0f;
            CommitReframe();
        }

        public void FocusGroup(Vector3 center, float spanRadius)
        {
            Target = center + new Vector3(0f, 0.90f, 0f);
            Distance = Mathf.Clamp(2.6f + spanRadius * 1.45f, 2.2f, MaxDistance);
            Yaw = 180f;
            Pitch = 9f;
            Roll = 0f;
            CommitReframe();
        }

        public void AlignToInGameCamera(Vector3 cameraWorldPos, Vector3 lookAtWorldPos)
        {
            Target = lookAtWorldPos;
            Vector3 diff = cameraWorldPos - lookAtWorldPos;
            float dist = diff.magnitude;
            if (dist < 0.2f)
            {
                FocusFullBody();
                return;
            }

            Distance = Mathf.Clamp(dist, MinDistance, MaxDistance);
            Vector3 dirToTarget = (lookAtWorldPos - cameraWorldPos).normalized;
            Quaternion lookRot = Quaternion.LookRotation(dirToTarget, Vector3.up);
            Vector3 euler = lookRot.eulerAngles;
            Yaw = euler.y;
            Pitch = euler.x > 180f ? euler.x - 360f : euler.x;
            Pitch = Mathf.Clamp(Pitch, -75f, 80f);
            Roll = 0f;
            CommitReframe();
        }

        public void SetFreeCamMode(bool enable)
        {
            if (FreeCamMode == enable) return;
            if (enable)
            {
                _freePos = transform.position;
                Vector3 fwd = transform.forward;
                Quaternion look = Quaternion.LookRotation(fwd, Vector3.up);
                Vector3 e = look.eulerAngles;
                Yaw = e.y;
                Pitch = e.x > 180f ? e.x - 360f : e.x;
                Pitch = Mathf.Clamp(Pitch, -88f, 88f);
                FreeCamMode = true;
            }
            else
            {
                FreeCamMode = false;
                Target = transform.position + transform.forward * Mathf.Clamp(Distance, MinDistance, MaxDistance);
            }
            _smoothInitialized = false;
            ApplyTransform();
        }

        public void SyncFromTransform(Vector3 pos, Quaternion rot, float rollDeg)
        {
            _freePos = pos;
            Roll = rollDeg;
            Vector3 fwd = rot * Vector3.forward;
            if (fwd.sqrMagnitude > 0.0001f)
            {
                Quaternion look = Quaternion.LookRotation(fwd, Vector3.up);
                Vector3 e = look.eulerAngles;
                Yaw = e.y;
                Pitch = e.x > 180f ? e.x - 360f : e.x;
                Pitch = Mathf.Clamp(Pitch, -88f, 88f);
            }
            if (!FreeCamMode)
                Target = pos + fwd.normalized * Mathf.Clamp(Distance, MinDistance, MaxDistance);
            _smoothPos = pos;
            _smoothRot = rot;
            _smoothInitialized = true;
            transform.position = pos;
            transform.rotation = rot;
        }

        /// <summary>
        /// The user grabbed the camera while a cutscene / demo cam / camera path was driving it. Continue from the
        /// view the external camera left (including its roll) instead of snapping back to the orbit pose from before
        /// the takeover, which LateUpdate would otherwise re-apply in the same frame.
        /// </summary>
        private void TakeControlFromExternal()
        {
            if (!ExternalControl) return;
            SyncFromTransform(transform.position, transform.rotation, ExtractRoll(transform.rotation));
            ExternalControl = false;
            UserTookControlThisFrame = true;
        }

        /// <summary>Roll (deg) of a camera rotation relative to an upright look along the same forward axis.</summary>
        private static float ExtractRoll(Quaternion rot)
        {
            Vector3 fwd = rot * Vector3.forward;
            if (fwd.sqrMagnitude < 1e-6f || Mathf.Abs(Vector3.Dot(fwd.normalized, Vector3.up)) > 0.999f)
                return 0f;
            Vector3 uprightUp = Quaternion.LookRotation(fwd, Vector3.up) * Vector3.up;
            return Vector3.SignedAngle(uprightUp, rot * Vector3.up, fwd);
        }

        public void SetMouseLookMode(bool enable)
        {
            if (MouseLookMode == enable) return;
            MouseLookMode = enable;
            _draggingOrbit = false;
            _draggingPan = false;
            if (enable)
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
                _skipNextMouseLookFrame = true;
            }
            else
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                _lastMousePos = Input.mousePosition;
            }
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            if (!hasFocus && MouseLookMode)
                SetMouseLookMode(false);
        }

        private void OnDisable()
        {
            if (MouseLookMode)
                SetMouseLookMode(false);
        }

        private void Start()
        {
            _freePos = transform.position;
            ApplyTransform();
        }

        private void LateUpdate()
        {
            UserTookControlThisFrame = false;
            if (VrActive)
            {
                if (MouseLookMode)
                    SetMouseLookMode(false);
                _draggingOrbit = false;
                _draggingPan = false;
                return;
            }
            Vector3 mousePos = Input.mousePosition;
            Vector2 guiPos = new Vector2(mousePos.x, Screen.height - mousePos.y);
            bool overUI = IsPointerOverUI != null && IsPointerOverUI(guiPos);

            if (InputSuppressed)
            {
                if (MouseLookMode)
                    SetMouseLookMode(false);
                _draggingOrbit = false;
                _draggingPan = false;
                _lastMousePos = mousePos;
                if (!ExternalControl)
                    ApplyTransform();
                return;
            }

            if (MouseLookMode && Cursor.lockState != CursorLockMode.Locked)
                SetMouseLookMode(false);

            bool typingInTextField = !MouseLookMode && GUIUtility.keyboardControl != 0;

            if (MouseLookMode)
            {
                float mx = Input.GetAxisRaw("Mouse X");
                float my = Input.GetAxisRaw("Mouse Y");
                if (_skipNextMouseLookFrame)
                {
                    _skipNextMouseLookFrame = false;
                    mx = 0f;
                    my = 0f;
                }

                if (Mathf.Abs(mx) > 0.0001f || Mathf.Abs(my) > 0.0001f)
                {
                    TakeControlFromExternal();
                }

                if (FreeCamMode)
                {
                    Yaw += mx * MouseLookSensitivity;
                    Pitch = Mathf.Clamp(Pitch - my * MouseLookSensitivity, -88f, 88f);

                    float scroll = Input.mouseScrollDelta.y;
                    if (Mathf.Abs(scroll) > 0.001f)
                    {
                        TakeControlFromExternal();
                        _freePos += transform.forward * (scroll * FreeCamSpeed * 0.22f);
                    }

                    if (!ExternalControl)
                    {
                        float dt = Time.unscaledDeltaTime;
                        float mult = 1f;
                        if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) mult = 3.0f;
                        else if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) mult = 0.25f;

                        Vector3 move = Vector3.zero;
                        if (Input.GetKey(KeyCode.W)) move += transform.forward;
                        if (Input.GetKey(KeyCode.S)) move -= transform.forward;
                        if (Input.GetKey(KeyCode.D)) move += transform.right;
                        if (Input.GetKey(KeyCode.A)) move -= transform.right;
                        if (Input.GetKey(KeyCode.E) || Input.GetKey(KeyCode.Space)) move += Vector3.up;
                        if (Input.GetKey(KeyCode.Q) || Input.GetKey(KeyCode.C)) move -= Vector3.up;
                        if (move.sqrMagnitude > 0.0001f)
                            _freePos += move.normalized * (FreeCamSpeed * mult * dt);

                        if (Input.GetKey(KeyCode.Z)) Roll = Mathf.Clamp(Roll + RollSensitivity * dt, -180f, 180f);
                        if (Input.GetKey(KeyCode.X)) Roll = Mathf.Clamp(Roll - RollSensitivity * dt, -180f, 180f);
                    }
                }
                else
                {
                    if (Input.GetMouseButton(1) || Input.GetMouseButton(2))
                    {
                        float scale = Distance * PanSensitivity * 10f;
                        Target -= transform.right * (mx * scale);
                        Target -= transform.up * (my * scale);
                    }
                    else
                    {
                        Yaw += mx * MouseLookSensitivity;
                        Pitch = Mathf.Clamp(Pitch - my * MouseLookSensitivity, -75f, 80f);
                    }

                    float scroll = Input.mouseScrollDelta.y;
                    if (Mathf.Abs(scroll) > 0.001f)
                    {
                        TakeControlFromExternal();
                        Distance = Mathf.Clamp(Distance * Mathf.Pow(0.88f, scroll * ZoomSensitivity), MinDistance, MaxDistance);
                    }

                    if (Input.GetKeyDown(KeyCode.F)) { ExternalControl = false; UserTookControlThisFrame = true; FocusFullBody(); }
                    if (Input.GetKeyDown(KeyCode.H)) { ExternalControl = false; UserTookControlThisFrame = true; FocusFace(); }
                    if (Input.GetKeyDown(KeyCode.R)) { ExternalControl = false; UserTookControlThisFrame = true; FocusFullBody(); }
                }

                if (!ExternalControl)
                    ApplyTransform();
                return;
            }

            if (Input.GetMouseButtonDown(0) && !overUI)
            {
                _draggingOrbit = true;
                _lastMousePos = mousePos;
                TakeControlFromExternal();
            }
            if (Input.GetMouseButtonUp(0))
                _draggingOrbit = false;

            if ((Input.GetMouseButtonDown(1) || Input.GetMouseButtonDown(2)) && !overUI)
            {
                _draggingPan = true;
                _lastMousePos = mousePos;
                TakeControlFromExternal();
            }
            if (Input.GetMouseButtonUp(1) || Input.GetMouseButtonUp(2))
                _draggingPan = false;

            Vector3 delta = mousePos - _lastMousePos;
            _lastMousePos = mousePos;

            if (FreeCamMode)
            {
                if (_draggingOrbit || _draggingPan)
                {
                    Yaw += delta.x * OrbitSensitivity;
                    Pitch = Mathf.Clamp(Pitch - delta.y * OrbitSensitivity, -88f, 88f);
                }

                if (!overUI)
                {
                    float scroll = Input.mouseScrollDelta.y;
                    if (Mathf.Abs(scroll) > 0.001f)
                    {
                        TakeControlFromExternal();
                        _freePos += transform.forward * (scroll * FreeCamSpeed * 0.22f);
                    }
                }

                if (!typingInTextField && !ExternalControl)
                {
                    float dt = Time.unscaledDeltaTime;
                    float mult = 1f;
                    if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) mult = 3.0f;
                    else if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) mult = 0.25f;

                    Vector3 move = Vector3.zero;
                    if (Input.GetKey(KeyCode.W)) move += transform.forward;
                    if (Input.GetKey(KeyCode.S)) move -= transform.forward;
                    if (Input.GetKey(KeyCode.D)) move += transform.right;
                    if (Input.GetKey(KeyCode.A)) move -= transform.right;
                    if (Input.GetKey(KeyCode.E) || Input.GetKey(KeyCode.Space)) move += Vector3.up;
                    if (Input.GetKey(KeyCode.Q) || Input.GetKey(KeyCode.C)) move -= Vector3.up;
                    if (move.sqrMagnitude > 0.0001f)
                        _freePos += move.normalized * (FreeCamSpeed * mult * dt);

                    if (Input.GetKey(KeyCode.Z)) Roll = Mathf.Clamp(Roll + RollSensitivity * dt, -180f, 180f);
                    if (Input.GetKey(KeyCode.X)) Roll = Mathf.Clamp(Roll - RollSensitivity * dt, -180f, 180f);
                }
            }
            else
            {
                if (_draggingOrbit)
                {
                    Yaw += delta.x * OrbitSensitivity;
                    Pitch = Mathf.Clamp(Pitch - delta.y * OrbitSensitivity, -75f, 80f);
                }

                if (_draggingPan)
                {
                    float scale = Distance * PanSensitivity;
                    Target -= transform.right * (delta.x * scale);
                    Target -= transform.up * (delta.y * scale);
                }

                if (!overUI)
                {
                    float scroll = Input.mouseScrollDelta.y;
                    if (Mathf.Abs(scroll) > 0.001f)
                    {
                        TakeControlFromExternal();
                        Distance = Mathf.Clamp(Distance * Mathf.Pow(0.88f, scroll * ZoomSensitivity), MinDistance, MaxDistance);
                    }

                    if (!typingInTextField)
                    {
                        if (Input.GetKeyDown(KeyCode.F)) { ExternalControl = false; UserTookControlThisFrame = true; FocusFullBody(); }
                        if (Input.GetKeyDown(KeyCode.H)) { ExternalControl = false; UserTookControlThisFrame = true; FocusFace(); }
                        if (Input.GetKeyDown(KeyCode.R)) { ExternalControl = false; UserTookControlThisFrame = true; FocusFullBody(); }
                    }
                }
            }

            if (!ExternalControl)
                ApplyTransform();
        }

        public void ApplyTransform()
        {
            Vector3 desiredPos;
            Quaternion desiredRot;

            if (FreeCamMode)
            {
                desiredPos = _freePos;
                desiredRot = Quaternion.Euler(Pitch, Yaw, 0f) * Quaternion.Euler(0f, 0f, Roll);
            }
            else
            {
                Quaternion orbitRot = Quaternion.Euler(Pitch, Yaw, 0f);
                Vector3 offset = orbitRot * new Vector3(0f, 0f, -Distance);
                desiredPos = Target + offset;
                Vector3 lookDir = Target - desiredPos;
                desiredRot = lookDir.sqrMagnitude > 1e-6f
                    ? Quaternion.LookRotation(lookDir.normalized, Vector3.up) * Quaternion.Euler(0f, 0f, Roll)
                    : orbitRot * Quaternion.Euler(0f, 0f, Roll);
            }

            if (CameraDamping > 0.001f && _smoothInitialized && Application.isPlaying)
            {
                float smooth = 1f - Mathf.Pow(Mathf.Clamp(CameraDamping, 0f, 0.96f), Time.unscaledDeltaTime * 60f);
                _smoothPos = Vector3.Lerp(_smoothPos, desiredPos, smooth);
                _smoothRot = Quaternion.Slerp(_smoothRot, desiredRot, smooth);
            }
            else
            {
                _smoothPos = desiredPos;
                _smoothRot = desiredRot;
                _smoothInitialized = true;
            }

            Vector3 finalPos = _smoothPos;
            Quaternion finalRot = _smoothRot;

            if (ShakeStrength > 0.001f && Application.isPlaying)
            {
                float t = Time.unscaledTime * Mathf.Max(0.1f, ShakeFrequency);
                float nx = (Mathf.PerlinNoise(t, 1.37f) - 0.5f) * 2f;
                float ny = (Mathf.PerlinNoise(4.91f, t) - 0.5f) * 2f;
                float nr = (Mathf.PerlinNoise(t * 0.7f, 9.13f) - 0.5f) * 2f;
                float ampPos = ShakeStrength * 0.045f;
                float ampRot = ShakeStrength * 1.4f;
                finalPos += finalRot * new Vector3(nx * ampPos, ny * ampPos, 0f);
                finalRot *= Quaternion.Euler(ny * ampRot * 0.6f, nx * ampRot * 0.6f, nr * ampRot);
            }

            transform.position = finalPos;
            transform.rotation = finalRot;
        }
    }
}
