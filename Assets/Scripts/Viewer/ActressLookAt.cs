using UnityEngine;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Photo Mode head/neck Look-At Camera controller modeled on AliceAvatar's setIkLookAt
    /// (weightClamp = 0.68). Safely tracks base local rotations so it NEVER accumulates spin
    /// in T-pose or when animations are paused, and cleanly restores the pose when disabled.
    /// </summary>
    [DefaultExecutionOrder(50)]
    public sealed class ActressLookAt : MonoBehaviour
    {
        public bool Enabled;
        [Range(0f, 1f)] public float Weight = 0.68f;
        public float MaxYawAngle = 55f;
        public float MaxPitchAngle = 30f;

        private struct BoneState
        {
            public Transform Bone;
            public Quaternion BaseLocalRot;
            public Quaternion LastOutputLocalRot;
            public bool HasApplied;
        }

        private BoneState _neck;
        private BoneState _head;
        public Transform Head => _head.Bone;
        private Camera _cam;

        public void Bind(Transform characterRoot)
        {
            _neck = default;
            _head = default;
            if (characterRoot == null) return;

            foreach (var tr in characterRoot.GetComponentsInChildren<Transform>(true))
            {
                if (tr.name == "Body_4_neck")
                {
                    _neck = new BoneState { Bone = tr, BaseLocalRot = tr.localRotation, LastOutputLocalRot = tr.localRotation };
                }
                else if (tr.name == "Body_5_head")
                {
                    _head = new BoneState { Bone = tr, BaseLocalRot = tr.localRotation, LastOutputLocalRot = tr.localRotation };
                }
            }
        }

        private void LateUpdate()
        {
            if (!Enabled || Weight <= 0.01f)
            {
                RestoreIfApplied(ref _neck);
                RestoreIfApplied(ref _head);
                return;
            }

            if (_head.Bone == null)
                return;

            if (_cam == null)
                _cam = Camera.main;
            if (_cam == null)
                return;

            // Step 1: Recover the clean pre-look-at local pose (so T-pose / paused clips never accumulate rotation!)
            SyncBasePose(ref _neck);
            SyncBasePose(ref _head);

            // Step 2: Compute desired yaw/pitch toward the camera relative to character root forward
            Vector3 toCam = _cam.transform.position - _head.Bone.position;
            if (toCam.sqrMagnitude < 0.001f)
                return;

            Vector3 desiredWorldDir = toCam.normalized;
            Vector3 flatFwd = new Vector3(transform.forward.x, 0f, transform.forward.z);
            Vector3 flatDes = new Vector3(desiredWorldDir.x, 0f, desiredWorldDir.z);
            if (flatFwd.sqrMagnitude < 0.001f || flatDes.sqrMagnitude < 0.001f)
                return;

            flatFwd.Normalize();
            flatDes.Normalize();

            float yaw = Vector3.SignedAngle(flatFwd, flatDes, Vector3.up);
            // Only turn head when camera is roughly in front of the actress
            if (Mathf.Abs(yaw) > 115f)
            {
                _neck.HasApplied = false;
                _head.HasApplied = false;
                return;
            }

            float pitch = -Mathf.Asin(Mathf.Clamp(desiredWorldDir.y, -0.95f, 0.95f)) * Mathf.Rad2Deg;
            float clampedYaw = Mathf.Clamp(yaw, -MaxYawAngle, MaxYawAngle);
            float clampedPitch = Mathf.Clamp(pitch, -MaxPitchAngle, MaxPitchAngle);

            // Step 3: Apply cleanly to neck (35%) and head (65%) on top of the clean base pose
            ApplyDelta(ref _neck, clampedYaw * Weight * 0.35f, clampedPitch * Weight * 0.35f);
            ApplyDelta(ref _head, clampedYaw * Weight * 0.65f, clampedPitch * Weight * 0.65f);
        }

        private static void SyncBasePose(ref BoneState state)
        {
            if (state.Bone == null) return;

            if (state.HasApplied)
            {
                // If no Animator overwrote the bone since our last LateUpdate, restore the saved clean BaseLocalRot.
                // If an Animator DID move the bone this frame, adopt the new animated localRotation as BaseLocalRot.
                float angleDiff = Quaternion.Angle(state.Bone.localRotation, state.LastOutputLocalRot);
                if (angleDiff < 0.001f)
                    state.Bone.localRotation = state.BaseLocalRot;
                else
                    state.BaseLocalRot = state.Bone.localRotation;
            }
            else
            {
                state.BaseLocalRot = state.Bone.localRotation;
            }
        }

        private void ApplyDelta(ref BoneState state, float yawDeg, float pitchDeg)
        {
            if (state.Bone == null || state.Bone.parent == null) return;

            Quaternion worldDelta = Quaternion.AngleAxis(yawDeg, Vector3.up) *
                                    Quaternion.AngleAxis(pitchDeg, transform.right);
            state.Bone.rotation = worldDelta * state.Bone.rotation;
            state.LastOutputLocalRot = state.Bone.localRotation;
            state.HasApplied = true;
        }

        private static void RestoreIfApplied(ref BoneState state)
        {
            if (state.Bone == null || !state.HasApplied) return;

            float angleDiff = Quaternion.Angle(state.Bone.localRotation, state.LastOutputLocalRot);
            if (angleDiff < 0.05f)
                state.Bone.localRotation = state.BaseLocalRot;
            state.HasApplied = false;
        }
    }
}
