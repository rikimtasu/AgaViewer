using UnityEngine;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Lightweight Photo Studio / BattleSnapMode-inspired camera post-processing
    /// (Camera Depth-of-Field Bokeh, Bloom, Brightness, Contrast, Saturation, Vignette, Color Tint).
    /// </summary>
    [RequireComponent(typeof(Camera))]
    public sealed class PhotoPostFx : MonoBehaviour
    {
        private static readonly int PropBrightness     = Shader.PropertyToID("_Brightness");
        private static readonly int PropContrast       = Shader.PropertyToID("_Contrast");
        private static readonly int PropSaturation     = Shader.PropertyToID("_Saturation");
        private static readonly int PropVignette       = Shader.PropertyToID("_Vignette");
        private static readonly int PropBloom          = Shader.PropertyToID("_Bloom");
        private static readonly int PropBokeh          = Shader.PropertyToID("_Bokeh");
        private static readonly int PropFocusDist      = Shader.PropertyToID("_FocusDist");
        private static readonly int PropFocusRange     = Shader.PropertyToID("_FocusRange");
        private static readonly int PropDofFalloff     = Shader.PropertyToID("_DofFalloff");
        private static readonly int PropNearBlur       = Shader.PropertyToID("_NearBlur");
        private static readonly int PropBokehHighlight = Shader.PropertyToID("_BokehHighlight");
        private static readonly int PropFocusPeaking   = Shader.PropertyToID("_FocusPeaking");
        private static readonly int PropExposure       = Shader.PropertyToID("_Exposure");
        private static readonly int PropTemperature    = Shader.PropertyToID("_Temperature");
        private static readonly int PropChromaticAberr = Shader.PropertyToID("_ChromaticAberration");
        private static readonly int PropFilmGrain      = Shader.PropertyToID("_FilmGrain");
        private static readonly int PropSharpness      = Shader.PropertyToID("_Sharpness");
        private static readonly int PropLetterbox      = Shader.PropertyToID("_Letterbox");
        private static readonly int PropTint           = Shader.PropertyToID("_Tint");
        private static readonly int PropBokehTex       = Shader.PropertyToID("_BokehTex");

        public float Brightness = 1.0f;
        public float Contrast = 1.0f;
        public float Saturation = 1.0f;
        public float Vignette = 0.0f;
        public float Bloom = 0.0f;
        public float BackgroundBokeh = 0.0f;
        public float FocusDistance = 2.6f;
        public Transform FocusTarget;
        public float FocusOffset;
        public float FocusRange = 1.1f;
        public float DofFalloff = 4.5f;
        public float NearBlur = 0.0f;
        public float BokehHighlight = 0.65f;
        public bool FocusPeaking = false;
        internal bool BypassForMatte;
        public float Exposure = 0.0f;
        public float Temperature = 0.0f;
        public float ChromaticAberration = 0.0f;
        public float FilmGrain = 0.0f;
        public float Sharpness = 0.0f;
        public float Letterbox = 0.0f;
        public Color Tint = Color.white;

        private Camera _cam;
        private Material _mat;
        private bool _depthRequestedBySelf;

        public bool IsNeutral =>
            Mathf.Abs(Brightness - 1f) < 0.001f &&
            Mathf.Abs(Contrast - 1f) < 0.001f &&
            Mathf.Abs(Saturation - 1f) < 0.001f &&
            Vignette < 0.001f &&
            Bloom < 0.001f &&
            BackgroundBokeh < 0.001f &&
            !FocusPeaking &&
            Mathf.Abs(Exposure) < 0.001f &&
            Mathf.Abs(Temperature) < 0.001f &&
            ChromaticAberration < 0.001f &&
            FilmGrain < 0.001f &&
            Sharpness < 0.001f &&
            Letterbox < 0.001f &&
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
            FocusDistance = 2.6f;
            FocusRange = 1.1f;
            DofFalloff = 4.5f;
            NearBlur = 0.0f;
            BokehHighlight = 0.65f;
            FocusPeaking = false;
            Exposure = 0.0f;
            Temperature = 0.0f;
            ChromaticAberration = 0.0f;
            FilmGrain = 0.0f;
            Sharpness = 0.0f;
            Letterbox = 0.0f;
            Tint = Color.white;
        }

        private void Awake()
        {
            _cam = GetComponent<Camera>();
        }

        // OnPreCull (not OnPreRender) so the depth prepass is scheduled for THIS frame, not the next one.
        private void OnPreCull()
        {
            // Read the animated target after both the dolly and the look-at pass have moved.
            if (FocusTarget != null && FocusTarget.gameObject.activeInHierarchy)
            {
                float depth = Vector3.Dot(FocusTarget.position - transform.position, transform.forward);
                if (depth > 0f) FocusDistance = Mathf.Max(0.01f, depth + FocusOffset);
            }
            if (_cam == null) return;
            bool needDepth = BackgroundBokeh > 0.001f || FocusPeaking;
            if (needDepth)
            {
                // Only claim ownership if we actually added the flag; never strip depth another feature requested.
                if ((_cam.depthTextureMode & DepthTextureMode.Depth) == 0)
                {
                    _cam.depthTextureMode |= DepthTextureMode.Depth;
                    _depthRequestedBySelf = true;
                }
            }
            else if (_depthRequestedBySelf)
            {
                // Release extra depth prepass when DoF and Focus Guide are turned off
                _cam.depthTextureMode &= ~DepthTextureMode.Depth;
                _depthRequestedBySelf = false;
            }
        }

        private void OnRenderImage(RenderTexture src, RenderTexture dst)
        {
            if (BypassForMatte || IsNeutral)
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
            _mat.SetFloat(PropBrightness, Brightness);
            _mat.SetFloat(PropContrast, Contrast);
            _mat.SetFloat(PropSaturation, Saturation);
            _mat.SetFloat(PropVignette, Vignette);
            _mat.SetFloat(PropBloom, Bloom);
            _mat.SetFloat(PropBokeh, bokeh);
            _mat.SetFloat(PropFocusDist, Mathf.Max(0.25f, FocusDistance));
            _mat.SetFloat(PropFocusRange, Mathf.Clamp(FocusRange, 0.2f, 8.0f));
            _mat.SetFloat(PropDofFalloff, Mathf.Clamp(DofFalloff, 0.4f, 12.0f));
            _mat.SetFloat(PropNearBlur, Mathf.Clamp01(NearBlur));
            _mat.SetFloat(PropBokehHighlight, Mathf.Clamp(BokehHighlight, 0f, 2.5f));
            _mat.SetFloat(PropFocusPeaking, FocusPeaking ? 1f : 0f);
            _mat.SetFloat(PropExposure, Mathf.Clamp(Exposure, -2.5f, 2.5f));
            _mat.SetFloat(PropTemperature, Mathf.Clamp(Temperature, -1f, 1f));
            _mat.SetFloat(PropChromaticAberr, Mathf.Clamp01(ChromaticAberration));
            _mat.SetFloat(PropFilmGrain, Mathf.Clamp01(FilmGrain));
            _mat.SetFloat(PropSharpness, Mathf.Clamp01(Sharpness));
            _mat.SetFloat(PropLetterbox, Mathf.Clamp(Letterbox, 0f, 0.25f));
            _mat.SetColor(PropTint, Tint);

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
                    _mat.SetTexture(PropBokehTex, rtPost);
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
            if (_depthRequestedBySelf && _cam != null)
                _cam.depthTextureMode &= ~DepthTextureMode.Depth;
            if (_mat != null)
                Destroy(_mat);
        }
    }
}
