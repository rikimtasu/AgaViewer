using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEngine;

namespace AgaViewer.Viewer
{
    public sealed partial class AgaViewerApp
    {
        private enum ShotMode { Single, Turntable, Dolly }
        private int _sequenceCount = 36;
        private bool _savingPhoto, _sequenceActive, _cancelSequence;

        private void DrawCaptureControls(int width, int height)
        {
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && !_savingPhoto && !_isBusy && !_orbitCam.VrActive;
            if (GUILayout.Button(_savingPhoto ? "Saving PNG…" : $"Take Clean Photo ({width}×{height} PNG, No UI)", _btnActiveStyle, GUILayout.Height(28)))
                StartCoroutine(CapturePhotos(ShotMode.Single, width, height));
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{_sequenceCount} views", _smallLabelStyle, GUILayout.Width(72));
            _sequenceCount = Mathf.RoundToInt(GUILayout.HorizontalSlider(_sequenceCount, 2, 180));
            if (GUILayout.Button("Turntable", _btnStyle, GUILayout.Width(90)))
                StartCoroutine(CapturePhotos(ShotMode.Turntable, width, height));
            GUI.enabled &= _cameraPath != null && _cameraPath.Nodes.Count >= 2;
            if (GUILayout.Button("Dolly PNGs", _btnStyle, GUILayout.Width(96)))
                StartCoroutine(CapturePhotos(ShotMode.Dolly, width, height));
            GUILayout.EndHorizontal();
            GUI.enabled = enabled;
            GUILayout.Label("Sequences freeze the pose. Dolly needs 2+ camera nodes. Esc cancels.", _smallLabelStyle);
        }

        private IEnumerator CapturePhotos(ShotMode mode, int width, int height, string outputDirectory = null)
        {
            if (_savingPhoto || _isBusy || _orbitCam.VrActive) yield break;
            bool sequence = mode != ShotMode.Single;
            if (sequence && !CanReframe()) yield break;
            var subject = _transparentShot ? _assembler?.CharacterRoot : null;
            if (_transparentShot && (subject == null || !subject.activeInHierarchy))
            {
                _statusText = "Select a visible actress for a transparent photo.";
                yield break;
            }
            bool transparent = _transparentShot;
            int count = sequence ? _sequenceCount : 1;
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            string dir = outputDirectory ?? Path.Combine(Application.dataPath, "..", "Screenshots");
            if (sequence) dir = Path.Combine(dir, $"{mode}_{stamp}");
            _savingPhoto = true;
            _cancelSequence = false;
            var disabled = new List<Behaviour>();
            void Freeze(Behaviour component)
            {
                if (component == null || !component.enabled) return;
                disabled.Add(component);
                component.enabled = false;
            }
            bool wasStopped = _globalTimestop;
            var view = ReadView();
            var camera = _mainCamera.transform;
            var origin = new Pose(camera.position, camera.rotation);
            try
            {
                if (sequence)
                {
                    _sequenceActive = true;
                    _globalTimestop = true;
                    ApplyGlobalTimeControl();
                    Freeze(_orbitCam);
                    foreach (var slot in _slots) { Freeze(slot.AnimPlayer); Freeze(slot.LookAt); }
                }
                for (int i = 0; i < count; i++)
                {
                    _statusText = $"Saving {mode} · {i+1}/{count} · {width}×{height}";
                    yield return new WaitForEndOfFrame();
                    if (_cancelSequence) { _statusText = $"Cancelled. Kept {i} PNGs in {dir}"; yield break; }
                    if (mode == ShotMode.Turntable)
                    {
                        var rotation = Quaternion.AngleAxis(360f * i / count, Vector3.up);
                        camera.SetPositionAndRotation(view.Target + rotation * (origin.position - view.Target), rotation * origin.rotation);
                    }
                    else if (mode == ShotMode.Dolly) _cameraPath.EvaluateAt(i / (count - 1f));

                    Task write = null;
                    string file = null;
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        file = Path.Combine(dir, sequence ? $"frame_{i:D4}.png" : $"aga_photo_{stamp}_{width}x{height}.png");
                        try
                        {
                            if (transparent && subject == null) throw new InvalidOperationException("Actress removed.");
                            write = _supersampler.CaptureHighResPng(file, width, height, transparent ? subject.transform : null);
                            break;
                        }
                        catch (PhotoCapture.AllocationFailure) when (i == 0 && attempt == 0 && width >= 128 && height >= 128)
                        {
                            width /= 2;
                            height /= 2;
                        }
                        catch (Exception ex) { _statusText = "Capture failed: " + ex.Message; break; }
                    }
                    if (write == null) yield break;
                    while (!write.IsCompleted) yield return null;
                    if (write.IsFaulted || write.IsCanceled)
                    {
                        _statusText = "Save failed: " + (write.Exception?.GetBaseException().Message ?? "cancelled");
                        yield break;
                    }
                    if (i == count - 1) _statusText = $"Saved {count} PNG(s) at {width}×{height}: " + (sequence ? dir : file);
                }
            }
            finally
            {
                _savingPhoto = _sequenceActive = false;
                if (sequence)
                {
                    _globalTimestop = wasStopped;
                    ApplyGlobalTimeControl();
                    foreach (var behaviour in disabled) if (behaviour != null) behaviour.enabled = true;
                    if (_orbitCam != null) _orbitCam.Roll = view.Roll;
                    if (_mainCamera != null) _mainCamera.fieldOfView = view.Fov;
                    if (camera != null) camera.SetPositionAndRotation(origin.position, origin.rotation);
                }
            }
        }
    }
}
