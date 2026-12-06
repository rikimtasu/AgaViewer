using System;
using System.Collections.Generic;
using UnityEngine;

namespace AgaViewer.Viewer
{
    public enum PhotoLightType
    {
        Point = 0,
        Spot = 1
    }

    /// <summary>
    /// UUUv5-inspired Custom Studio Light Rig.
    /// Spawns real-time Point & Spot lights anywhere in the scene (at camera or aimed at the actress),
    /// drives both native Unity Light components and global shader arrays (_PhotoLight*) so AGA toon
    /// characters & 3D stages receive crisp point/spot studio illumination with zero extra draw calls.
    /// </summary>
    public sealed class PhotoLightRig : MonoBehaviour
    {
        public const int MaxShaderLights = 8;

        public sealed class CustomLightEntry
        {
            public string Name;
            public bool Enabled = true;
            public PhotoLightType Type = PhotoLightType.Point;
            public Vector3 Position;
            public Vector3 RotationEuler;
            public Color Color = new Color(1.0f, 0.96f, 0.90f, 1f);
            public float Intensity = 1.25f;
            public float Range = 6.0f;
            public float SpotAngle = 48f;
            public Light UnityLight;
            public GameObject MarkerObj;
        }

        private static readonly int PropCount      = Shader.PropertyToID("_PhotoLightCount");
        private static readonly int PropPosRange   = Shader.PropertyToID("_PhotoLightPosRange");
        private static readonly int PropColorInt   = Shader.PropertyToID("_PhotoLightColorInt");
        private static readonly int PropDirSpot    = Shader.PropertyToID("_PhotoLightDirSpot");
        private static readonly int PropSceneDim   = Shader.PropertyToID("_PhotoSceneLightDim");

        public readonly List<CustomLightEntry> Lights = new List<CustomLightEntry>();
        public float SceneLightMultiplier = 1.0f; // 1.0 = normal scene light, 0.0 = studio darkroom
        public bool ShowLightGizmos = false;

        private readonly Vector4[] _posRangeArr = new Vector4[MaxShaderLights];
        private readonly Vector4[] _colorIntArr = new Vector4[MaxShaderLights];
        private readonly Vector4[] _dirSpotArr  = new Vector4[MaxShaderLights];
        private int _nextId = 1;

        public CustomLightEntry AddLight(PhotoLightType type, Vector3 pos, Vector3 lookAtTarget, Color? color = null, float intensity = 1.25f, float range = 6.5f, float spotAngle = 48f)
        {
            var go = new GameObject($"PhotoLight_{_nextId}");
            go.transform.SetParent(transform, false);
            go.transform.position = pos;
            Vector3 dir = lookAtTarget - pos;
            if (dir.sqrMagnitude > 0.0001f)
                go.transform.rotation = Quaternion.LookRotation(dir.normalized, Vector3.up);

            var unityLight = go.AddComponent<Light>();
            unityLight.type = type == PhotoLightType.Spot ? LightType.Spot : LightType.Point;
            unityLight.shadows = LightShadows.None;

            // Small visual bulb marker when ShowLightGizmos is enabled (hidden during screenshots)
            var marker = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            marker.name = "Marker";
            marker.transform.SetParent(go.transform, false);
            marker.transform.localScale = Vector3.one * 0.09f;
            var colComp = marker.GetComponent<Collider>();
            if (colComp != null) Destroy(colComp);
            var mr = marker.GetComponent<MeshRenderer>();
            if (mr != null)
            {
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                mr.receiveShadows = false;
                var sh = Shader.Find("Unlit/Color") ?? Shader.Find("Sprites/Default");
                if (sh != null) mr.material = new Material(sh);
            }
            marker.SetActive(ShowLightGizmos);

            var entry = new CustomLightEntry
            {
                Name = $"{(type == PhotoLightType.Spot ? "Spot" : "Point")} #{_nextId++}",
                Enabled = true,
                Type = type,
                Position = pos,
                RotationEuler = go.transform.eulerAngles,
                Color = color ?? new Color(1.0f, 0.96f, 0.90f, 1f),
                Intensity = intensity,
                Range = range,
                SpotAngle = spotAngle,
                UnityLight = unityLight,
                MarkerObj = marker
            };

            Lights.Add(entry);
            SyncLight(entry);
            UploadShaderGlobals();
            return entry;
        }

        public void RemoveLight(int index)
        {
            if (index < 0 || index >= Lights.Count) return;
            var e = Lights[index];
            if (e.UnityLight != null) Destroy(e.UnityLight.gameObject);
            Lights.RemoveAt(index);
            UploadShaderGlobals();
        }

        public void ClearAllLights()
        {
            for (int i = 0; i < Lights.Count; i++)
            {
                if (Lights[i].UnityLight != null)
                    Destroy(Lights[i].UnityLight.gameObject);
            }
            Lights.Clear();
            UploadShaderGlobals();
        }

        public void ApplyThreePointStudioPreset(Vector3 subjectPos)
        {
            ClearAllLights();
            SceneLightMultiplier = 0.45f;
            Vector3 aim = subjectPos + new Vector3(0f, 1.05f, 0f);
            // Warm Key Spot (front-right)
            AddLight(PhotoLightType.Spot, subjectPos + new Vector3(1.6f, 2.0f, 1.8f), aim,
                new Color(1.00f, 0.95f, 0.88f, 1f), 1.45f, 8.0f, 52f);
            // Cool Fill Point (front-left)
            AddLight(PhotoLightType.Point, subjectPos + new Vector3(-1.8f, 1.3f, 1.4f), aim,
                new Color(0.70f, 0.84f, 1.00f, 1f), 0.75f, 7.0f, 60f);
            // Cyan/Sky Rim Spot (back-top)
            AddLight(PhotoLightType.Spot, subjectPos + new Vector3(-0.6f, 2.2f, -1.9f), aim,
                new Color(0.65f, 0.92f, 1.00f, 1f), 1.60f, 8.0f, 45f);
        }

        public void AimLightAt(CustomLightEntry e, Vector3 target)
        {
            if (e == null) return;
            Vector3 dir = target - e.Position;
            if (dir.sqrMagnitude > 0.0001f)
            {
                e.RotationEuler = Quaternion.LookRotation(dir.normalized, Vector3.up).eulerAngles;
                SyncLight(e);
                UploadShaderGlobals();
            }
        }

        public void MoveLightToCamera(CustomLightEntry e, Camera cam, Vector3? aimAt = null)
        {
            if (e == null || cam == null) return;
            e.Position = cam.transform.position;
            e.RotationEuler = aimAt.HasValue && (aimAt.Value - e.Position).sqrMagnitude > 0.0001f
                ? Quaternion.LookRotation((aimAt.Value - e.Position).normalized, Vector3.up).eulerAngles
                : cam.transform.eulerAngles;
            SyncLight(e);
            UploadShaderGlobals();
        }

        public void SetMarkersVisible(bool visible)
        {
            for (int i = 0; i < Lights.Count; i++)
            {
                if (Lights[i].MarkerObj != null)
                    Lights[i].MarkerObj.SetActive(visible && Lights[i].Enabled);
            }
        }

        public void SyncAll()
        {
            for (int i = 0; i < Lights.Count; i++)
                SyncLight(Lights[i]);
            UploadShaderGlobals();
        }

        private void SyncLight(CustomLightEntry e)
        {
            if (e == null || e.UnityLight == null) return;
            var tr = e.UnityLight.transform;
            tr.position = e.Position;
            tr.eulerAngles = e.RotationEuler;

            e.UnityLight.enabled = e.Enabled;
            e.UnityLight.type = e.Type == PhotoLightType.Spot ? LightType.Spot : LightType.Point;
            e.UnityLight.color = e.Color;
            e.UnityLight.intensity = e.Intensity;
            e.UnityLight.range = Mathf.Max(0.25f, e.Range);
            e.UnityLight.spotAngle = Mathf.Clamp(e.SpotAngle, 8f, 150f);

            if (e.MarkerObj != null)
            {
                e.MarkerObj.SetActive(ShowLightGizmos && e.Enabled);
                var mr = e.MarkerObj.GetComponent<MeshRenderer>();
                if (mr != null && mr.material != null)
                    mr.material.color = e.Color;
            }
        }

        private void LateUpdate()
        {
            UploadShaderGlobals();
        }

        public void UploadShaderGlobals()
        {
            int active = 0;
            for (int i = 0; i < Lights.Count && active < MaxShaderLights; i++)
            {
                var e = Lights[i];
                if (e == null || !e.Enabled || e.Intensity <= 0.001f) continue;

                _posRangeArr[active] = new Vector4(e.Position.x, e.Position.y, e.Position.z, Mathf.Max(0.25f, e.Range));
                _colorIntArr[active] = new Vector4(e.Color.r, e.Color.g, e.Color.b, e.Intensity);

                if (e.Type == PhotoLightType.Spot)
                {
                    Vector3 fwd = Quaternion.Euler(e.RotationEuler) * Vector3.forward;
                    float cosHalf = Mathf.Cos(Mathf.Clamp(e.SpotAngle, 8f, 150f) * 0.5f * Mathf.Deg2Rad);
                    _dirSpotArr[active] = new Vector4(fwd.x, fwd.y, fwd.z, cosHalf);
                }
                else
                {
                    // w < -1.5 signals Point light (omnidirectional)
                    _dirSpotArr[active] = new Vector4(0f, -1f, 0f, -2f);
                }
                active++;
            }

            Shader.SetGlobalFloat(PropCount, active);
            Shader.SetGlobalFloat(PropSceneDim, Mathf.Clamp(SceneLightMultiplier, 0f, 1.5f));
            if (active > 0)
            {
                Shader.SetGlobalVectorArray(PropPosRange, _posRangeArr);
                Shader.SetGlobalVectorArray(PropColorInt, _colorIntArr);
                Shader.SetGlobalVectorArray(PropDirSpot, _dirSpotArr);
            }
        }

        private void OnDestroy()
        {
            Shader.SetGlobalFloat(PropCount, 0f);
            Shader.SetGlobalFloat(PropSceneDim, 1f);
        }
    }
}
