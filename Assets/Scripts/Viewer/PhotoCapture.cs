using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace AgaViewer.Viewer
{
    // All temporary scene changes are confined to the render, before the next player frame.
    internal sealed class PhotoCapture : IDisposable
    {
        private readonly Camera _camera;
        private readonly CameraClearFlags _clear;
        private readonly Color _background;
        private readonly RenderTexture _target, _active;
        private readonly PhotoPostFx _fx;
        private readonly bool _guide;
        private readonly List<Renderer> _hidden = new List<Renderer>();

        public PhotoCapture(Camera camera)
        {
            _camera = camera;
            _clear = camera.clearFlags;
            _background = camera.backgroundColor;
            _target = camera.targetTexture;
            _active = RenderTexture.active;
            _fx = camera.GetComponent<PhotoPostFx>();
            if (_fx != null)
            {
                _guide = _fx.FocusPeaking;
                _fx.FocusPeaking = false;
            }
        }

        private void Isolate(Transform subject)
        {
            if (subject == null || !subject.gameObject.activeInHierarchy)
                throw new InvalidOperationException("Select a visible actress for transparent capture.");
            _camera.clearFlags = CameraClearFlags.SolidColor;
            if (_fx != null) _fx.BypassForMatte = true;
            foreach (var r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
            {
                if (!r.enabled || r.forceRenderingOff) continue;
                if (r.transform.IsChildOf(subject) && (r is MeshRenderer || r is SkinnedMeshRenderer)) continue;
                _hidden.Add(r);
                r.forceRenderingOff = true;
            }
        }

        internal sealed class AllocationFailure : Exception
        {
            public AllocationFailure() : base("Cannot allocate photo texture.") { }
        }

        // Render both mattes in the same frame. The owner disposes this scope as soon as
        // readbacks are submitted; only the resolved textures live until GPU completion.
        public Task RenderAndSave(string path, int width, int height, int samples, Transform cutout)
        {
            if (cutout != null) Isolate(cutout);
            var target = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32) { antiAliasing = samples };
            try
            {
                if (!target.Create()) throw new AllocationFailure();
                _camera.targetTexture = target;
                if (cutout != null) _camera.backgroundColor = Color.black;
                _camera.Render();
                Task<byte[]> pixels = Read(target);
                Task<byte[]> matte = null;
                if (cutout != null)
                {
                    _camera.backgroundColor = Color.white;
                    _camera.Render();
                    matte = Read(target);
                }
                return Save(path, width, height, pixels, matte);
            }
            finally
            {
                _camera.targetTexture = _target;
                RenderTexture.active = _active;
                target.Release();
                DestroyTexture(target);
            }
        }

        private static Task<byte[]> Read(RenderTexture target)
        {
            var previous = RenderTexture.active;
            var resolved = RenderTexture.GetTemporary(target.width, target.height, 0, RenderTextureFormat.ARGB32);
            bool submitted = false;
            try
            {
                // The temporary pool can return a texture whose hardware surface is still lazy.
                if (resolved == null || !resolved.Create()) throw new AllocationFailure();
                Graphics.Blit(target, resolved);
                // Never rebind a multisampled source between the two camera renders.
                RenderTexture.active = previous;
                if (!SystemInfo.supportsAsyncGPUReadback || !SystemInfo.IsFormatSupported(resolved.graphicsFormat, FormatUsage.ReadPixels))
                    return Task.FromResult(ReadSync(resolved));
                var result = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                AsyncGPUReadback.Request(resolved, 0, TextureFormat.RGBA32, request =>
                {
                    try { result.SetResult(request.hasError ? ReadSync(resolved) : request.GetData<byte>().ToArray()); }
                    catch (Exception ex) { result.SetException(ex); }
                    finally { RenderTexture.ReleaseTemporary(resolved); }
                });
                submitted = true;
                return result.Task;
            }
            finally
            {
                RenderTexture.active = previous;
                if (!submitted && resolved != null) RenderTexture.ReleaseTemporary(resolved);
            }
        }

        private static byte[] ReadSync(RenderTexture source)
        {
            var previous = RenderTexture.active;
            var tex = new Texture2D(source.width, source.height, TextureFormat.RGBA32, false);
            try
            {
                RenderTexture.active = source;
                tex.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0, false);
                return tex.GetRawTextureData();
            }
            finally { RenderTexture.active = previous; DestroyTexture(tex); }
        }

        private static void DestroyTexture(Texture texture)
        {
            if (Application.isPlaying) UnityEngine.Object.Destroy(texture);
            else UnityEngine.Object.DestroyImmediate(texture);
        }

        private static async Task Save(string path, int width, int height, Task<byte[]> pixels, Task<byte[]> matte)
        {
            byte[] image = await pixels.ConfigureAwait(false);
            byte[] white = matte == null ? null : await matte.ConfigureAwait(false);
            await Task.Run(() =>
            {
                if (image.Length != width * height * 4 || (white != null && white.Length != image.Length))
                    throw new InvalidDataException("Unexpected pixel count.");
                if (white != null) RecoverAlpha(image, white);
                else for (int i = 3; i < image.Length; i += 4) image[i] = 255;
                byte[] png = ImageConversion.EncodeArrayToPNG(image, GraphicsFormat.R8G8B8A8_UNorm, (uint)width, (uint)height);
                if (png == null || png.Length == 0) throw new IOException("Could not encode photo.");
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                stream.Write(png, 0, png.Length);
            }).ConfigureAwait(false);
        }

        public void Dispose()
        {
            foreach (var r in _hidden) if (r != null) r.forceRenderingOff = false;
            if (_fx != null) { _fx.BypassForMatte = false; _fx.FocusPeaking = _guide; }
            _camera.clearFlags = _clear;
            _camera.backgroundColor = _background;
            _camera.targetTexture = _target;
            RenderTexture.active = _active;
        }

        // In this project's gamma pipeline, white - black is the fraction of background transmitted.
        // Recover straight RGBA even for bundled shaders which do not write usable alpha.
        public static void RecoverAlpha(byte[] black, byte[] white)
        {
            for (int i = 0; i < black.Length; i += 4)
            {
                int transmitted = (white[i] - black[i] + white[i+1] - black[i+1] + white[i+2] - black[i+2] + 1) / 3;
                int alpha = Math.Max(0, Math.Min(255, 255 - transmitted));
                black[i+3] = (byte)alpha;
                for (int c = i; c < i + 3; c++)
                    black[c] = alpha == 0 ? (byte)0 : (byte)Math.Min(255, (black[c] * 255 + alpha / 2) / alpha);
            }
        }
    }
}
