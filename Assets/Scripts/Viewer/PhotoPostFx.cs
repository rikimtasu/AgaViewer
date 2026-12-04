using UnityEngine;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Lightweight Photo Studio / BattleSnapMode-inspired camera post-processing
    /// (Brightness, Contrast, Saturation, Vignette, Color Tint).
    /// </summary>
    [RequireComponent(typeof(Camera))]
    public sealed class PhotoPostFx : MonoBehaviour
    {
        public float Brightness = 1.0f;
        public float Contrast = 1.0f;
        public float Saturation = 1.0f;
        public float Vignette = 0.0f;
        public float Bloom = 0.0f;
        public float BackgroundBokeh = 0.0f;
        public float FocusDistance = 2.6f;
        public Color Tint = Color.white;

        private Camera _cam;
        private Material _mat;

        public bool IsNeutral =>
            Mathf.Abs(Brightness - 1f) < 0.001f &&
            Mathf.Abs(Contrast - 1f) < 0.001f &&
            Mathf.Abs(Saturation - 1f) < 0.001f &&
            Vignette < 0.001f &&
            Bloom < 0.001f &&
            BackgroundBokeh < 0.001f &&
            Mathf.Abs(Tint.r - 1f) < 0.001f &&
            Mathf.Abs(Tint.g - 1f) < 0.001f &&
            Mathf.Abs(Tint.b - 1f) < 0.001f;

        public void ResetAll()
        {
            Brightness = 1.0f;
            Contrast = 1.0f;
            Saturation = 1.0f;
            Vignette = 0.0f;
            Bloom = 0.0f;
            BackgroundBokeh = 0.0f;
            Tint = Color.white;
        }

        private void Awake()
        {
            _cam = GetComponent<Camera>();
        }

        private void OnPreRender()
        {
            if (BackgroundBokeh > 0.001f && _cam != null)
                _cam.depthTextureMode |= DepthTextureMode.Depth;
        }

        private void OnRenderImage(RenderTexture src, RenderTexture dst)
        {
            if (IsNeutral)
            {
                Graphics.Blit(src, dst);
                return;
            }

            if (_mat == null)
            {
                Shader sh = Shader.Find("AgaViewer/PhotoPostFx");
                if (sh != null)
                    _mat = new Material(sh);
            }

            if (_mat == null)
            {
                Graphics.Blit(src, dst);
                return;
            }

            float bokeh = Mathf.Clamp01(BackgroundBokeh);
            _mat.SetFloat("_Brightness", Brightness);
            _mat.SetFloat("_Contrast", Contrast);
            _mat.SetFloat("_Saturation", Saturation);
            _mat.SetFloat("_Vignette", Vignette);
            _mat.SetFloat("_Bloom", Bloom);
            _mat.SetFloat("_Bokeh", bokeh);
            _mat.SetFloat("_FocusDist", Mathf.Max(0.4f, FocusDistance));
            _mat.SetColor("_Tint", Tint);

            if (bokeh > 0.001f)
            {
                int hw = Mathf.Max(1, src.width / 2);
                int hh = Mathf.Max(1, src.height / 2);
                RenderTexture rtPrefilter = RenderTexture.GetTemporary(hw, hh, 0, src.format);
                RenderTexture rtBlur = RenderTexture.GetTemporary(hw, hh, 0, src.format);
                RenderTexture rtPost = RenderTexture.GetTemporary(hw, hh, 0, src.format);
                try
                {
                    rtPrefilter.filterMode = FilterMode.Bilinear;
                    rtBlur.filterMode = FilterMode.Bilinear;
                    rtPost.filterMode = FilterMode.Bilinear;

                    Graphics.Blit(src, rtPrefilter, _mat, 0);
                    Graphics.Blit(rtPrefilter, rtBlur, _mat, 1);
                    Graphics.Blit(rtBlur, rtPost, _mat, 2);
                    _mat.SetTexture("_BokehTex", rtPost);
                    Graphics.Blit(src, dst, _mat, 3);
                }
                finally
                {
                    RenderTexture.ReleaseTemporary(rtPrefilter);
                    RenderTexture.ReleaseTemporary(rtBlur);
                    RenderTexture.ReleaseTemporary(rtPost);
                }
            }
            else
            {
                Graphics.Blit(src, dst, _mat, 3);
            }
        }

        private void OnDestroy()
        {
            if (_mat != null)
                Destroy(_mat);
        }
    }
}
