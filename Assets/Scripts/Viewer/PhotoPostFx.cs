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
        public Color Tint = Color.white;

        private Material _mat;

        public bool IsNeutral =>
            Mathf.Abs(Brightness - 1f) < 0.001f &&
            Mathf.Abs(Contrast - 1f) < 0.001f &&
            Mathf.Abs(Saturation - 1f) < 0.001f &&
            Vignette < 0.001f &&
            Mathf.Abs(Tint.r - 1f) < 0.001f &&
            Mathf.Abs(Tint.g - 1f) < 0.001f &&
            Mathf.Abs(Tint.b - 1f) < 0.001f;

        public void ResetAll()
        {
            Brightness = 1.0f;
            Contrast = 1.0f;
            Saturation = 1.0f;
            Vignette = 0.0f;
            Tint = Color.white;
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

            _mat.SetFloat("_Brightness", Brightness);
            _mat.SetFloat("_Contrast", Contrast);
            _mat.SetFloat("_Saturation", Saturation);
            _mat.SetFloat("_Vignette", Vignette);
            _mat.SetColor("_Tint", Tint);
            Graphics.Blit(src, dst, _mat);
        }

        private void OnDestroy()
        {
            if (_mat != null)
                Destroy(_mat);
        }
    }
}
