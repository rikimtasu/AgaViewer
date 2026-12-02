using System;
using System.IO;
using UnityEngine;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Provides live viewport supersampling (SSAA 1.0x - 2.0x + MSAA) and crisp high-resolution
    /// offscreen PNG screenshot capture (1x, 2x, 4x, 4K 3840x2160, 8K 7680x4320) with PhotoPostFx
    /// applied and zero IMGUI overlay.
    /// </summary>
    public sealed class ViewportSupersampler : MonoBehaviour
    {
        private sealed class PresentBlit : MonoBehaviour
        {
            public RenderTexture Source;

            private void OnRenderImage(RenderTexture src, RenderTexture dst)
            {
                if (Source != null)
                    Graphics.Blit(Source, dst);
                else
                    Graphics.Blit(src, dst);
            }
        }

        private Camera _mainCam;
        private Camera _presentCam;
        private PresentBlit _presentBlit;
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

        public void Init(Camera mainCamera)
        {
            _mainCam = mainCamera;
            QualitySettings.antiAliasing = _msaaLevel;
            EnsurePresentCamera();
            SyncRenderTarget();
        }

        public void SetRenderScale(float scale)
        {
            _renderScale = Mathf.Clamp(scale, 1.0f, 2.5f);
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
                    _presentBlit.Source = null;
                ReleaseRT();
                return;
            }

            int maxDim = Mathf.Min(SystemInfo.maxTextureSize, 7680);
            int targetW = Mathf.Clamp(Mathf.RoundToInt(Screen.width * _renderScale), 64, maxDim);
            int targetH = Mathf.Clamp(Mathf.RoundToInt(Screen.height * _renderScale), 64, maxDim);
            int targetMsaa = Mathf.Max(1, _msaaLevel);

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
            }

            _mainCam.targetTexture = _ssRT;
            EnsurePresentCamera();
            _presentBlit.Source = _ssRT;
            _presentCam.enabled = true;
        }

        /// <summary>
        /// Renders the 3D scene directly to a crisp high-resolution offscreen RenderTexture (with PhotoPostFx
        /// and MSAA, without IMGUI) and saves it as a lossless PNG file.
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

            try
            {
                int aa = Mathf.Clamp(Mathf.Max(4, _msaaLevel), 1, 8);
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
