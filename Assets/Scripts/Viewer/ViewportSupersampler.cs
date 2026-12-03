using System;
using System.IO;
using UnityEngine;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Provides live viewport supersampling (SSAA 1.0x - 4.0x with 4x4 multi-tap resolve + MSAA),
    /// DLAA-style native-resolution Temporal AA + RCAS sharpening (Halton subpixel jitter + depth
    /// reprojection + YCoCg variance clamping), and crisp high-resolution offscreen PNG capture.
    /// </summary>
    public sealed class ViewportSupersampler : MonoBehaviour
    {
        private sealed class PresentBlit : MonoBehaviour
        {
            public RenderTexture Source;
            public float RenderScale = 1f;
            private Material _downsampleMat;

            private void OnRenderImage(RenderTexture src, RenderTexture dst)
            {
                if (Source == null)
                {
                    Graphics.Blit(src, dst);
                    return;
                }

                if (RenderScale > 1.05f)
                {
                    if (_downsampleMat == null)
                    {
                        Shader sh = Shader.Find("AgaViewer/SupersampleDownsample");
                        if (sh != null)
                            _downsampleMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
                    }
                    if (_downsampleMat != null)
                    {
                        _downsampleMat.SetFloat("_Scale", RenderScale);
                        Graphics.Blit(Source, dst, _downsampleMat);
                        return;
                    }
                }

                Graphics.Blit(Source, dst);
            }

            private void OnDestroy()
            {
                if (_downsampleMat != null)
                {
                    Destroy(_downsampleMat);
                    _downsampleMat = null;
                }
            }
        }

        /// <summary>
        /// Attached to the Main Camera to provide DLAA-style Temporal Anti-Aliasing + RCAS Sharpening.
        /// </summary>
        private sealed class DlaaTemporalEffect : MonoBehaviour
        {
            private static readonly Vector2[] Halton8 =
            {
                new Vector2(0.500000f, 0.333333f),
                new Vector2(0.250000f, 0.666667f),
                new Vector2(0.750000f, 0.111111f),
                new Vector2(0.125000f, 0.444444f),
                new Vector2(0.625000f, 0.777778f),
                new Vector2(0.375000f, 0.222222f),
                new Vector2(0.875000f, 0.555556f),
                new Vector2(0.062500f, 0.888889f)
            };

            public bool Enabled;
            public float Sharpness = 0.35f;
            public bool SuppressForCapture;

            private Camera _cam;
            private Material _mat;
            private RenderTexture _historyA;
            private RenderTexture _historyB;
            private bool _hasHistory;
            private int _frameIndex;
            private Matrix4x4 _prevVP;
            private Matrix4x4 _currVP;
            private Vector2 _jitterUv;

            private void Awake()
            {
                _cam = GetComponent<Camera>();
            }

            public void ResetHistory()
            {
                _hasHistory = false;
            }

            private void OnPreCull()
            {
                if (_cam == null) return;
                _cam.ResetProjectionMatrix();

                if (!Enabled || SuppressForCapture)
                {
                    _jitterUv = Vector2.zero;
                    return;
                }

                _cam.depthTextureMode |= DepthTextureMode.Depth;

                int w = _cam.pixelWidth > 0 ? _cam.pixelWidth : Screen.width;
                int h = _cam.pixelHeight > 0 ? _cam.pixelHeight : Screen.height;
                Vector2 halton = Halton8[_frameIndex % Halton8.Length];
                _frameIndex++;

                // Jitter in [-0.5, +0.5] pixel range
                float jx = (halton.x - 0.5f);
                float jy = (halton.y - 0.5f);
                _jitterUv = new Vector2(jx / Mathf.Max(1, w), jy / Mathf.Max(1, h));

                Matrix4x4 proj = _cam.projectionMatrix;
                _currVP = GL.GetGPUProjectionMatrix(proj, true) * _cam.worldToCameraMatrix;

                proj.m02 += (jx * 2f) / Mathf.Max(1, w);
                proj.m12 += (jy * 2f) / Mathf.Max(1, h);
                _cam.projectionMatrix = proj;
            }

            private void OnPostRender()
            {
                if (_cam != null && Enabled)
                    _cam.ResetProjectionMatrix();
            }

            private void EnsureHistoryRTs(int w, int h)
            {
                if (_historyA != null && _historyA.width == w && _historyA.height == h)
                    return;

                ReleaseHistory();
                _historyA = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32)
                {
                    name = "AgaDlaaHistoryA",
                    filterMode = FilterMode.Bilinear,
                    hideFlags = HideFlags.HideAndDontSave
                };
                _historyA.Create();

                _historyB = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32)
                {
                    name = "AgaDlaaHistoryB",
                    filterMode = FilterMode.Bilinear,
                    hideFlags = HideFlags.HideAndDontSave
                };
                _historyB.Create();
                _hasHistory = false;
            }

            private void OnRenderImage(RenderTexture src, RenderTexture dst)
            {
                if (!Enabled || SuppressForCapture)
                {
                    Graphics.Blit(src, dst);
                    return;
                }

                if (_mat == null)
                {
                    Shader sh = Shader.Find("AgaViewer/DlaaTemporalAA");
                    if (sh != null)
                        _mat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
                }

                if (_mat == null)
                {
                    Graphics.Blit(src, dst);
                    return;
                }

                EnsureHistoryRTs(src.width, src.height);

                _mat.SetTexture("_HistoryTex", _historyA);
                _mat.SetVector("_Jitter", new Vector4(_jitterUv.x, _jitterUv.y, 0f, 0f));
                _mat.SetFloat("_Feedback", 0.86f);
                _mat.SetFloat("_Sharpness", Mathf.Clamp01(Sharpness));
                _mat.SetFloat("_ResetHistory", _hasHistory ? 0f : 1f);
                _mat.SetMatrix("_InvCurrVP", _currVP.inverse);
                _mat.SetMatrix("_PrevVP", _hasHistory ? _prevVP : _currVP);

                // Pass 0: Temporal resolve into _historyB
                Graphics.Blit(src, _historyB, _mat, 0);
                // Pass 1: RCAS detail sharpening to output
                Graphics.Blit(_historyB, dst, _mat, 1);

                // Swap ping-pong history buffers
                var tmp = _historyA;
                _historyA = _historyB;
                _historyB = tmp;
                _prevVP = _currVP;
                _hasHistory = true;
            }

            private void ReleaseHistory()
            {
                if (_historyA != null) { _historyA.Release(); Destroy(_historyA); _historyA = null; }
                if (_historyB != null) { _historyB.Release(); Destroy(_historyB); _historyB = null; }
                _hasHistory = false;
            }

            private void OnDestroy()
            {
                ReleaseHistory();
                if (_mat != null) { Destroy(_mat); _mat = null; }
            }
        }

        private Camera _mainCam;
        private Camera _presentCam;
        private PresentBlit _presentBlit;
        private DlaaTemporalEffect _dlaa;
        private RenderTexture _ssRT;

        private float _renderScale = 1.0f;
        private int _msaaLevel = 4;
        private int _rtW;
        private int _rtH;
        private int _rtMsaa;

        public float RenderScale => _renderScale;
        public int MsaaLevel => _msaaLevel;
        public int ActiveRenderWidth => _ssRT != null ? _ssRT.width : Screen.width;
        public int ActiveRenderHeight => _ssRT != null ? _ssRT.height : Screen.height;

        public bool DlaaEnabled
        {
            get => _dlaa != null && _dlaa.Enabled;
            set
            {
                if (_dlaa != null)
                {
                    if (_dlaa.Enabled != value)
                        _dlaa.ResetHistory();
                    _dlaa.Enabled = value;
                }
            }
        }

        public float DlaaSharpness
        {
            get => _dlaa != null ? _dlaa.Sharpness : 0.35f;
            set
            {
                if (_dlaa != null)
                    _dlaa.Sharpness = Mathf.Clamp01(value);
            }
        }

        public void Init(Camera mainCamera)
        {
            _mainCam = mainCamera;
            QualitySettings.antiAliasing = _msaaLevel;
            if (_mainCam != null)
            {
                _dlaa = _mainCam.GetComponent<DlaaTemporalEffect>();
                if (_dlaa == null)
                    _dlaa = _mainCam.gameObject.AddComponent<DlaaTemporalEffect>();
                _dlaa.Enabled = false;
            }
            EnsurePresentCamera();
            SyncRenderTarget();
        }

        public void SetRenderScale(float scale)
        {
            _renderScale = Mathf.Clamp(scale, 1.0f, 4.0f);
            _dlaa?.ResetHistory();
            SyncRenderTarget();
        }

        public void SetMsaaLevel(int samples)
        {
            if (samples != 0 && samples != 2 && samples != 4 && samples != 8)
                samples = 4;
            _msaaLevel = samples;
            QualitySettings.antiAliasing = _msaaLevel;
            SyncRenderTarget();
        }

        private void EnsurePresentCamera()
        {
            if (_presentCam != null) return;
            var go = new GameObject("AgaViewportPresentCamera");
            go.transform.SetParent(transform, false);
            _presentCam = go.AddComponent<Camera>();
            _presentCam.clearFlags = CameraClearFlags.Nothing;
            _presentCam.cullingMask = 0;
            _presentCam.depth = 100f;
            _presentCam.allowHDR = false;
            _presentCam.allowMSAA = false;
            _presentCam.useOcclusionCulling = false;
            _presentCam.enabled = false;
            _presentBlit = go.AddComponent<PresentBlit>();
        }

        private void LateUpdate()
        {
            if (_mainCam == null) return;
            SyncRenderTarget();
        }

        private void SyncRenderTarget()
        {
            if (_mainCam == null) return;

            if (_renderScale <= 1.001f)
            {
                if (_mainCam.targetTexture == _ssRT)
                    _mainCam.targetTexture = null;
                if (_presentCam != null)
                    _presentCam.enabled = false;
                if (_presentBlit != null)
                {
                    _presentBlit.Source = null;
                    _presentBlit.RenderScale = 1f;
                }
                ReleaseRT();
                return;
            }

            int maxDim = Mathf.Min(SystemInfo.maxTextureSize, 8192);
            int targetW = Mathf.Clamp(Mathf.RoundToInt(Screen.width * _renderScale), 64, maxDim);
            int targetH = Mathf.Clamp(Mathf.RoundToInt(Screen.height * _renderScale), 64, maxDim);

            // Preserve exact window aspect ratio when clamped to maxDim (e.g. 4x SSAA on 1440p/4K)
            if (targetW == maxDim || targetH == maxDim)
            {
                float aspect = (float)Screen.width / Mathf.Max(1, Screen.height);
                if (aspect >= 1f)
                {
                    targetW = maxDim;
                    targetH = Mathf.Clamp(Mathf.RoundToInt(maxDim / aspect), 64, maxDim);
                }
                else
                {
                    targetH = maxDim;
                    targetW = Mathf.Clamp(Mathf.RoundToInt(maxDim * aspect), 64, maxDim);
                }
            }

            // Cap RT MSAA automatically at >1440p / >4K so 3x/4x SSAA never OOMs DX11 VRAM
            int targetMsaa = Mathf.Max(1, _msaaLevel);
            long pixels = (long)targetW * targetH;
            if (pixels > 3840L * 2160L)
                targetMsaa = 1;
            else if (pixels > 2560L * 1440L)
                targetMsaa = Mathf.Min(targetMsaa, 2);

            if (_ssRT == null || _rtW != targetW || _rtH != targetH || _rtMsaa != targetMsaa)
            {
                ReleaseRT();
                _ssRT = new RenderTexture(targetW, targetH, 24, RenderTextureFormat.ARGB32)
                {
                    name = "AgaViewerSupersampleRT",
                    antiAliasing = targetMsaa,
                    filterMode = FilterMode.Bilinear,
                    useMipMap = false,
                    autoGenerateMips = false
                };
                _ssRT.Create();
                _rtW = targetW;
                _rtH = targetH;
                _rtMsaa = targetMsaa;
                _dlaa?.ResetHistory();
            }

            _mainCam.targetTexture = _ssRT;
            EnsurePresentCamera();
            _presentBlit.Source = _ssRT;
            _presentBlit.RenderScale = (float)targetW / Mathf.Max(1, Screen.width);
            _presentCam.enabled = true;
        }

        /// <summary>
        /// Renders the 3D scene directly to a crisp high-resolution offscreen RenderTexture (with PhotoPostFx
        /// and MSAA, without IMGUI or subpixel jitter) and saves it as a lossless PNG file.
        /// </summary>
        public bool CaptureHighResPng(string outputPath, int targetWidth, int targetHeight, out int actualW, out int actualH, out string error)
        {
            actualW = 0;
            actualH = 0;
            error = null;

            if (_mainCam == null)
            {
                error = "Main Camera is unavailable.";
                return false;
            }

            int maxDim = Mathf.Min(SystemInfo.maxTextureSize, 8192);
            actualW = Mathf.Clamp(targetWidth, 64, maxDim);
            actualH = Mathf.Clamp(targetHeight, 64, maxDim);

            RenderTexture prevCamRT = _mainCam.targetTexture;
            RenderTexture prevActive = RenderTexture.active;
            RenderTexture shotRT = null;
            Texture2D tex = null;

            if (_dlaa != null) _dlaa.SuppressForCapture = true;

            try
            {
                int aa = Mathf.Clamp(Mathf.Max(4, _msaaLevel), 1, 8);
                if ((long)actualW * actualH > 3840L * 2160L)
                    aa = 1;
                shotRT = new RenderTexture(actualW, actualH, 24, RenderTextureFormat.ARGB32)
                {
                    name = "AgaViewerHighResShotRT",
                    antiAliasing = aa,
                    filterMode = FilterMode.Bilinear
                };
                shotRT.Create();

                _mainCam.targetTexture = shotRT;
                _mainCam.Render();

                RenderTexture.active = shotRT;
                tex = new Texture2D(actualW, actualH, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, actualW, actualH), 0, 0, false);
                tex.Apply(false, false);

                byte[] pngBytes = tex.EncodeToPNG();
                string dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllBytes(outputPath, pngBytes);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (_dlaa != null) _dlaa.SuppressForCapture = false;
                _mainCam.targetTexture = prevCamRT;
                RenderTexture.active = prevActive;
                if (tex != null) Destroy(tex);
                if (shotRT != null)
                {
                    shotRT.Release();
                    Destroy(shotRT);
                }
            }
        }

        private void ReleaseRT()
        {
            if (_ssRT != null)
            {
                if (_mainCam != null && _mainCam.targetTexture == _ssRT)
                    _mainCam.targetTexture = null;
                _ssRT.Release();
                Destroy(_ssRT);
                _ssRT = null;
            }
            _rtW = 0;
            _rtH = 0;
            _rtMsaa = 0;
        }

        private void OnDestroy()
        {
            ReleaseRT();
            if (_presentCam != null)
                Destroy(_presentCam.gameObject);
        }
    }
}
