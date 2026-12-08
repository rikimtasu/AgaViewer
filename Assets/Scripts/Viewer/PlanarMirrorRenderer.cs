using System;
using UnityEngine;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Real-time crisp planar mirror reflection renderer for Alice Gear Aegis dressing room stages
    /// (hd/home/dresser dstg1_*, gch_stage_0927, etc.). Matches active camera resolution (up to 4K)
    /// so reflections stay razor-sharp even on 1440p/4K displays and SSAA modes.
    /// </summary>
    [RequireComponent(typeof(Renderer))]
    public sealed class PlanarMirrorRenderer : MonoBehaviour
    {
        public const int MirrorLayer = 31;
        private const int MaxMirrorDimension = 4096;
        private const float ClipPlaneOffset = 0.02f;

        /// <summary>Global mirror resolution multiplier relative to active camera pixels (1.0 = Native, 1.5 = Sharp, 2.0 = Ultra).</summary>
        public static float GlobalMirrorScale = 1.0f;

        /// <summary>Toggle the subtle frosted glass overlay (mirrorOver) on top of the mirror.</summary>
        public static bool GlobalMirrorGlassSheen = true;

        private static int _activeMirrorCount;

        /// <summary>True while at least one enabled PlanarMirrorRenderer exists in the active scene.</summary>
        public static bool HasActiveMirror => _activeMirrorCount > 0;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            _activeMirrorCount = 0;
            _insideRendering = false;
        }

        private static bool _insideRendering;

        private Renderer _renderer;
        private MeshFilter _meshFilter;
        private Material _mirrorMat;
        private Camera _reflectionCam;
        private RenderTexture _reflectionRT;
        private Vector3 _localPlaneNormal = Vector3.right;
        private bool _hasLocalPlaneNormal;
        private int _rtW;
        private int _rtH;
        private int _rtMsaa;

        /// <summary>Optional overlay renderer (e.g. mirrorOver glass sheen) excluded from mirror capture via layer 31.</summary>
        public Renderer PairedOverlayRenderer;

        private void Awake()
        {
            _renderer = GetComponent<Renderer>();
            _meshFilter = GetComponent<MeshFilter>();
            gameObject.layer = MirrorLayer;
            ComputeLocalPlaneNormal();
            SetupMirrorMaterial();
        }

        private void OnEnable()
        {
            _activeMirrorCount++;
        }

        private void OnDisable()
        {
            _activeMirrorCount = Mathf.Max(0, _activeMirrorCount - 1);
        }

        private void ComputeLocalPlaneNormal()
        {
            if (_meshFilter != null && _meshFilter.sharedMesh != null)
            {
                Vector3 ext = _meshFilter.sharedMesh.bounds.extents;
                if (ext.x <= ext.y && ext.x <= ext.z) _localPlaneNormal = Vector3.right;
                else if (ext.y <= ext.x && ext.y <= ext.z) _localPlaneNormal = Vector3.up;
                else _localPlaneNormal = Vector3.forward;
                _hasLocalPlaneNormal = true;
            }
        }

        private void SetupMirrorMaterial()
        {
            if (_renderer == null) return;
            Shader mirrorSh = Shader.Find("AgaViewer/PlanarMirror");
            if (mirrorSh == null) return;

            _mirrorMat = new Material(mirrorSh)
            {
                name = "AgaPlanarMirrorInstance",
                hideFlags = HideFlags.HideAndDontSave
            };
            _mirrorMat.SetColor("_Tint", new Color(0.98f, 0.99f, 1.0f, 1.0f));
            _renderer.sharedMaterial = _mirrorMat;
        }

        private void EnsureCameraAndRT(Camera srcCam)
        {
            if (_reflectionCam == null)
            {
                var go = new GameObject($"AgaMirrorCam_{GetInstanceID()}")
                {
                    hideFlags = HideFlags.HideAndDontSave
                };
                _reflectionCam = go.AddComponent<Camera>();
                _reflectionCam.enabled = false;
                _reflectionCam.allowHDR = false;
                _reflectionCam.useOcclusionCulling = false;
            }

            int srcW = srcCam.pixelWidth > 0 ? srcCam.pixelWidth : Screen.width;
            int srcH = srcCam.pixelHeight > 0 ? srcCam.pixelHeight : Screen.height;
            float scale = Mathf.Clamp(GlobalMirrorScale, 0.5f, 2.0f);
            int maxDim = Mathf.Min(SystemInfo.maxTextureSize, MaxMirrorDimension);

            int targetW = Mathf.Clamp(Mathf.RoundToInt(srcW * scale), 256, maxDim);
            int targetH = Mathf.Clamp(Mathf.RoundToInt(srcH * scale), 256, maxDim);

            // Preserve exact aspect ratio if clamped by maxDim
            if (targetW == maxDim || targetH == maxDim)
            {
                float aspect = (float)srcW / Mathf.Max(1, srcH);
                if (aspect >= 1f)
                {
                    targetW = maxDim;
                    targetH = Mathf.Clamp(Mathf.RoundToInt(maxDim / aspect), 256, maxDim);
                }
                else
                {
                    targetH = maxDim;
                    targetW = Mathf.Clamp(Mathf.RoundToInt(maxDim * aspect), 256, maxDim);
                }
            }

            // Cap MSAA safely at very high mirror resolutions to avoid VRAM bloat
            int desiredMsaa = Mathf.Max(1, QualitySettings.antiAliasing);
            if ((long)targetW * targetH > 2560L * 1440L)
                desiredMsaa = Mathf.Min(desiredMsaa, 2);
            if ((long)targetW * targetH > 3840L * 2160L)
                desiredMsaa = 1;
            if (desiredMsaa != 1 && desiredMsaa != 2 && desiredMsaa != 4 && desiredMsaa != 8)
                desiredMsaa = 2;

            if (_reflectionRT == null || _rtW != targetW || _rtH != targetH || _rtMsaa != desiredMsaa)
            {
                if (_reflectionRT != null)
                {
                    _reflectionRT.Release();
                    Destroy(_reflectionRT);
                }

                _reflectionRT = new RenderTexture(targetW, targetH, 24, RenderTextureFormat.ARGB32)
                {
                    name = $"AgaMirrorRT_{GetInstanceID()}",
                    antiAliasing = desiredMsaa,
                    anisoLevel = 8,
                    filterMode = FilterMode.Bilinear,
                    useMipMap = false,
                    autoGenerateMips = false,
                    hideFlags = HideFlags.HideAndDontSave
                };
                _reflectionRT.Create();
                _rtW = targetW;
                _rtH = targetH;
                _rtMsaa = desiredMsaa;

                if (_mirrorMat != null)
                    _mirrorMat.SetTexture("_ReflectionTex", _reflectionRT);
            }
        }

        private void OnWillRenderObject()
        {
            if (!enabled || _renderer == null || _mirrorMat == null)
                return;

            Camera srcCam = Camera.current;
            if (srcCam == null || srcCam == _reflectionCam)
                return;

            if (srcCam.cullingMask == 0 || srcCam.cameraType == CameraType.Preview)
                return;

            if (_insideRendering)
                return;

            _insideRendering = true;
            bool prevInvert = GL.invertCulling;

            try
            {
                if (!_hasLocalPlaneNormal)
                    ComputeLocalPlaneNormal();

                if (gameObject.layer != MirrorLayer)
                    gameObject.layer = MirrorLayer;
                if (PairedOverlayRenderer != null)
                {
                    if (PairedOverlayRenderer.gameObject.layer != MirrorLayer)
                        PairedOverlayRenderer.gameObject.layer = MirrorLayer;
                    if (PairedOverlayRenderer.enabled != GlobalMirrorGlassSheen)
                        PairedOverlayRenderer.enabled = GlobalMirrorGlassSheen;
                }

                EnsureCameraAndRT(srcCam);

                Vector3 pos = _renderer.bounds.center;
                Vector3 normal = transform.TransformDirection(_localPlaneNormal).normalized;

                Vector3 camToMirror = srcCam.transform.position - pos;
                if (Vector3.Dot(normal, camToMirror) < 0f)
                    normal = -normal;

                float d = -Vector3.Dot(normal, pos) - ClipPlaneOffset;
                Vector4 reflectionPlane = new Vector4(normal.x, normal.y, normal.z, d);

                Matrix4x4 reflection = CalculateReflectionMatrix(reflectionPlane);

                _reflectionCam.CopyFrom(srcCam);
                _reflectionCam.enabled = false;
                _reflectionCam.aspect = srcCam.aspect;
                _reflectionCam.cullingMask = srcCam.cullingMask & ~(1 << MirrorLayer);
                _reflectionCam.targetTexture = _reflectionRT;
                _reflectionCam.worldToCameraMatrix = srcCam.worldToCameraMatrix * reflection;

                Vector4 clipPlane = CameraSpacePlane(_reflectionCam, pos, normal, 1.0f);
                _reflectionCam.projectionMatrix = srcCam.CalculateObliqueMatrix(clipPlane);
                _reflectionCam.transform.position = reflection.MultiplyPoint(srcCam.transform.position);

                GL.invertCulling = true;
                _reflectionCam.Render();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AgaViewer] Planar mirror render warning: {ex.Message}");
            }
            finally
            {
                GL.invertCulling = prevInvert;
                _insideRendering = false;
            }
        }

        private static Vector4 CameraSpacePlane(Camera cam, Vector3 pos, Vector3 normal, float sideSign)
        {
            Vector3 offsetPos = pos + normal * ClipPlaneOffset;
            Matrix4x4 m = cam.worldToCameraMatrix;
            Vector3 cpos = m.MultiplyPoint(offsetPos);
            Vector3 cnormal = m.MultiplyVector(normal).normalized * sideSign;
            return new Vector4(cnormal.x, cnormal.y, cnormal.z, -Vector3.Dot(cpos, cnormal));
        }

        private static Matrix4x4 CalculateReflectionMatrix(Vector4 plane)
        {
            Matrix4x4 m = Matrix4x4.identity;
            m.m00 = 1f - 2f * plane.x * plane.x;
            m.m01 = -2f * plane.x * plane.y;
            m.m02 = -2f * plane.x * plane.z;
            m.m03 = -2f * plane.w * plane.x;

            m.m10 = -2f * plane.y * plane.x;
            m.m11 = 1f - 2f * plane.y * plane.y;
            m.m12 = -2f * plane.y * plane.z;
            m.m13 = -2f * plane.w * plane.y;

            m.m20 = -2f * plane.z * plane.x;
            m.m21 = -2f * plane.z * plane.y;
            m.m22 = 1f - 2f * plane.z * plane.z;
            m.m23 = -2f * plane.w * plane.z;

            m.m30 = 0f;
            m.m31 = 0f;
            m.m32 = 0f;
            m.m33 = 1f;
            return m;
        }

        private void OnDestroy()
        {
            if (_reflectionCam != null)
            {
                _reflectionCam.targetTexture = null;
                Destroy(_reflectionCam.gameObject);
                _reflectionCam = null;
            }
            if (_reflectionRT != null)
            {
                _reflectionRT.Release();
                Destroy(_reflectionRT);
                _reflectionRT = null;
            }
            if (_mirrorMat != null)
            {
                Destroy(_mirrorMat);
                _mirrorMat = null;
            }
        }
    }
}
