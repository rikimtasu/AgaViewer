#if UNITY_EDITOR
using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using AgaViewer.Core;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace AgaViewer.Viewer
{
    // Batch-only regression checks. Uses a throwaway scene and no game data or autosaves.
    public sealed partial class AgaViewerApp
    {
        public static void RunStudioChecks()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Run this check with -batchmode.");
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var host = new GameObject("Studio checks");
            host.SetActive(false);
            var app = host.AddComponent<AgaViewerApp>();
            app._autoSaveScene = false;
            app.CheckStudio();
        }

        private static void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException("Studio check failed: " + label);
            Debug.Log("[StudioCheck] PASS " + label);
        }

        private void CheckStudio()
        {
            var cam = new GameObject("Camera");
            _mainCamera = cam.AddComponent<Camera>();
            _mainCamera.enabled = false;
            _mainCamera.clearFlags = CameraClearFlags.SolidColor;
            _mainCamera.backgroundColor = Color.blue;
            _orbitCam = cam.AddComponent<OrbitCameraController>();
            _cameraPath = cam.AddComponent<PhotoCameraPath>();
            _cameraPath.Initialize(_mainCamera, _orbitCam);
            _photoFx = cam.AddComponent<PhotoPostFx>();
            _supersampler = gameObject.AddComponent<ViewportSupersampler>();
            typeof(ViewportSupersampler).GetField("_mainCam", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(_supersampler, _mainCamera);
            var actor = new GameObject("A");
            var other = new GameObject("B");
            other.transform.SetPositionAndRotation(new Vector3(5, 1, 0), Quaternion.Euler(0, 90, 0));
            foreach (var root in new[] { actor, other })
            {
                var assembler = new AvatarAssembler(null, null);
                typeof(AvatarAssembler).GetProperty("CharacterRoot").SetValue(assembler, root);
                _slots.Add(new ActressSlot { Assembler = assembler, AnimPlayer = root.AddComponent<AvatarAnimationPlayer>() });
            }
            _pinA = _slots[0]; _pinB = _slots[1];
            var clip = new AnimationClip { name = "sample", frameRate = 24f };
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("child", typeof(Transform), "m_LocalPosition.x"), AnimationCurve.Linear(0, 0, 1, 1));
            new GameObject("child").transform.SetParent(actor.transform);
            _animPlayer.PlayClips(actor.AddComponent<Animator>(), clip, clip, clip, clip);
            _animPlayer.CurrentTime = 0.25f;
            _animPlayer.MarkPreview(true);
            _animPlayer.CurrentTime = 0.75f;
            _animPlayer.MarkPreview(false);
            _animPlayer.PlaybackSpeed = 0.5f;
            _animPlayer.StepSample(-1);
            Check(!_animPlayer.IsPlaying && Mathf.Abs(_animPlayer.CurrentTime - 17f/24) < 0.0001f, "reverse step at 24 fps");
            _animPlayer.StepSample(1);
            _animPlayer.SetPlaying(true);
            typeof(AvatarAnimationPlayer).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(_animPlayer, null);
            Check(_animPlayer.CurrentTime >= 0.25f && _animPlayer.CurrentTime < 0.75f && !_animPlayer.IsInSecondaryLoop, "preview wrap stays in entry stage");
            _animPlayer.Stop();
            Check(!_animPlayer.PreviewRange, "clear range on stop");

            var view = new OrbitView { Target = new Vector3(0, 0.3f, 0.2f), Yaw = 10, Distance = 3, Fov = 40 };
            ApplyView(view);
            CompareCostumes();
            Check(ActiveSlot == _pinB && Mathf.Abs(_orbitCam.Yaw - 100) < 0.001f, "comparison heading");
            CompareCostumes();
            Check((_orbitCam.Target - view.Target).sqrMagnitude < 1e-8f, "comparison round trip");

            var face = new GameObject("face").AddComponent<SkinnedMeshRenderer>();
            face.transform.SetParent(actor.transform);
            var mesh = new Mesh { vertices = new[] { Vector3.zero } };
            mesh.AddBlendShapeFrame("smile", 100, new[] { Vector3.up }, null, null);
            face.sharedMesh = mesh;
            _animPlayer.BindFaceRenderer(face);
            _animPlayer.SetBlendShapeOverride(0, 20);
            var expr = new Expression { shapes = new[] { "absent", "smile" }, weights = new[] { 10f, 80f } };
            PreviewExpression(face, expr);
            _expressionStrength = 0.5f;
            BlendExpression();
            Check(_animPlayer.ExpressionPreview.Count == 1 && _animPlayer.ExpressionPreview[0] == 50 && _animPlayer.BlendShapeOverrides[0] == 20, "blend by name without committing");
            FinishExpression(false);
            Check(_animPlayer.ExpressionPreview == null && face.GetBlendShapeWeight(0) == 20, "cancel expression");
            PreviewExpression(face, expr);
            FinishExpression(true);
            Check(_animPlayer.BlendShapeOverrides[0] == 80, "apply expression");
            face.enabled = false;

            var item = GameObject.CreatePrimitive(PrimitiveType.Quad);
            item.transform.SetParent(actor.transform);
            item.transform.localPosition = new Vector3(0, 0.45f, 0);
            var blocker = GameObject.CreatePrimitive(PrimitiveType.Cube);
            blocker.transform.SetParent(other.transform, true);
            blocker.transform.position = new Vector3(0, 0, -1);
            InspectPart(PartCategory.ShotWeapon, new[] { item }, true);
            Check(blocker.GetComponent<Renderer>().forceRenderingOff && _orbitCam.Target == item.transform.position, "solo and frame");
            ExitSolo();
            Check(!blocker.GetComponent<Renderer>().forceRenderingOff && _orbitCam.Target == view.Target, "restore solo");
            view.Target = Vector3.zero; view.Yaw = 0;
            ApplyView(view);
            _photoFx.FocusTarget = item.transform;
            _photoFx.FocusOffset = -0.1f;
            typeof(PhotoPostFx).GetMethod("OnPreCull", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(_photoFx, null);
            Check(Mathf.Abs(_photoFx.FocusDistance - 2.9f) < 0.001f, "off-axis focus depth");
            foreach (var shaderName in new[] { "AgaViewer/Alice_Toon_Line_01_Home", "AgaViewer/Alice_Toon_Line_01_Matcap_Home" })
            {
                var material = new Material(Shader.Find(shaderName));
                // Batch mode has no swapchain. Compile without binding a pass to a missing framebuffer.
                ShaderUtil.CompilePass(material, 1, true);
                Check(ShaderUtil.IsPassCompiled(material, 1) && !ShaderUtil.ShaderHasError(material.shader), shaderName + " outline pass");
            }
            var red = new Texture2D(1, 1);
            red.SetPixel(0, 0, new Color(1, 0, 0, 0.5f));
            red.Apply();
            item.GetComponent<Renderer>().sharedMaterial = new Material(Shader.Find("Unlit/Transparent")) { mainTexture = red };
            _photoFx.FocusPeaking = true;
            _transparentShot = true;
            _sequenceCount = 4;
            string dir = Path.Combine(Application.temporaryCachePath, "studio-" + Guid.NewGuid().ToString("N"));
            Debug.Log($"[StudioCheck] {SystemInfo.graphicsDeviceType}, async {SystemInfo.supportsAsyncGPUReadback}, {dir}");
            void Drive(IEnumerator operation, bool cancel = false)
            {
                var timeout = System.Diagnostics.Stopwatch.StartNew();
                while (operation.MoveNext())
                {
                    if (timeout.Elapsed.TotalSeconds > 20) throw new TimeoutException(_statusText);
                    AsyncGPUReadback.WaitAllRequests();
                    if (cancel && operation.Current == null) _cancelSequence = true;
                    System.Threading.Thread.Yield();
                }
                Debug.Log("[StudioCheck] " + _statusText);
                if (!_statusText.StartsWith(cancel ? "Cancelled" : "Saved")) throw new InvalidOperationException(_statusText);
            }
            Drive(CapturePhotos(ShotMode.Single, 192, 128, dir));
            var png = new Texture2D(2, 2);
            Check(png.LoadImage(File.ReadAllBytes(Directory.GetFiles(dir, "*.png").Single())) && png.width == 192 && png.height == 128, "PNG dimensions");
            var pixel = png.GetPixel(96, 90);
            Check(pixel.r > 0.95f && Mathf.Abs(pixel.a - 0.5f) < 0.03f && png.GetPixel(96, 25).a < 0.01f, "half-alpha red, upright and isolated: " + pixel);
            Check(_photoFx.FocusPeaking && _mainCamera.backgroundColor == Color.blue && !blocker.GetComponent<Renderer>().forceRenderingOff, "restore capture state");
            blocker.SetActive(false);
            _transparentShot = false;
            Drive(CapturePhotos(ShotMode.Turntable, 128, 128, dir));
            var turn = Directory.GetFiles(Directory.GetDirectories(dir, "Turntable*").Single(), "*.png").OrderBy(p => p).ToArray();
            Check(turn.Length == 4 && !File.ReadAllBytes(turn[0]).SequenceEqual(File.ReadAllBytes(turn[3])), "turntable without duplicate last frame");
            png.LoadImage(File.ReadAllBytes(turn[0]));
            Check(png.GetPixel(0, 0).b > 0.98f && png.GetPixel(0, 0).g < 0.01f, "clean image with guide enabled");
            _cameraPath.AddNodeFromCurrent();
            cam.transform.position += Vector3.right * 4;
            _cameraPath.AddNodeFromCurrent();
            ApplyView(view);
            var original = cam.transform.position;
            Drive(CapturePhotos(ShotMode.Dolly, 128, 128, dir));
            var path = Directory.GetFiles(Directory.GetDirectories(dir, "Dolly*").Single(), "*.png").OrderBy(p => p).ToArray();
            Check(path.Length == 4 && File.ReadAllBytes(turn[0]).SequenceEqual(File.ReadAllBytes(path[0])) && !File.ReadAllBytes(path[0]).SequenceEqual(File.ReadAllBytes(path[3])), "dolly endpoints");
            Drive(CapturePhotos(ShotMode.Turntable, 128, 128, dir), true);
            Check(!_sequenceActive && !_savingPhoto && _orbitCam.enabled && !_globalTimestop && cam.transform.position == original && _statusText.StartsWith("Cancelled"), "restore after cancellation");
            foreach (var width in new[] { 3840, 7680 })
            {
                int height = width * 9 / 16;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                Drive(CapturePhotos(ShotMode.Single, width, height, dir));
                string output = Directory.GetFiles(dir, $"*_{width}x{height}.png").Single();
                Check(png.LoadImage(File.ReadAllBytes(output)) && png.width == width && png.height == height,
                    $"{width}×{height} render, write and decode in {timer.ElapsedMilliseconds} ms");
            }
            Directory.Delete(dir, true);
            Debug.Log("[StudioCheck] Complete");
        }
    }
}
#endif
