using UnityEngine;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Photo Mode head/neck Look-At Camera controller modeled on AliceAvatar's setIkLookAt
    /// (weightClamp = 0.68). Runs in LateUpdate after Animator evaluation so an actress
    /// naturally looks toward the viewer camera while posing.
    /// </summary>
    [DefaultExecutionOrder(50)]
    public sealed class ActressLookAt : MonoBehaviour
    {
        public bool Enabled;
        [Range(0f, 1f)] public float Weight = 0.68f;
        public float MaxYawAngle = 60f;
        public float MaxPitchAngle = 35f;

        private Transform _neck;
        private Transform _head;
        private Camera _cam;

        public void Bind(Transform characterRoot)
        {
            _neck = null;
            _head = null;
            if (characterRoot == null) return;

            foreach (var tr in characterRoot.GetComponentsInChildren<Transform>(true))
            {
                if (tr.name == "Body_4_neck") _neck = tr;
                else if (tr.name == "Body_5_head") _head = tr;
            }
        }

        private void LateUpdate()
        {
            if (!Enabled || Weight <= 0.01f || _head == null)
                return;

            if (_cam == null)
                _cam = Camera.main;
            if (_cam == null)
                return;

            ApplyLookAtBone(_neck, Weight * 0.35f, MaxYawAngle * 0.5f, MaxPitchAngle * 0.5f);
            ApplyLookAtBone(_head, Weight * 0.65f, MaxYawAngle, MaxPitchAngle);
        }

        private void ApplyLookAtBone(Transform bone, float w, float maxYaw, float maxPitch)
        {
            if (bone == null || bone.parent == null || w <= 0.001f)
                return;

            Vector3 toCam = _cam.transform.position - bone.position;
            if (toCam.sqrMagnitude < 0.001f)
                return;

            // Convert world target direction into bone's current local space relative to character root forward
            Vector3 desiredWorldDir = toCam.normalized;
            Vector3 currForward = transform.forward;
            Vector3 flatCurr = new Vector3(currForward.x, 0f, currForward.z).normalized;
            Vector3 flatDes = new Vector3(desiredWorldDir.x, 0f, desiredWorldDir.z).normalized;
            if (flatCurr.sqrMagnitude < 0.001f || flatDes.sqrMagnitude < 0.001f)
                return;

            float yaw = Vector3.SignedAngle(flatCurr, flatDes, Vector3.up);
            float pitch = -Mathf.Asin(Mathf.Clamp(desiredWorldDir.y, -0.95f, 0.95f)) * Mathf.Rad2Deg;

            // Only engage look-at if camera is roughly in front hemisphere of the actress
            if (Mathf.Abs(yaw) > 115f)
                return;

            yaw = Mathf.Clamp(yaw, -maxYaw, maxYaw);
            pitch = Mathf.Clamp(pitch, -maxPitch, maxPitch);

            Quaternion worldDelta = Quaternion.AngleAxis(yaw * w, Vector3.up) *
                                    Quaternion.AngleAxis(pitch * w, transform.right);
            bone.rotation = worldDelta * bone.rotation;
        }
    }
}
