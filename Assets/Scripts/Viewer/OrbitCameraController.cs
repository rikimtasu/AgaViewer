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

        private Vector3 AnchorPos => CharacterAnchor != null ? CharacterAnchor.position : Vector3.zero;
        private float AnchorFrontYaw => CharacterAnchor != null ? CharacterAnchor.eulerAngles.y + 180f : 180f;

        public void FocusFullBody()
        {
            Target = AnchorPos + new Vector3(0f, 0.85f, 0f);
            Distance = 2.6f;
            Yaw = AnchorFrontYaw;
            Pitch = 8f;
            Roll = 0f;
            ApplyTransform();
        }

        public void FocusBust()
        {
            Target = AnchorPos + new Vector3(0f, 1.25f, 0f);
            Distance = 1.15f;
            Yaw = AnchorFrontYaw;
            Pitch = 5f;
            Roll = 0f;
            ApplyTransform();
        }

        public void FocusFace()
        {
            Target = AnchorPos + new Vector3(0f, 1.42f, 0f);
            Distance = 0.65f;
            Yaw = AnchorFrontYaw;
            Pitch = 3f;
            Roll = 0f;
            ApplyTransform();
        }

        public void FocusGroup(Vector3 center, float spanRadius)
        {
            Target = center + new Vector3(0f, 0.90f, 0f);
            Distance = Mathf.Clamp(2.6f + spanRadius * 1.45f, 2.2f, MaxDistance);
            Yaw = 180f;
            Pitch = 9f;
            Roll = 0f;
            ApplyTransform();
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
            ApplyTransform();
        }

        private void Start()
        {
            ApplyTransform();
        }

        private void LateUpdate()
        {
            UserTookControlThisFrame = false;
            Vector3 mousePos = Input.mousePosition;
            Vector2 guiPos = new Vector2(mousePos.x, Screen.height - mousePos.y);
            bool overUI = IsPointerOverUI != null && IsPointerOverUI(guiPos);

            if (InputSuppressed)
            {
                _draggingOrbit = false;
                _draggingPan = false;
                _lastMousePos = mousePos;
                if (!ExternalControl)
                    ApplyTransform();
                return;
            }

            if (Input.GetMouseButtonDown(0) && !overUI)
            {
                _draggingOrbit = true;
                _lastMousePos = mousePos;
                if (ExternalControl) { ExternalControl = false; UserTookControlThisFrame = true; }
            }
            if (Input.GetMouseButtonUp(0))
                _draggingOrbit = false;

            if ((Input.GetMouseButtonDown(1) || Input.GetMouseButtonDown(2)) && !overUI)
            {
                _draggingPan = true;
                _lastMousePos = mousePos;
                if (ExternalControl) { ExternalControl = false; UserTookControlThisFrame = true; }
            }
            if (Input.GetMouseButtonUp(1) || Input.GetMouseButtonUp(2))
                _draggingPan = false;

            Vector3 delta = mousePos - _lastMousePos;
            _lastMousePos = mousePos;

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
                    if (ExternalControl) { ExternalControl = false; UserTookControlThisFrame = true; }
                    Distance = Mathf.Clamp(Distance * Mathf.Pow(0.88f, scroll * ZoomSensitivity), MinDistance, MaxDistance);
                }

                if (Input.GetKeyDown(KeyCode.F)) { ExternalControl = false; UserTookControlThisFrame = true; FocusFullBody(); }
                if (Input.GetKeyDown(KeyCode.H)) { ExternalControl = false; UserTookControlThisFrame = true; FocusFace(); }
                if (Input.GetKeyDown(KeyCode.R)) { ExternalControl = false; UserTookControlThisFrame = true; FocusFullBody(); }
            }

            if (!ExternalControl)
                ApplyTransform();
        }

        private void ApplyTransform()
        {
            Quaternion rot = Quaternion.Euler(Pitch, Yaw, 0f);
            Vector3 offset = rot * new Vector3(0f, 0f, -Distance);
            transform.position = Target + offset;
            transform.LookAt(Target, Vector3.up);
            if (Mathf.Abs(Roll) > 0.01f)
                transform.Rotate(0f, 0f, Roll, Space.Self);
        }
    }
}
