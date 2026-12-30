using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgaViewer.Core;
using UnityEngine;

namespace AgaViewer.Viewer
{
    public sealed partial class AgaViewerApp
    {
        private static readonly string[] FocusLabels = { "Manual", "Orbit", "Face" };

        private struct OrbitView
        {
            public Vector3 Target;
            public float Distance, Pitch, Yaw, Roll, Fov;
        }

        private OrbitView ReadView() => new OrbitView
        {
            Target = _orbitCam != null ? _orbitCam.Target : new Vector3(0f, 0.85f, 0f),
            Distance = _orbitCam != null ? _orbitCam.Distance : 2.6f,
            Pitch = _orbitCam != null ? _orbitCam.Pitch : 8f,
            Yaw = _orbitCam != null ? _orbitCam.Yaw : 180f,
            Roll = _orbitCam != null ? _orbitCam.Roll : 0f,
            Fov = _mainCamera != null ? _mainCamera.fieldOfView : _cameraFov
        };

        private void ApplyView(OrbitView view)
        {
            _orbitCam.Target = view.Target;
            _orbitCam.Distance = view.Distance;
            _orbitCam.Pitch = view.Pitch;
            _orbitCam.Yaw = view.Yaw;
            _orbitCam.Roll = view.Roll;
            _mainCamera.fieldOfView = _cameraFov = view.Fov;
            _orbitCam.ApplyTransform();
        }

        private ActressSlot _pinA, _pinB;

        private void DrawComparison()
        {
            if (!_slots.Contains(_pinA)) _pinA = null;
            if (!_slots.Contains(_pinB)) _pinB = null;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(_pinA == null ? "Pin A" : $"A: #{_pinA.Id}", _pinA == ActiveSlot ? _btnActiveStyle : _btnStyle))
                _pinA = ActiveSlot;
            if (GUILayout.Button(_pinB == null ? "Pin B" : $"B: #{_pinB.Id}", _pinB == ActiveSlot ? _btnActiveStyle : _btnStyle))
                _pinB = ActiveSlot;
            if (GUILayout.Button("Compare A / B", _btnStyle)) CompareCostumes();
            GUILayout.EndHorizontal();
        }

        private void CompareCostumes()
        {
            if (!CanReframe()) return;
            if (_pinA == null || _pinB == null || _pinA == _pinB || !_pinA.Visible || !_pinB.Visible ||
                _pinA.Assembler.CharacterRoot == null || _pinB.Assembler.CharacterRoot == null ||
                (ActiveSlot != _pinA && ActiveSlot != _pinB))
            {
                _statusText = "Pin two different visible actresses, then compare from A or B.";
                return;
            }
            ExitSolo();
            var next = ActiveSlot == _pinA ? _pinB : _pinA;
            var view = ReadView();
            var from = _assembler.CharacterRoot.transform;
            var to = next.Assembler.CharacterRoot.transform;
            float yaw = Mathf.DeltaAngle(from.eulerAngles.y, to.eulerAngles.y);
            view.Target = to.position + Quaternion.Euler(0, yaw, 0) * (view.Target - from.position);
            view.Yaw += yaw;
            SelectSlot(_slots.IndexOf(next));
            ApplyView(view);
            _statusText = $"Comparing {next.ShortLabel} · use Photo → Timestop to freeze both poses.";
        }

        private bool CanReframe()
        {
            if (!_isBusy && !_orbitCam.ExternalControl && !_orbitCam.FreeCamMode && !_orbitCam.VrActive) return true;
            _statusText = "Wait for loading to finish and switch to manual orbit first.";
            return false;
        }

        [Serializable]
        private sealed class Expression
        {
            public string name;
            public string[] shapes;
            public float[] weights;
        }

        [Serializable]
        private sealed class ExpressionLibrary
        {
            public List<Expression> items = new List<Expression>();
        }

        private static string ExpressionFile => Path.Combine(Application.persistentDataPath, "aga_expressions.json");
        private ExpressionLibrary _expressions;
        private string _expressionName = "";
        private AvatarAnimationPlayer _previewPlayer;
        private AvatarAssembler _previewAssembler;
        private SkinnedMeshRenderer _previewFace;
        private Dictionary<int, float> _previewStart, _previewEnd;
        private float _expressionStrength;
        private string _previewLabel;

        private void DrawExpressionLibrary(SkinnedMeshRenderer face)
        {
            if (_expressions == null)
            {
                try
                {
                    _expressions = File.Exists(ExpressionFile)
                        ? JsonUtility.FromJson<ExpressionLibrary>(File.ReadAllText(ExpressionFile)) : new ExpressionLibrary();
                    if (_expressions?.items == null) throw new InvalidDataException("Invalid expression library");
                    _expressions.items.RemoveAll(e => e?.shapes == null || e.weights == null || e.shapes.Length != e.weights.Length);
                }
                catch (Exception ex)
                {
                    GUILayout.Label("Cannot open expressions: " + ex.Message, _smallLabelStyle);
                    return;
                }
            }
            GUILayout.BeginHorizontal();
            _expressionName = GUILayout.TextField(_expressionName, 40);
            if (GUILayout.Button("Save expression", _btnStyle, GUILayout.Width(130)))
            {
                string label = _expressionName.Trim();
                if (label.Length == 0) _statusText = "Type a name for the expression.";
                else if (_expressions.items.Any(e => string.Equals(label, e.name, StringComparison.OrdinalIgnoreCase)))
                    _statusText = "That name is in use. Choose another name or delete the old expression.";
                else
                {
                    var indices = Enumerable.Range(0, face.sharedMesh.blendShapeCount).ToArray();
                    _expressions.items.Add(new Expression { name = label,
                        shapes = indices.Select(face.sharedMesh.GetBlendShapeName).ToArray(),
                        weights = indices.Select(face.GetBlendShapeWeight).ToArray() });
                    SaveExpressions();
                    _expressionName = "";
                }
            }
            GUILayout.EndHorizontal();
            for (int i = 0; _expressions != null && i < _expressions.items.Count; i++)
            {
                var expression = _expressions.items[i];
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Blend: " + expression.name, _btnStyle)) PreviewExpression(face, expression);
                bool delete = GUILayout.Button("Delete", _resetBtnStyle, GUILayout.Width(62));
                GUILayout.EndHorizontal();
                if (!delete) continue;
                _expressions.items.RemoveAt(i);
                SaveExpressions();
                break;
            }
        }

        private void SaveExpressions()
        {
            try
            {
                string tmp = ExpressionFile + ".tmp";
                File.WriteAllText(tmp, JsonUtility.ToJson(_expressions, true));
                if (File.Exists(ExpressionFile)) File.Replace(tmp, ExpressionFile, ExpressionFile + ".bak");
                else File.Move(tmp, ExpressionFile);
                _statusText = "Expression library saved.";
            }
            catch (Exception ex)
            {
                _expressions = null;
                _statusText = "Expression save failed: " + ex.Message;
            }
        }

        private void PreviewExpression(SkinnedMeshRenderer face, Expression expression)
        {
            _previewStart = new Dictionary<int, float>();
            _previewEnd = new Dictionary<int, float>();
            for (int i = 0; i < expression.shapes.Length; i++)
            {
                if (string.IsNullOrEmpty(expression.shapes[i])) continue;
                int index = face.sharedMesh.GetBlendShapeIndex(expression.shapes[i]);
                if (index < 0) continue;
                _previewStart[index] = face.GetBlendShapeWeight(index);
                _previewEnd[index] = Mathf.Clamp(expression.weights[i], 0, 100);
            }
            if (_previewEnd.Count == 0) { _statusText = "No matching face shapes."; return; }
            _previewPlayer = _animPlayer;
            _previewFace = face;
            _previewAssembler = _assembler;
            if (_previewAssembler.DisplayMode == AvatarDisplayMode.Battle && !_previewAssembler.UseBlendShapeFaceInBattle)
                _previewAssembler.SetFaceRigMode(true);
            _previewLabel = $"{expression.name} · {expression.shapes.Length - _previewEnd.Count} missing shapes";
            _expressionStrength = 1f;
            _previewPlayer.ExpressionPreview = _previewPlayer.BlendShapeOverrides.ToDictionary(p => p.Key, p => p.Value);
            BlendExpression();
        }

        private void BlendExpression()
        {
            foreach (var pair in _previewEnd)
                _previewPlayer.ExpressionPreview[pair.Key] = Mathf.Lerp(_previewStart[pair.Key], pair.Value, _expressionStrength);
        }

        private void DrawExpressionPreview()
        {
            GUILayout.Label(_previewLabel, _headerStyle);
            if (DrawSliderWithReset("Strength", ref _expressionStrength, 0f, 1f, 1f)) BlendExpression();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Apply", _btnActiveStyle)) FinishExpression(true);
            if (GUILayout.Button("Cancel", _btnStyle)) FinishExpression(false);
            GUILayout.EndHorizontal();
        }

        private void FinishExpression(bool apply)
        {
            if (_previewPlayer != null && _previewPlayer.ExpressionPreview != null)
            {
                foreach (var pair in _previewStart)
                {
                    if (apply) _previewPlayer.SetBlendShapeOverride(pair.Key, _previewPlayer.ExpressionPreview[pair.Key]);
                    else if (_previewFace != null) _previewFace.SetBlendShapeWeight(pair.Key, pair.Value);
                }
                _previewPlayer.ExpressionPreview = null;
                if (apply)
                {
                    _previewAssembler.UseBlendShapeFaceInBattle = true;
                    MarkSceneDirty();
                }
                else if (_previewAssembler.DisplayMode == AvatarDisplayMode.Battle && !_previewAssembler.UseBlendShapeFaceInBattle)
                    _previewAssembler.SetFaceRigMode(false);
            }
            _previewPlayer = null;
            _previewAssembler = null;
            _previewFace = null;
        }

        private IReadOnlyList<GameObject> _soloRoots;
        private PartCategory _soloCategory;
        private int _soloAccessory;
        private OrbitView _beforeSolo;
        private readonly List<Renderer> _soloHidden = new List<Renderer>();

        private bool SoloStillValid() => ActiveSlot?.Visible == true &&
            ReferenceEquals(_soloRoots, _assembler?.GetPartRoots(_soloCategory, _soloAccessory)) &&
            _soloRoots.Any(root => root != null && root.activeInHierarchy);

        private void ExitSolo()
        {
            if (_soloRoots == null) return;
            foreach (var renderer in _soloHidden)
                if (renderer != null) renderer.forceRenderingOff = false;
            _soloHidden.Clear();
            _soloRoots = null;
            if (_orbitCam != null && _mainCamera != null && !_orbitCam.ExternalControl && !_orbitCam.VrActive && !_orbitCam.FreeCamMode)
                ApplyView(_beforeSolo);
        }

        private void DrawInspectionControls(PartCategory category)
        {
            var roots = _assembler.GetPartRoots(category, _activeAccessorySlot);
            if (roots == null && _soloRoots == null) return;
            GUILayout.BeginHorizontal();
            GUILayout.Label(GetActiveSlotId(category) ?? "Inspect", _smallLabelStyle);
            if (roots != null && GUILayout.Button("Frame", _btnStyle, GUILayout.Width(58))) InspectPart(category, roots, false);
            if (_soloRoots != null)
            {
                if (GUILayout.Button("Exit Solo", _btnActiveStyle, GUILayout.Width(80))) ExitSolo();
            }
            else if (roots != null && GUILayout.Button("Solo", _btnStyle, GUILayout.Width(58))) InspectPart(category, roots, true);
            GUILayout.EndHorizontal();
        }

        private void InspectPart(PartCategory category, IReadOnlyList<GameObject> roots, bool solo)
        {
            if (!CanReframe()) return;
            ExitSolo();
            var selected = new HashSet<Renderer>();
            Bounds bounds = default;
            bool found = false;
            foreach (var root in roots)
            {
                if (root == null) continue;
                foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                {
                    selected.Add(r);
                    if (!r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff ||
                        !(r is MeshRenderer || r is SkinnedMeshRenderer)) continue;
                    if (found) bounds.Encapsulate(r.bounds);
                    else { bounds = r.bounds; found = true; }
                }
            }
            if (!found) { _statusText = "Part hidden. Check Battle mode and weapon visibility."; return; }
            var view = ReadView();
            if (solo)
            {
                _beforeSolo = view;
                _soloRoots = roots;
                _soloCategory = category;
                _soloAccessory = _activeAccessorySlot;
                // Keep all bones, animators and clip-dependent renderer settings live.
                foreach (var slot in _slots)
                {
                    var root = slot.Assembler?.CharacterRoot;
                    if (root == null) continue;
                    foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                    {
                        if (selected.Contains(r) || r.forceRenderingOff) continue;
                        r.forceRenderingOff = true;
                        _soloHidden.Add(r);
                    }
                }
            }
            float halfAngle = Mathf.Atan(Mathf.Tan(view.Fov * Mathf.Deg2Rad * 0.5f) * Mathf.Min(1f, _mainCamera.aspect));
            view.Target = bounds.center;
            view.Distance = Mathf.Clamp(1.1f * bounds.extents.magnitude / Mathf.Sin(halfAngle), _orbitCam.MinDistance, _orbitCam.MaxDistance);
            ApplyView(view);
            _statusText = solo ? "Solo: press Esc to restore the scene." : $"Framed {category}";
        }
    }
}
