using System;
using System.Collections.Generic;
using UnityEngine;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Camera Paths ("Dolly Cam") controller.
    /// Records camera keyframes (Position, Rotation, Roll, FoV) and smoothly plays back
    /// Catmull-Rom spline camera trajectories using unscaled time (works even during Timestop!).
    /// </summary>
    public sealed class PhotoCameraPath : MonoBehaviour
    {
        [Serializable]
        public sealed class CameraNode
        {
            public Vector3 Position;
            public Quaternion Rotation;
            public float Roll;
            public float Fov;
            public string Label;
        }

        public readonly List<CameraNode> Nodes = new List<CameraNode>();
        public float Duration = 6.0f;
        public bool Loop = true;
        public bool SmoothEase = true;

        public bool IsPlaying { get; private set; }
        public float NormalizedTime { get; private set; }

        private Camera _cam;
        private OrbitCameraController _orbit;

        public void Initialize(Camera cam, OrbitCameraController orbit)
        {
            _cam = cam;
            _orbit = orbit;
        }

        public void AddNodeFromCurrent()
        {
            if (_cam == null) return;
            Nodes.Add(new CameraNode
            {
                Position = _cam.transform.position,
                Rotation = _cam.transform.rotation,
                Roll = _orbit != null ? _orbit.Roll : 0f,
                Fov = _cam.fieldOfView,
                Label = $"Node {Nodes.Count + 1}"
            });
        }

        public void RemoveNode(int index)
        {
            if (index < 0 || index >= Nodes.Count) return;
            Nodes.RemoveAt(index);
            if (Nodes.Count < 2) Stop();
        }

        public void ClearNodes()
        {
            Stop();
            Nodes.Clear();
        }

        public void JumpToNode(int index)
        {
            if (index < 0 || index >= Nodes.Count || _cam == null) return;
            Stop();
            var n = Nodes[index];
            _cam.fieldOfView = n.Fov;
            if (_orbit != null)
                _orbit.SyncFromTransform(n.Position, n.Rotation, n.Roll);
            else
            {
                _cam.transform.position = n.Position;
                _cam.transform.rotation = n.Rotation;
            }
        }

        public void Play()
        {
            if (Nodes.Count < 2 || _cam == null) return;
            IsPlaying = true;
            if (NormalizedTime >= 0.999f) NormalizedTime = 0f;
            if (_orbit != null) _orbit.ExternalControl = true;
        }

        public void Pause()
        {
            IsPlaying = false;
            if (_orbit != null)
            {
                _orbit.ExternalControl = false;
                if (_cam != null)
                    _orbit.SyncFromTransform(_cam.transform.position, _cam.transform.rotation, _orbit.Roll);
            }
        }

        public void Stop()
        {
            IsPlaying = false;
            NormalizedTime = 0f;
            if (_orbit != null)
            {
                _orbit.ExternalControl = false;
                if (_cam != null)
                    _orbit.SyncFromTransform(_cam.transform.position, _cam.transform.rotation, _orbit.Roll);
            }
        }

        public void Scrub(float normT)
        {
            if (Nodes.Count < 2 || _cam == null) return;
            NormalizedTime = Mathf.Clamp01(normT);
            EvaluateAt(NormalizedTime);
            // While paused the orbit controller owns the camera and re-applies its own Yaw/Pitch/Target every
            // LateUpdate, which snapped the scrubbed pose straight back. Hand the scrubbed pose to it (like JumpToNode).
            if (!IsPlaying && _orbit != null)
                _orbit.SyncFromTransform(_cam.transform.position, _cam.transform.rotation, _orbit.Roll);
        }

        private void LateUpdate()
        {
            if (!IsPlaying || Nodes.Count < 2 || _cam == null) return;

            if (_orbit != null && _orbit.UserTookControlThisFrame)
            {
                Pause();
                return;
            }

            float dur = Mathf.Max(0.25f, Duration);
            NormalizedTime += Time.unscaledDeltaTime / dur;
            if (NormalizedTime >= 1f)
            {
                if (Loop)
                    NormalizedTime %= 1f;
                else
                {
                    NormalizedTime = 1f;
                    EvaluateAt(1f);
                    Pause();
                    return;
                }
            }

            EvaluateAt(NormalizedTime);
        }

        internal void EvaluateAt(float t)
        {
            int count = Nodes.Count;
            if (count < 2 || _cam == null) return;

            float eased = SmoothEase ? (t * t * (3f - 2f * t)) : t;
            float scaled = eased * (count - 1);
            int i1 = Mathf.Clamp(Mathf.FloorToInt(scaled), 0, count - 2);
            float u = scaled - i1;

            int i0 = Mathf.Max(0, i1 - 1);
            int i2 = Mathf.Min(count - 1, i1 + 1);
            int i3 = Mathf.Min(count - 1, i1 + 2);

            Vector3 pos = CatmullRom(Nodes[i0].Position, Nodes[i1].Position, Nodes[i2].Position, Nodes[i3].Position, u);
            Quaternion rot = Quaternion.Slerp(Nodes[i1].Rotation, Nodes[i2].Rotation, u);
            float fov = Mathf.Lerp(Nodes[i1].Fov, Nodes[i2].Fov, u);
            float roll = Mathf.Lerp(Nodes[i1].Roll, Nodes[i2].Roll, u);

            _cam.transform.position = pos;
            _cam.transform.rotation = rot;
            _cam.fieldOfView = Mathf.Clamp(fov, 10f, 110f);
            if (_orbit != null) _orbit.Roll = roll;
        }

        private static Vector3 CatmullRom(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
        {
            float t2 = t * t;
            float t3 = t2 * t;
            return 0.5f * (
                (2f * p1) +
                (-p0 + p2) * t +
                (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2 +
                (-p0 + 3f * p1 - 3f * p2 + p3) * t3);
        }
    }
}
