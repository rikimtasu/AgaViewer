using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgaViewer.Core;
using UnityEngine;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Main runtime controller and UmaViewer + AGA PhotoStudio-inspired interactive UI.
    /// Supports up to 6 simultaneous actresses in one scene (independent outfits, animations,
    /// facial presets, look-at camera, and placement), zero-lag cached lists, official in-game
    /// lighting presets, 3D stage/sky backgrounds, Photo Mode post-FX, and per-option resets.
    /// </summary>
    public sealed class AgaViewerApp : MonoBehaviour
    {
        private const int MaxActresses = 6;

        private enum DrawerTab
        {
            Parts,
            Animations,
            Face,
            Scene,
            Photo
        }

        private sealed class ActressSlot
        {
            public int Id;
            public GameObject ControllerHost;
            public AvatarAssembler Assembler;
            public AvatarAnimationPlayer AnimPlayer;
            public ActressLookAt LookAt;
            public Vector3 Position;
            public Vector3 DefaultPosition;
            public float Yaw;
            public float DefaultYaw;
            public bool Visible = true;
            public bool LookAtEnabled;
            public float LookAtWeight = 0.68f;
            public int ActiveFacePresetIdx;
            public int AssignedSpotIndex = -1;

            public string ShortLabel
            {
                get
                {
                    var body = Assembler?.CurrentBody;
                    if (body == null) return $"#{Id}";
                    string nm = !string.IsNullOrEmpty(body.actressName) ? body.actressName : body.partId;
                    if (nm.Length > 7) nm = nm.Substring(0, 7);
                    return $"#{Id} {nm}";
                }
            }

            public void ApplyTransform()
            {
                if (Assembler?.CharacterRoot == null) return;
                Assembler.CharacterRoot.transform.position = Position;
                Assembler.CharacterRoot.transform.rotation = Quaternion.Euler(0f, Yaw, 0f);
                if (Assembler.CharacterRoot.activeSelf != Visible)
                    Assembler.CharacterRoot.SetActive(Visible);
            }

            public void SyncLookAt()
            {
                if (LookAt != null)
                {
                    LookAt.Enabled = LookAtEnabled;
                    LookAt.Weight = LookAtWeight;
                }
            }

            public void DestroySlot()
            {
                AnimPlayer?.Stop();
                Assembler?.ClearAll();
                if (ControllerHost != null)
                    UnityEngine.Object.Destroy(ControllerHost);
            }
        }

        private sealed class CachedClipEntry
        {
            public string BundleFile;
            public string AssetPath;
            public ClipLabelInfo Info;
            public string SearchKey;
        }

        private sealed class CachedClipPack
        {
            public string BundleFile;
            public string PackHeader;
            public string GroupName;
            public bool IsSingle;
            public List<CachedClipEntry> Clips = new List<CachedClipEntry>();
            public List<CachedClipEntry> VisibleClips = new List<CachedClipEntry>();
        }

        private struct FaceExpressionPreset
        {
            public string Label;
            public float CheekBlush;
            public (string shape, float weight)[] Shapes;
        }

        private struct InGameLightPreset
        {
            public string Label;
            public Color AmbientColor;
            public float RimScale;
            public float FillLight;
        }

        private struct PhotoFxPreset
        {
            public string Label;
            public float Brightness;
            public float Contrast;
            public float Saturation;
            public float Vignette;
            public Color Tint;
        }

        private static readonly FaceExpressionPreset[] FacePresets =
        {
            new FaceExpressionPreset { Label = "Neutral", CheekBlush = 0f, Shapes = Array.Empty<(string, float)>() },
            new FaceExpressionPreset { Label = "Smile", CheekBlush = 0.15f, Shapes = new[] { ("brow_joy", 35f), ("mouth_smile", 85f) } },
            new FaceExpressionPreset { Label = "Happy", CheekBlush = 0.30f, Shapes = new[] { ("brow_joy", 80f), ("eyes_joy", 100f), ("mouth_joy", 90f) } },
            new FaceExpressionPreset { Label = "Shy / Blush", CheekBlush = 0.75f, Shapes = new[] { ("brow_sad", 45f), ("eyes_left", 40f), ("mouth_smile", 35f) } },
            new FaceExpressionPreset { Label = "Embarrassed", CheekBlush = 0.85f, Shapes = new[] { ("brow_sad", 70f), ("eyes_wobbly", 100f), ("mouth_paku1", 45f) } },
            new FaceExpressionPreset { Label = "Angry", CheekBlush = 0f, Shapes = new[] { ("brow_angry", 100f), ("mouth_sad", 65f) } },
            new FaceExpressionPreset { Label = "Battle Shout", CheekBlush = 0f, Shapes = new[] { ("brow_angry", 90f), ("eyes_surprised", 35f), ("mouth_paku2", 95f) } },
            new FaceExpressionPreset { Label = "Sad", CheekBlush = 0f, Shapes = new[] { ("brow_sad", 100f), ("eyes_down", 45f), ("mouth_sad", 85f) } },
            new FaceExpressionPreset { Label = "Surprised", CheekBlush = 0.10f, Shapes = new[] { ("brow_huh", 75f), ("eyes_surprised", 100f), ("mouth_surprised", 90f) } },
            new FaceExpressionPreset { Label = "Huh?", CheekBlush = 0f, Shapes = new[] { ("brow_huh", 95f), ("eyes_huh", 90f), ("mouth_paku1", 30f) } },
            new FaceExpressionPreset { Label = "Closed Eyes", CheekBlush = 0.10f, Shapes = new[] { ("brow_joy", 25f), ("eyes_pati", 100f), ("mouth_smile", 40f) } },
            new FaceExpressionPreset { Label = "Pout", CheekBlush = 0.35f, Shapes = new[] { ("brow_angry", 50f), ("eyes_right", 75f), ("mouth_sad", 50f) } }
        };

        // Official 9 presets ported directly from assets/avatarambientcolor.json.bytes
        private static readonly InGameLightPreset[] LightPresets =
        {
            new InGameLightPreset { Label = "Default",          AmbientColor = new Color(1.000f, 1.000f, 1.000f, 1f), RimScale = 1.0f, FillLight = 0.00f },
            new InGameLightPreset { Label = "昼間 Day",          AmbientColor = new Color(1.000f, 0.980f, 1.000f, 1f), RimScale = 1.0f, FillLight = 0.00f },
            new InGameLightPreset { Label = "室内 Indoor",       AmbientColor = new Color(0.988f, 0.988f, 1.000f, 1f), RimScale = 0.9f, FillLight = 0.00f },
            new InGameLightPreset { Label = "夕焼け Sunset",     AmbientColor = new Color(1.000f, 0.910f, 0.757f, 1f), RimScale = 1.2f, FillLight = 0.02f },
            new InGameLightPreset { Label = "雪空 Snowy",        AmbientColor = new Color(0.886f, 0.925f, 1.000f, 1f), RimScale = 1.1f, FillLight = 0.02f },
            new InGameLightPreset { Label = "曇り空 Cloudy",     AmbientColor = new Color(0.784f, 0.824f, 0.776f, 1f), RimScale = 0.8f, FillLight = 0.00f },
            new InGameLightPreset { Label = "夜 Night",          AmbientColor = new Color(0.745f, 0.745f, 0.729f, 1f), RimScale = 1.2f, FillLight = 0.00f },
            new InGameLightPreset { Label = "闇 Dark",           AmbientColor = new Color(0.557f, 0.537f, 0.561f, 1f), RimScale = 1.4f, FillLight = 0.00f },
            new InGameLightPreset { Label = "シルエット",        AmbientColor = new Color(0.000f, 0.000f, 0.000f, 1f), RimScale = 1.6f, FillLight = 0.00f }
        };

        // BattleSnapMode.PostFx-inspired Photo Mode color grading presets
        private static readonly PhotoFxPreset[] FxPresets =
        {
            new PhotoFxPreset { Label = "Default",     Brightness = 1.00f, Contrast = 1.00f, Saturation = 1.00f, Vignette = 0.00f, Tint = Color.white },
            new PhotoFxPreset { Label = "Vivid Anime", Brightness = 1.04f, Contrast = 1.10f, Saturation = 1.20f, Vignette = 0.15f, Tint = Color.white },
            new PhotoFxPreset { Label = "Warm Photo",  Brightness = 1.03f, Contrast = 1.05f, Saturation = 1.08f, Vignette = 0.25f, Tint = new Color(1.04f, 0.97f, 0.90f, 1f) },
            new PhotoFxPreset { Label = "Cool Sci-Fi", Brightness = 1.00f, Contrast = 1.12f, Saturation = 0.95f, Vignette = 0.30f, Tint = new Color(0.92f, 0.97f, 1.06f, 1f) },
            new PhotoFxPreset { Label = "Soft Pastel", Brightness = 1.08f, Contrast = 0.90f, Saturation = 0.90f, Vignette = 0.10f, Tint = new Color(1.02f, 1.00f, 1.02f, 1f) },
            new PhotoFxPreset { Label = "Monochrome",  Brightness = 1.02f, Contrast = 1.15f, Saturation = 0.00f, Vignette = 0.35f, Tint = Color.white }
        };

        private AssetBundleManager _bundles;
        private AgaCatalog _catalog;
        private StageBackgroundLoader _stageLoader;
        private OrbitCameraController _orbitCam;
        private PhotoPostFx _photoFx;
        private Light _mainLight;
        private Camera _mainCamera;
        private GameObject _floorObj;

        // Multi-Actress Scene Slots
        private readonly List<ActressSlot> _slots = new List<ActressSlot>();
        private int _activeSlotIdx;
        private int _nextSlotId = 1;

        private ActressSlot ActiveSlot => (_activeSlotIdx >= 0 && _activeSlotIdx < _slots.Count) ? _slots[_activeSlotIdx] : null;
        private AvatarAssembler _assembler => ActiveSlot?.Assembler;
        private AvatarAnimationPlayer _animPlayer => ActiveSlot?.AnimPlayer;

        private string _statusText = "Initializing...";
        private float _initProgress;
        private bool _isReady;
        private bool _isBusy;
        private bool _hidingForScreenshot;

        // UI state
        private bool _showUI = true;
        private DrawerTab _activeTab = DrawerTab.Parts;
        private PartCategory _selectedCategory = PartCategory.Body;
        private string _partSearch = string.Empty;
        private string _clipSearch = string.Empty;
        private int _clipFilterMode; // 0 = All, 1 = Home, 2 = Hangar, 3 = Battle, 4 = Skills/SP
        private bool _hideGearSubClips = true;
        private bool _autoPairFaceHair = true;
        private int _expandedClipPackIdx = -1;

        private readonly List<IndexedPart> _filteredParts = new List<IndexedPart>();
        private int _totalCategoryParts;
        private bool _partsDirty = true;

        private readonly List<CachedClipPack> _allClipPacks = new List<CachedClipPack>();
        private readonly List<CachedClipPack> _filteredClipPacks = new List<CachedClipPack>();
        private bool _clipsDirty = true;

        private string _stageSearch = string.Empty;
        private int _stageFilterMode; // 0 = All, 1 = Home, 2 = Hangar, 3 = Battle, 4 = Sky/Other
        private Vector2 _stageListScroll;

        private Vector2 _partsScroll;
        private Vector2 _clipsScroll;
        private Vector2 _faceScroll;
        private Vector2 _sceneScroll;
        private Vector2 _photoScroll;

        // Lighting & Photo state
        private int _lightPresetIdx;
        private int _fxPresetIdx;
        private Color _agaAmbientColor = Color.white;
        private float _agaFillLight;
        private float _agaRimScale = 1f;
        private float _toonBrightness = 1f;
        private float _outlineScale = 1f;
        private float _cheekBlush;
        private bool _forceOpaqueGear = true;
        private float _lightYaw = 155f;
        private float _lightPitch = 38f;
        private float _lightIntensity = 1.15f;
        private float _sceneAmbient = 0.80f;
        private float _cameraFov = 35f;
        private int _bgPreset;

        // IMGUI styling + CJK OS font
        private Font _cjkFont;
        private GUIStyle _panelStyle;
        private GUIStyle _headerStyle;
        private GUIStyle _btnStyle;
        private GUIStyle _btnActiveStyle;
        private GUIStyle _resetBtnStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _smallLabelStyle;
        private Texture2D _panelBgTex;
        private Texture2D _btnBgTex;
        private Texture2D _btnActiveBgTex;
        private bool _stylesBuilt;

        private Rect _drawerRect;
        private Rect _timelineRect;

        private static readonly PartCategory[] BrowsableCategories =
        {
            PartCategory.Body,
            PartCategory.Face,
            PartCategory.Hair,
            PartCategory.TopGear,
            PartCategory.BottomGear,
            PartCategory.ShotWeapon,
            PartCategory.MeleeWeapon,
            PartCategory.Accessory
        };

        private static readonly string[] CategoryLabels =
        {
            "Body", "Face", "Hair", "Top Gear", "Btm Gear", "Shot Wep", "Melee", "Acc"
        };

        private static readonly Color[] BgPresets =
        {
            new Color(0.11f, 0.12f, 0.15f, 1f),
            new Color(0.28f, 0.30f, 0.34f, 1f),
            new Color(0.86f, 0.88f, 0.91f, 1f),
            new Color(0.00f, 0.70f, 0.25f, 1f)
        };

        private void Awake()
        {
            Application.runInBackground = true;
            SetupSceneRig();
        }

        private void Start()
        {
            StartCoroutine(InitializeRoutine(forceReindex: false));
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.Tab))
                _showUI = !_showUI;
        }

        private void SetupSceneRig()
        {
            _mainCamera = Camera.main;
            if (_mainCamera == null)
            {
                var camGo = new GameObject("Main Camera");
                camGo.tag = "MainCamera";
                _mainCamera = camGo.AddComponent<Camera>();
            }
            _mainCamera.clearFlags = CameraClearFlags.SolidColor;
            _mainCamera.backgroundColor = BgPresets[0];
            _mainCamera.nearClipPlane = 0.05f;
            _mainCamera.farClipPlane = 2000f;
            _mainCamera.fieldOfView = _cameraFov;

            _orbitCam = _mainCamera.GetComponent<OrbitCameraController>();
            if (_orbitCam == null)
                _orbitCam = _mainCamera.gameObject.AddComponent<OrbitCameraController>();
            _orbitCam.IsPointerOverUI = IsPointerOverDrawerOrBar;
            _orbitCam.FocusFullBody();

            _photoFx = _mainCamera.GetComponent<PhotoPostFx>();
            if (_photoFx == null)
                _photoFx = _mainCamera.gameObject.AddComponent<PhotoPostFx>();

            _mainLight = FindObjectOfType<Light>();
            if (_mainLight == null)
            {
                var lightGo = new GameObject("Directional Light");
                _mainLight = lightGo.AddComponent<Light>();
                _mainLight.type = LightType.Directional;
            }
            ApplyLighting();

            if (_floorObj == null)
            {
                _floorObj = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                _floorObj.name = "StudioFloor";
                _floorObj.transform.position = new Vector3(0f, -0.01f, 0f);
                _floorObj.transform.localScale = new Vector3(5.5f, 0.01f, 5.5f);
                var col = _floorObj.GetComponent<Collider>();
                if (col != null) Destroy(col);
                var rend = _floorObj.GetComponent<Renderer>();
                if (rend != null)
                {
                    var mat = new Material(Shader.Find("Standard"));
                    mat.color = new Color(0.18f, 0.20f, 0.24f, 1f);
                    mat.SetFloat("_Glossiness", 0.2f);
                    rend.sharedMaterial = mat;
                }
            }
        }

        private IEnumerator InitializeRoutine(bool forceReindex)
        {
            _isReady = false;
            _isBusy = true;
            _initProgress = 0f;

            string assetPath = AliceGearLocator.FindAssetPath();
            if (string.IsNullOrEmpty(assetPath))
            {
                _statusText = "Could not locate Alice Gear Aegis asset folder (AppData\\LocalLow\\COLOPL, Inc_\\アリス・ギア・アイギス).";
                _isBusy = false;
                yield break;
            }

            if (forceReindex)
                AgaCatalog.ClearDiskCache();

            ClearAllSlots();
            _stageLoader?.UnloadAll();
            _bundles?.Dispose();

            _bundles = new AssetBundleManager(assetPath);
            yield return _bundles.LoadShadersAsync(msg => _statusText = msg);

            _catalog = new AgaCatalog();
            yield return _catalog.BuildAsync(_bundles, (msg, prog) =>
            {
                _statusText = msg;
                _initProgress = prog;
            });

            BuildClipLabelCache();
            _partsDirty = true;
            _clipsDirty = true;

            _stageLoader = new StageBackgroundLoader(_bundles);
            _isReady = true;
            _isBusy = false;

            // Spawn initial Actress #1
            if (_catalog.PartsByCategory.TryGetValue(PartCategory.Body, out var bodies) && bodies.Count > 0)
            {
                StartCoroutine(AddActressSlotTask(bodies[0]));
            }
        }

        private ActressSlot CreateEmptySlot()
        {
            int id = _nextSlotId++;
            var host = new GameObject($"ActressSlot_{id}");
            host.transform.SetParent(transform, false);
            var player = host.AddComponent<AvatarAnimationPlayer>();
            var assembler = new AvatarAssembler(_bundles, _catalog);

            var slot = new ActressSlot
            {
                Id = id,
                ControllerHost = host,
                Assembler = assembler,
                AnimPlayer = player
            };

            assembler.OnAvatarChanged += () =>
            {
                slot.AnimPlayer.BindFaceRenderer(assembler.FaceRenderer);
                if (assembler.CharacterRoot != null)
                {
                    slot.ApplyTransform();
                    slot.LookAt = assembler.CharacterRoot.GetComponent<ActressLookAt>();
                    if (slot.LookAt == null)
                        slot.LookAt = assembler.CharacterRoot.AddComponent<ActressLookAt>();
                    slot.LookAt.Bind(assembler.CharacterRoot.transform);
                    slot.SyncLookAt();

                    if (slot == ActiveSlot)
                        _orbitCam.CharacterAnchor = assembler.CharacterRoot.transform;
                }
            };

            _slots.Add(slot);
            return slot;
        }

        private void ClearAllSlots()
        {
            foreach (var s in _slots)
                s.DestroySlot();
            _slots.Clear();
            _activeSlotIdx = 0;
            _nextSlotId = 1;
            if (_orbitCam != null)
                _orbitCam.CharacterAnchor = null;
        }

        private void SelectSlot(int index, bool focusCamera = false)
        {
            if (index < 0 || index >= _slots.Count) return;
            _activeSlotIdx = index;
            var slot = ActiveSlot;
            if (slot?.Assembler?.CharacterRoot != null)
            {
                _orbitCam.CharacterAnchor = slot.Assembler.CharacterRoot.transform;
                if (focusCamera)
                    _orbitCam.FocusFullBody();
            }
        }

        private IEnumerator AddActressSlotTask(IndexedPart preferredBody = null)
        {
            if (_isBusy || _slots.Count >= MaxActresses) yield break;
            _isBusy = true;

            IndexedPart body = preferredBody ?? PickDistinctDefaultBody();
            var slot = CreateEmptySlot();
            _activeSlotIdx = _slots.Count - 1;

            // Place cleanly: next Home Stage spot if loaded, otherwise neat squad spacing
            AssignInitialPlacementForNewSlot(slot, _slots.Count - 1);

            if (body != null)
            {
                yield return slot.Assembler.LoadBodyAsync(body, _autoPairFaceHair, msg => _statusText = msg);
                slot.ApplyTransform();
                if (slot.Assembler.CharacterRoot != null)
                    _orbitCam.CharacterAnchor = slot.Assembler.CharacterRoot.transform;
            }

            if (_slots.Count > 1 && (_stageLoader == null || _stageLoader.SpawnSpots.Count == 0))
            {
                FocusCameraOnGroup();
            }
            else if (_slots.Count == 1)
            {
                _orbitCam.FocusFullBody();
            }

            _isBusy = false;
        }

        private void AssignInitialPlacementForNewSlot(ActressSlot slot, int slotIndex)
        {
            if (_stageLoader != null && _stageLoader.SpawnSpots.Count > 0)
            {
                int spotIdx = slotIndex % _stageLoader.SpawnSpots.Count;
                if (_stageLoader.TryGetSpotPose(spotIdx, out Vector3 pos, out Quaternion rot, out _))
                {
                    slot.AssignedSpotIndex = spotIdx;
                    slot.DefaultPosition = pos;
                    slot.DefaultYaw = rot.eulerAngles.y;
                    slot.Position = pos;
                    slot.Yaw = rot.eulerAngles.y;
                    return;
                }
            }

            // Staggered studio spacing: #1 at center, #2 right, #3 left, #4 far-right, #5 far-left, #6 back-center
            Vector3[] studioOffsets =
            {
                new Vector3(0.00f, 0f,  0.00f),
                new Vector3(0.85f, 0f, -0.20f),
                new Vector3(-0.85f, 0f, -0.20f),
                new Vector3(1.65f, 0f, -0.45f),
                new Vector3(-1.65f, 0f, -0.45f),
                new Vector3(0.00f, 0f, -0.80f)
            };

            Vector3 p = studioOffsets[slotIndex % studioOffsets.Length];
            slot.DefaultPosition = p;
            slot.DefaultYaw = 0f;
            slot.Position = p;
            slot.Yaw = 0f;
        }

        private IndexedPart PickDistinctDefaultBody()
        {
            if (!_catalog.PartsByCategory.TryGetValue(PartCategory.Body, out var bodies) || bodies.Count == 0)
                return null;

            var usedActresses = new HashSet<string>(
                _slots.Select(s => s.Assembler?.CurrentBody?.actressId).Where(id => !string.IsNullOrEmpty(id)),
                StringComparer.OrdinalIgnoreCase);

            foreach (var b in bodies)
            {
                if (!b.isOptionalPart && !string.IsNullOrEmpty(b.actressId) && !usedActresses.Contains(b.actressId))
                    return b;
            }
            return bodies[_slots.Count % bodies.Count];
        }

        private void RemoveActiveSlot()
        {
            if (_slots.Count <= 1 || ActiveSlot == null) return;
            ActiveSlot.DestroySlot();
            _slots.RemoveAt(_activeSlotIdx);
            _activeSlotIdx = Mathf.Clamp(_activeSlotIdx, 0, _slots.Count - 1);
            SelectSlot(_activeSlotIdx, focusCamera: false);
            _statusText = $"Active: {ActiveSlot?.ShortLabel} ({_slots.Count} in scene)";
        }

        private void ApplyGroupFormation(int mode)
        {
            // 0 = Line, 1 = V-Formation, 2 = Semi-Circle
            int n = _slots.Count;
            if (n == 0) return;

            for (int i = 0; i < n; i++)
            {
                float centered = i - (n - 1) * 0.5f;
                Vector3 pos;
                float yaw = 0f;

                if (mode == 0)
                {
                    pos = new Vector3(centered * 0.85f, 0f, 0f);
                }
                else if (mode == 1)
                {
                    pos = new Vector3(centered * 0.85f, 0f, -Mathf.Abs(centered) * 0.35f);
                    yaw = -centered * 8f;
                }
                else
                {
                    float angle = centered * 24f;
                    float rad = angle * Mathf.Deg2Rad;
                    float radius = Mathf.Max(1.4f, n * 0.42f);
                    pos = new Vector3(Mathf.Sin(rad) * radius, 0f, (Mathf.Cos(rad) - 1f) * radius);
                    yaw = -angle;
                }

                _slots[i].DefaultPosition = pos;
                _slots[i].DefaultYaw = yaw;
                _slots[i].Position = pos;
                _slots[i].Yaw = yaw;
                _slots[i].ApplyTransform();
            }

            FocusCameraOnGroup();
        }

        private void FocusCameraOnGroup()
        {
            if (_slots.Count == 0) return;
            if (_slots.Count == 1)
            {
                _orbitCam.FocusFullBody();
                return;
            }

            Vector3 min = _slots[0].Position;
            Vector3 max = _slots[0].Position;
            for (int i = 1; i < _slots.Count; i++)
            {
                min = Vector3.Min(min, _slots[i].Position);
                max = Vector3.Max(max, _slots[i].Position);
            }
            Vector3 center = (min + max) * 0.5f;
            float span = Vector3.Distance(min, max) * 0.5f;
            _orbitCam.FocusGroup(center, span);
        }

        private void BuildClipLabelCache()
        {
            _allClipPacks.Clear();
            if (_catalog == null) return;

            foreach (var cb in _catalog.ClipBundles)
            {
                if (cb.clipPaths == null || cb.clipPaths.Length == 0)
                    continue;

                var pack = new CachedClipPack
                {
                    BundleFile = cb.bundleFile,
                    GroupName = cb.groupName,
                    PackHeader = AnimationLabeler.DescribeBundleGroup(cb.groupName, cb.clipPaths),
                    IsSingle = cb.clipPaths.Length == 1
                };

                for (int i = 0; i < cb.clipPaths.Length; i++)
                {
                    string cp = cb.clipPaths[i];
                    ClipLabelInfo info = AnimationLabeler.Describe(cp);
                    pack.Clips.Add(new CachedClipEntry
                    {
                        BundleFile = cb.bundleFile,
                        AssetPath = cp,
                        Info = info,
                        SearchKey = info.DisplayLabel + " " + cb.groupName
                    });
                }

                _allClipPacks.Add(pack);
            }
        }

        private void RebuildFilteredParts()
        {
            _filteredParts.Clear();
            _totalCategoryParts = 0;
            if (_catalog == null || !_catalog.PartsByCategory.TryGetValue(_selectedCategory, out var list))
            {
                _partsDirty = false;
                return;
            }

            bool hasSearch = !string.IsNullOrEmpty(_partSearch);
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p.isOptionalPart) continue;
                _totalCategoryParts++;
                if (!hasSearch ||
                    p.displayName.IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    p.partId.IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _filteredParts.Add(p);
                }
            }
            _partsDirty = false;
        }

        private void RebuildFilteredClips()
        {
            _filteredClipPacks.Clear();
            bool hasSearch = !string.IsNullOrEmpty(_clipSearch);

            for (int i = 0; i < _allClipPacks.Count; i++)
            {
                var pack = _allClipPacks[i];
                pack.VisibleClips.Clear();

                for (int c = 0; c < pack.Clips.Count; c++)
                {
                    var entry = pack.Clips[c];
                    if (_hideGearSubClips && entry.Info.IsGearSubClip) continue;
                    if (!MatchesAnimFilter(entry.Info.Category)) continue;
                    if (hasSearch && entry.SearchKey.IndexOf(_clipSearch, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    pack.VisibleClips.Add(entry);
                }

                if (pack.VisibleClips.Count > 0)
                    _filteredClipPacks.Add(pack);
            }

            _expandedClipPackIdx = -1;
            _clipsDirty = false;
        }

        private IEnumerator LoadBodyTask(IndexedPart body)
        {
            var slot = ActiveSlot;
            if (_isBusy || slot == null) yield break;
            _isBusy = true;
            slot.AnimPlayer.Stop();
            yield return slot.Assembler.LoadBodyAsync(body, _autoPairFaceHair, msg => _statusText = msg);
            slot.ApplyTransform();
            if (slot.Assembler.CharacterRoot != null)
                _orbitCam.CharacterAnchor = slot.Assembler.CharacterRoot.transform;
            _isBusy = false;
        }

        private IEnumerator AttachPartTask(IndexedPart part)
        {
            var slot = ActiveSlot;
            if (_isBusy || slot == null) yield break;
            _isBusy = true;
            yield return slot.Assembler.AttachPartAsync(part, msg => _statusText = msg);
            _isBusy = false;
        }

        private IEnumerator PlayClipTask(string bundleFile, string clipPath)
        {
            var slot = ActiveSlot;
            if (_isBusy || slot == null) yield break;
            _isBusy = true;
            yield return slot.AnimPlayer.LoadAndPlayClipAsync(_bundles, _catalog, slot.Assembler, bundleFile, clipPath, msg => _statusText = msg);
            _isBusy = false;
        }

        private IEnumerator LoadStageTask(IndexedStage stage)
        {
            if (_isBusy || _stageLoader == null) yield break;
            _isBusy = true;

            if (stage.category == StageCategory.HomeBg && _stageLoader.HasStage)
            {
                yield return _stageLoader.LoadSkyBgAsync(stage, msg => _statusText = msg);
                _isBusy = false;
                yield break;
            }

            yield return _stageLoader.LoadStageAsync(stage, msg => _statusText = msg);
            if (_floorObj != null)
                _floorObj.SetActive(!_stageLoader.HasStage);

            if (_stageLoader.SpawnSpots.Count > 0)
            {
                // Auto-place every spawned actress onto consecutive in-game spots (Spot 0, Spot 1, Spot 2...)!
                for (int i = 0; i < _slots.Count; i++)
                {
                    int spotIdx = i % _stageLoader.SpawnSpots.Count;
                    SnapSlotToStageSpot(_slots[i], spotIdx, alignCamera: i == _activeSlotIdx);
                }
            }
            else
            {
                for (int i = 0; i < _slots.Count; i++)
                {
                    AssignInitialPlacementForNewSlot(_slots[i], i);
                    _slots[i].ApplyTransform();
                }
                FocusCameraOnGroup();
            }

            _isBusy = false;
        }

        private void SnapSlotToStageSpot(ActressSlot slot, int spotIndex, bool alignCamera)
        {
            if (slot == null || _stageLoader == null || !_stageLoader.TryGetSpotPose(spotIndex, out Vector3 pos, out Quaternion rot, out StageSpawnSpot spot))
                return;

            slot.AssignedSpotIndex = spotIndex;
            slot.DefaultPosition = pos;
            slot.DefaultYaw = rot.eulerAngles.y;
            slot.Position = pos;
            slot.Yaw = rot.eulerAngles.y;
            slot.ApplyTransform();

            if (spot.HasNodeAmbient && slot == ActiveSlot)
            {
                _agaAmbientColor = spot.NodeAmbientColor;
                ApplyLighting();
            }

            if (alignCamera)
            {
                if (spot.CameraNode != null && spot.CameraLookAt != null)
                    _orbitCam.AlignToInGameCamera(spot.CameraNode.position, spot.CameraLookAt.position);
                else
                    _orbitCam.FocusFullBody();
            }
        }

        private void ApplyLightPreset(int index)
        {
            _lightPresetIdx = Mathf.Clamp(index, 0, LightPresets.Length - 1);
            var p = LightPresets[_lightPresetIdx];
            _agaAmbientColor = p.AmbientColor;
            _agaRimScale = p.RimScale;
            _agaFillLight = p.FillLight;
            ApplyLighting();
        }

        private void ResetAllLighting()
        {
            _lightPresetIdx = 0;
            _agaAmbientColor = LightPresets[0].AmbientColor;
            _agaFillLight = 0f;
            _agaRimScale = 1f;
            _toonBrightness = 1f;
            _outlineScale = 1f;
            _forceOpaqueGear = true;
            _lightYaw = 155f;
            _lightPitch = 38f;
            _lightIntensity = 1.15f;
            _sceneAmbient = 0.80f;
            ApplyLighting();
        }

        private void ApplyLighting()
        {
            if (_mainLight != null)
            {
                _mainLight.transform.rotation = Quaternion.Euler(_lightPitch, _lightYaw, 0f);
                _mainLight.intensity = _lightIntensity;
                _mainLight.color = Color.white;
            }

            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(_sceneAmbient, _sceneAmbient, _sceneAmbient, 1f);

            Shader.SetGlobalColor("_AgaAmbientColor", new Color(_agaAmbientColor.r, _agaAmbientColor.g, _agaAmbientColor.b, 1f));
            Shader.SetGlobalColor("_AgaAmbientLight", new Color(_agaFillLight, _agaFillLight, _agaFillLight, 1f));
            Shader.SetGlobalColor("_AgaRimTint", Color.white);
            Shader.SetGlobalFloat("_AgaRimScale", _agaRimScale);
            Shader.SetGlobalFloat("_AgaGlobalLightBoost", _toonBrightness);
            Shader.SetGlobalFloat("_AgaGlobalOutlineScale", _outlineScale);
            Shader.SetGlobalFloat("_AgaGlobalCheekBoost", _cheekBlush);
            Shader.SetGlobalFloat("_AgaForceOpaque", _forceOpaqueGear ? 1f : 0f);
        }

        private void ApplyPhotoFxPreset(int idx)
        {
            _fxPresetIdx = Mathf.Clamp(idx, 0, FxPresets.Length - 1);
            if (_photoFx == null) return;
            var p = FxPresets[_fxPresetIdx];
            _photoFx.Brightness = p.Brightness;
            _photoFx.Contrast = p.Contrast;
            _photoFx.Saturation = p.Saturation;
            _photoFx.Vignette = p.Vignette;
            _photoFx.Tint = p.Tint;
        }

        private bool IsPointerOverDrawerOrBar(Vector2 guiPos)
        {
            if (!_showUI || _hidingForScreenshot) return false;
            if (_drawerRect.Contains(guiPos)) return true;
            if (_animPlayer != null && _animPlayer.CurrentClip != null && _timelineRect.Contains(guiPos)) return true;
            return false;
        }

        private void EnsureStyles()
        {
            if (_stylesBuilt) return;

            _cjkFont = Font.CreateDynamicFontFromOSFont(
                new[] { "Yu Gothic UI", "Meiryo UI", "MS UI Gothic", "Segoe UI", "Arial" }, 13);

            _panelBgTex = MakeTex(new Color(0.08f, 0.09f, 0.12f, 0.90f));
            _btnBgTex = MakeTex(new Color(0.18f, 0.20f, 0.26f, 0.95f));
            _btnActiveBgTex = MakeTex(new Color(0.22f, 0.48f, 0.78f, 0.98f));

            _panelStyle = new GUIStyle(GUI.skin.box)
            {
                font = _cjkFont,
                normal = { background = _panelBgTex, textColor = Color.white },
                padding = new RectOffset(10, 10, 10, 10)
            };

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                font = _cjkFont,
                fontStyle = FontStyle.Bold,
                fontSize = 13,
                normal = { textColor = new Color(0.85f, 0.92f, 1f, 1f) }
            };

            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                font = _cjkFont,
                fontSize = 12,
                wordWrap = true,
                normal = { textColor = new Color(0.92f, 0.92f, 0.94f, 1f) }
            };

            _smallLabelStyle = new GUIStyle(_labelStyle)
            {
                fontSize = 11,
                wordWrap = false,
                normal = { textColor = new Color(0.72f, 0.76f, 0.82f, 1f) }
            };

            _btnStyle = new GUIStyle(GUI.skin.button)
            {
                font = _cjkFont,
                fontSize = 12,
                alignment = TextAnchor.MiddleLeft,
                normal = { background = _btnBgTex, textColor = new Color(0.92f, 0.94f, 0.97f, 1f) },
                hover = { background = _btnActiveBgTex, textColor = Color.white },
                active = { background = _btnActiveBgTex, textColor = Color.white },
                padding = new RectOffset(6, 6, 3, 3)
            };

            _btnActiveStyle = new GUIStyle(_btnStyle)
            {
                normal = { background = _btnActiveBgTex, textColor = Color.white },
                fontStyle = FontStyle.Bold
            };

            _resetBtnStyle = new GUIStyle(_btnStyle)
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleCenter,
                padding = new RectOffset(2, 2, 1, 1)
            };

            _stylesBuilt = true;
        }

        private static Texture2D MakeTex(Color col)
        {
            var tex = new Texture2D(1, 1);
            tex.SetPixel(0, 0, col);
            tex.Apply();
            return tex;
        }

        private void OnGUI()
        {
            if (_hidingForScreenshot) return;
            EnsureStyles();

            if (!_showUI)
            {
                if (GUI.Button(new Rect(10, 10, 120, 26), "Show UI [Tab]", _btnStyle))
                    _showUI = true;
                return;
            }

            float drawerWidth = Mathf.Clamp(Screen.width * 0.29f, 345f, 435f);
            _drawerRect = new Rect(10f, 10f, drawerWidth, Screen.height - 20f);

            GUILayout.BeginArea(_drawerRect, _panelStyle);

            GUILayout.BeginHorizontal();
            GUILayout.Label("Alice Gear Aegis — 3D Viewer", _headerStyle);
            if (GUILayout.Button("Hide [Tab]", _btnStyle, GUILayout.Width(76)))
                _showUI = false;
            GUILayout.EndHorizontal();

            GUILayout.Label(_statusText, _smallLabelStyle);
            if (!_isReady)
            {
                Rect pb = GUILayoutUtility.GetRect(100, 14);
                GUI.Box(pb, GUIContent.none);
                GUI.DrawTexture(new Rect(pb.x, pb.y, pb.width * Mathf.Clamp01(_initProgress), pb.height), _btnActiveBgTex);
                GUILayout.EndArea();
                return;
            }

            // Multi-Actress Switcher Bar
            DrawActressSwitcherBar();
            GUILayout.Space(4);

            // 5 Main Tabs
            GUILayout.BeginHorizontal();
            DrawTabButton("Parts", DrawerTab.Parts);
            DrawTabButton("Anims", DrawerTab.Animations);
            DrawTabButton("Face", DrawerTab.Face);
            DrawTabButton("Scene", DrawerTab.Scene);
            DrawTabButton("Photo", DrawerTab.Photo);
            GUILayout.EndHorizontal();

            GUILayout.Space(5);

            switch (_activeTab)
            {
                case DrawerTab.Parts: DrawPartsTab(); break;
                case DrawerTab.Animations: DrawAnimationsTab(); break;
                case DrawerTab.Face: DrawFaceTab(); break;
                case DrawerTab.Scene: DrawSceneTab(); break;
                case DrawerTab.Photo: DrawPhotoTab(); break;
            }

            GUILayout.EndArea();

            if (_animPlayer != null && _animPlayer.CurrentClip != null)
            {
                float barX = _drawerRect.xMax + 14f;
                float barW = Mathf.Max(320f, Screen.width - barX - 14f);
                _timelineRect = new Rect(barX, Screen.height - 76f, barW, 66f);
                DrawTimelineBar();
            }
        }

        private void DrawActressSwitcherBar()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label($"Scene Actresses ({_slots.Count}/{MaxActresses})", _smallLabelStyle);
            if (_slots.Count < MaxActresses && GUILayout.Button("+ Add", _btnActiveStyle, GUILayout.Width(52), GUILayout.Height(20)))
                StartCoroutine(AddActressSlotTask());
            if (_slots.Count > 1 && GUILayout.Button("Remove", _resetBtnStyle, GUILayout.Width(56), GUILayout.Height(20)))
                RemoveActiveSlot();
            if (_slots.Count > 1 && GUILayout.Button("Frame All", _resetBtnStyle, GUILayout.Width(64), GUILayout.Height(20)))
                FocusCameraOnGroup();
            GUILayout.EndHorizontal();

            int perRow = 3;
            for (int i = 0; i < _slots.Count; i += perRow)
            {
                GUILayout.BeginHorizontal();
                for (int j = i; j < Mathf.Min(i + perRow, _slots.Count); j++)
                {
                    bool active = j == _activeSlotIdx;
                    var st = active ? _btnActiveStyle : _btnStyle;
                    st.alignment = TextAnchor.MiddleCenter;
                    string lbl = _slots[j].Visible ? _slots[j].ShortLabel : $"({_slots[j].ShortLabel})";
                    if (GUILayout.Button(lbl, st, GUILayout.Height(21)))
                        SelectSlot(j, focusCamera: true);
                }
                GUILayout.EndHorizontal();
            }
        }

        private void DrawTabButton(string label, DrawerTab tab)
        {
            var style = _activeTab == tab ? _btnActiveStyle : _btnStyle;
            style.alignment = TextAnchor.MiddleCenter;
            if (GUILayout.Button(label, style, GUILayout.Height(24)))
                _activeTab = tab;
        }

        private void DrawPartsTab()
        {
            if (_assembler == null) return;

            GUILayout.BeginHorizontal();
            bool isHome = _assembler.DisplayMode == AvatarDisplayMode.Home;
            if (GUILayout.Button("Home Mode", isHome ? _btnActiveStyle : _btnStyle, GUILayout.Height(23)))
                _assembler.SetDisplayMode(AvatarDisplayMode.Home);
            if (GUILayout.Button("Battle Mode", !isHome ? _btnActiveStyle : _btnStyle, GUILayout.Height(23)))
                _assembler.SetDisplayMode(AvatarDisplayMode.Battle);
            if (GUILayout.Button("Reset Gear", _resetBtnStyle, GUILayout.Width(72), GUILayout.Height(23)))
            {
                _assembler.RemoveCategory(PartCategory.TopGear);
                _assembler.RemoveCategory(PartCategory.BottomGear);
                _assembler.RemoveCategory(PartCategory.ShotWeapon);
                _assembler.RemoveCategory(PartCategory.MeleeWeapon);
                _assembler.RemoveCategory(PartCategory.Accessory);
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            _autoPairFaceHair = GUILayout.Toggle(_autoPairFaceHair, " Auto Face & Hair");
            bool nextOpaque = GUILayout.Toggle(_forceOpaqueGear, " Solid Gear (Opaque)");
            if (nextOpaque != _forceOpaqueGear)
            {
                _forceOpaqueGear = nextOpaque;
                ApplyLighting();
            }
            GUILayout.EndHorizontal();

            for (int row = 0; row < 2; row++)
            {
                GUILayout.BeginHorizontal();
                for (int col = 0; col < 4; col++)
                {
                    int idx = row * 4 + col;
                    PartCategory cat = BrowsableCategories[idx];
                    var style = _selectedCategory == cat ? _btnActiveStyle : _btnStyle;
                    if (GUILayout.Button(CategoryLabels[idx], style, GUILayout.Height(22)))
                    {
                        if (_selectedCategory != cat)
                        {
                            _selectedCategory = cat;
                            _partsScroll = Vector2.zero;
                            _partsDirty = true;
                        }
                    }
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label($"Search ({_selectedCategory}):", _smallLabelStyle, GUILayout.Width(96));
            string nextSearch = GUILayout.TextField(_partSearch);
            if (nextSearch != _partSearch)
            {
                _partSearch = nextSearch;
                _partsDirty = true;
            }
            if (!string.IsNullOrEmpty(_partSearch) && GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(22)))
            {
                _partSearch = string.Empty;
                _partsDirty = true;
            }
            if (_selectedCategory != PartCategory.Body && GUILayout.Button("Clear", _resetBtnStyle, GUILayout.Width(44)))
                _assembler.RemoveCategory(_selectedCategory);
            GUILayout.EndHorizontal();

            if (_partsDirty)
                RebuildFilteredParts();

            GUILayout.Label($"Showing {_filteredParts.Count} / {_totalCategoryParts} cached — editing {ActiveSlot?.ShortLabel}", _smallLabelStyle);

            _partsScroll = GUILayout.BeginScrollView(_partsScroll);
            string activeId = GetActiveSlotId(_selectedCategory);
            for (int i = 0; i < _filteredParts.Count; i++)
            {
                var p = _filteredParts[i];
                bool isSelected = string.Equals(activeId, p.partId, StringComparison.OrdinalIgnoreCase);
                var st = isSelected ? _btnActiveStyle : _btnStyle;
                st.alignment = TextAnchor.MiddleLeft;
                if (GUILayout.Button(p.displayName, st, GUILayout.Height(23)))
                {
                    if (_selectedCategory == PartCategory.Body)
                        StartCoroutine(LoadBodyTask(p));
                    else
                        StartCoroutine(AttachPartTask(p));
                }
            }
            GUILayout.EndScrollView();
        }

        private void DrawAnimationsTab()
        {
            if (_animPlayer == null) return;

            GUILayout.BeginHorizontal();
            SetClipFilterButton("All", 0);
            SetClipFilterButton("Home", 1);
            SetClipFilterButton("Hangar", 2);
            SetClipFilterButton("Battle", 3);
            SetClipFilterButton("Skills", 4);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            bool nextHide = GUILayout.Toggle(_hideGearSubClips, " Hide gear-only");
            if (nextHide != _hideGearSubClips)
            {
                _hideGearSubClips = nextHide;
                _clipsDirty = true;
            }
            _animPlayer.AutoChainEntryToLoop = GUILayout.Toggle(_animPlayer.AutoChainEntryToLoop, " Entry→Loop");
            if (_slots.Count > 1)
            {
                if (GUILayout.Button("Play All", _resetBtnStyle, GUILayout.Width(54)))
                    foreach (var s in _slots) s.AnimPlayer?.SetPlaying(true);
                if (GUILayout.Button("Pause All", _resetBtnStyle, GUILayout.Width(62)))
                    foreach (var s in _slots) s.AnimPlayer?.SetPlaying(false);
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Search:", _smallLabelStyle, GUILayout.Width(46));
            string nextSearch = GUILayout.TextField(_clipSearch);
            if (nextSearch != _clipSearch)
            {
                _clipSearch = nextSearch;
                _clipsDirty = true;
            }
            if (!string.IsNullOrEmpty(_clipSearch) && GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(22)))
            {
                _clipSearch = string.Empty;
                _clipsDirty = true;
            }
            if (GUILayout.Button("Stop", _resetBtnStyle, GUILayout.Width(44)))
                _animPlayer.Stop();
            GUILayout.EndHorizontal();

            if (_clipsDirty)
                RebuildFilteredClips();

            GUILayout.Label($"Showing {_filteredClipPacks.Count} packs/clips — targeting {ActiveSlot?.ShortLabel}", _smallLabelStyle);

            _clipsScroll = GUILayout.BeginScrollView(_clipsScroll);
            for (int i = 0; i < _filteredClipPacks.Count; i++)
            {
                var pack = _filteredClipPacks[i];
                if (pack.IsSingle)
                {
                    var entry = pack.VisibleClips[0];
                    bool active = _animPlayer.CurrentClipName == entry.Info.RawName;
                    var st = active ? _btnActiveStyle : _btnStyle;
                    st.alignment = TextAnchor.MiddleLeft;
                    if (GUILayout.Button(entry.Info.DisplayLabel, st, GUILayout.Height(23)))
                        StartCoroutine(PlayClipTask(entry.BundleFile, entry.AssetPath));
                }
                else
                {
                    bool expanded = _expandedClipPackIdx == i;
                    var st = expanded ? _btnActiveStyle : _btnStyle;
                    st.alignment = TextAnchor.MiddleLeft;
                    string label = (expanded ? "▼ " : "▶ ") + pack.PackHeader + $" [{pack.VisibleClips.Count}]";
                    if (GUILayout.Button(label, st, GUILayout.Height(23)))
                        _expandedClipPackIdx = expanded ? -1 : i;

                    if (expanded)
                    {
                        for (int c = 0; c < pack.VisibleClips.Count; c++)
                        {
                            var entry = pack.VisibleClips[c];
                            bool active = _animPlayer.CurrentClipName == entry.Info.RawName;
                            var cst = active ? _btnActiveStyle : _btnStyle;
                            cst.alignment = TextAnchor.MiddleLeft;
                            if (GUILayout.Button("   • " + entry.Info.DisplayLabel, cst, GUILayout.Height(21)))
                                StartCoroutine(PlayClipTask(entry.BundleFile, entry.AssetPath));
                        }
                    }
                }
            }
            GUILayout.EndScrollView();
        }

        private void SetClipFilterButton(string label, int mode)
        {
            if (GUILayout.Button(label, _clipFilterMode == mode ? _btnActiveStyle : _btnStyle))
            {
                if (_clipFilterMode != mode)
                {
                    _clipFilterMode = mode;
                    _clipsDirty = true;
                }
            }
        }

        private bool MatchesAnimFilter(AnimCategory cat)
        {
            switch (_clipFilterMode)
            {
                case 1: return cat == AnimCategory.HomePose;
                case 2: return cat == AnimCategory.Hangar;
                case 3: return cat == AnimCategory.BattleMove || cat == AnimCategory.BattleAttack;
                case 4: return cat == AnimCategory.SkillAndSp;
                default: return true;
            }
        }

        private void ApplyFacePreset(ActressSlot slot, int presetIdx)
        {
            if (slot == null) return;
            slot.ActiveFacePresetIdx = Mathf.Clamp(presetIdx, 0, FacePresets.Length - 1);
            var preset = FacePresets[slot.ActiveFacePresetIdx];
            slot.AnimPlayer.ClearBlendShapeOverrides();
            _cheekBlush = preset.CheekBlush;
            ApplyLighting();

            var face = slot.Assembler?.FaceRenderer;
            if (face == null || face.sharedMesh == null) return;

            var mesh = face.sharedMesh;
            for (int i = 0; i < preset.Shapes.Length; i++)
            {
                int bsIdx = mesh.GetBlendShapeIndex(preset.Shapes[i].shape);
                if (bsIdx >= 0)
                    slot.AnimPlayer.SetBlendShapeOverride(bsIdx, preset.Shapes[i].weight);
            }
        }

        private void DrawFaceTab()
        {
            var slot = ActiveSlot;
            if (slot == null || _assembler == null) return;

            bool nextUseHomFace = GUILayout.Toggle(_assembler.UseBlendShapeFaceInBattle, " Keep 19-BlendShape Face in Battle Mode");
            if (nextUseHomFace != _assembler.UseBlendShapeFaceInBattle)
            {
                _assembler.UseBlendShapeFaceInBattle = nextUseHomFace;
                _assembler.SetDisplayMode(_assembler.DisplayMode);
            }

            // Head Look-At Camera (Photo Mode)
            GUILayout.BeginHorizontal();
            bool nextLook = GUILayout.Toggle(slot.LookAtEnabled, " Look At Camera (Head)");
            if (nextLook != slot.LookAtEnabled)
            {
                slot.LookAtEnabled = nextLook;
                slot.SyncLookAt();
            }
            if (GUILayout.Button("Reset", _resetBtnStyle, GUILayout.Width(48)))
            {
                slot.LookAtEnabled = false;
                slot.LookAtWeight = 0.68f;
                slot.SyncLookAt();
            }
            GUILayout.EndHorizontal();
            if (slot.LookAtEnabled && DrawSliderWithReset("Look Weight", ref slot.LookAtWeight, 0f, 1f, 0.68f))
                slot.SyncLookAt();

            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            GUILayout.Label($"Expression Presets ({slot.ShortLabel})", _headerStyle);
            if (GUILayout.Button("Reset All", _resetBtnStyle, GUILayout.Width(68)))
                ApplyFacePreset(slot, 0);
            GUILayout.EndHorizontal();

            for (int r = 0; r < 4; r++)
            {
                GUILayout.BeginHorizontal();
                for (int c = 0; c < 3; c++)
                {
                    int idx = r * 3 + c;
                    if (idx >= FacePresets.Length) break;
                    if (GUILayout.Button(FacePresets[idx].Label, slot.ActiveFacePresetIdx == idx ? _btnActiveStyle : _btnStyle, GUILayout.Height(21)))
                        ApplyFacePreset(slot, idx);
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(4);
            if (DrawSliderWithReset("Cheek Blush", ref _cheekBlush, 0f, 1f, 0f))
                ApplyLighting();

            var face = _assembler.FaceRenderer;
            if (face == null || face.sharedMesh == null || face.sharedMesh.blendShapeCount == 0)
            {
                GUILayout.Label("No facial BlendShapes on the active face mesh.\nSwitch to Home Mode and load a Face (fce1) part.", _labelStyle);
                return;
            }

            GUILayout.Label($"Face: {face.gameObject.name} ({face.sharedMesh.blendShapeCount} shapes)", _smallLabelStyle);

            _faceScroll = GUILayout.BeginScrollView(_faceScroll);
            int count = face.sharedMesh.blendShapeCount;
            for (int i = 0; i < count; i++)
            {
                string shapeName = face.sharedMesh.GetBlendShapeName(i);
                float curr = face.GetBlendShapeWeight(i);
                GUILayout.BeginHorizontal();
                GUILayout.Label(shapeName, _smallLabelStyle, GUILayout.Width(122));
                float next = GUILayout.HorizontalSlider(curr, 0f, 100f);
                GUILayout.Label($"{next:F0}", _smallLabelStyle, GUILayout.Width(26));
                if (GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(22)))
                    next = 0f;
                GUILayout.EndHorizontal();

                if (Mathf.Abs(next - curr) > 0.1f)
                    slot.AnimPlayer.SetBlendShapeOverride(i, next);
            }
            GUILayout.EndScrollView();
        }

        private void DrawSceneTab()
        {
            var slot = ActiveSlot;
            _sceneScroll = GUILayout.BeginScrollView(_sceneScroll);

            // 1. In-Game 3D Stage Background
            GUILayout.BeginHorizontal();
            GUILayout.Label($"3D Stage Background ({_catalog?.Stages.Count ?? 0})", _headerStyle);
            if (GUILayout.Button("Clear All", _resetBtnStyle, GUILayout.Width(68)))
            {
                _stageLoader?.UnloadAll();
                if (_floorObj != null) _floorObj.SetActive(true);
                for (int i = 0; i < _slots.Count; i++)
                {
                    AssignInitialPlacementForNewSlot(_slots[i], i);
                    _slots[i].ApplyTransform();
                }
                FocusCameraOnGroup();
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("All", _stageFilterMode == 0 ? _btnActiveStyle : _btnStyle)) _stageFilterMode = 0;
            if (GUILayout.Button("Home", _stageFilterMode == 1 ? _btnActiveStyle : _btnStyle)) _stageFilterMode = 1;
            if (GUILayout.Button("Hangar", _stageFilterMode == 2 ? _btnActiveStyle : _btnStyle)) _stageFilterMode = 2;
            if (GUILayout.Button("Battle", _stageFilterMode == 3 ? _btnActiveStyle : _btnStyle)) _stageFilterMode = 3;
            if (GUILayout.Button("Sky/Etc", _stageFilterMode == 4 ? _btnActiveStyle : _btnStyle)) _stageFilterMode = 4;
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Filter:", _smallLabelStyle, GUILayout.Width(42));
            _stageSearch = GUILayout.TextField(_stageSearch);
            if (!string.IsNullOrEmpty(_stageSearch) && GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(22)))
                _stageSearch = string.Empty;
            GUILayout.EndHorizontal();

            _stageListScroll = GUILayout.BeginScrollView(_stageListScroll, GUILayout.Height(130));
            if (_catalog != null)
            {
                string activeStageId = _stageLoader?.CurrentStage?.stageId;
                string activeSkyId = _stageLoader?.CurrentSkyBg?.stageId;
                for (int i = 0; i < _catalog.Stages.Count; i++)
                {
                    var stg = _catalog.Stages[i];
                    if (_stageFilterMode == 1 && stg.category != StageCategory.HomeRoom && stg.category != StageCategory.HomeBg) continue;
                    if (_stageFilterMode == 2 && stg.category != StageCategory.HangarOrUi) continue;
                    if (_stageFilterMode == 3 && stg.category != StageCategory.BattleStage) continue;
                    if (_stageFilterMode == 4 && stg.category != StageCategory.HomeBg && stg.category != StageCategory.GachaStage) continue;
                    if (!string.IsNullOrEmpty(_stageSearch) &&
                        stg.displayName.IndexOf(_stageSearch, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    bool isSelected = string.Equals(activeStageId, stg.stageId, StringComparison.OrdinalIgnoreCase)
                                   || string.Equals(activeSkyId, stg.stageId, StringComparison.OrdinalIgnoreCase);
                    var st = isSelected ? _btnActiveStyle : _btnStyle;
                    st.alignment = TextAnchor.MiddleLeft;
                    if (GUILayout.Button(stg.displayName, st, GUILayout.Height(22)))
                        StartCoroutine(LoadStageTask(stg));
                }
            }
            GUILayout.EndScrollView();

            // In-Game Stage Spawn Spots
            if (_stageLoader != null && _stageLoader.SpawnSpots.Count > 0 && slot != null)
            {
                GUILayout.Space(4);
                GUILayout.BeginHorizontal();
                GUILayout.Label($"Move {slot.ShortLabel} to Spot:", _smallLabelStyle);
                if (GUILayout.Button("In-Game Cam", _resetBtnStyle, GUILayout.Width(84)))
                {
                    int idx = Mathf.Max(0, slot.AssignedSpotIndex);
                    SnapSlotToStageSpot(slot, idx, alignCamera: true);
                }
                GUILayout.EndHorizontal();

                int perRow = 3;
                for (int i = 0; i < _stageLoader.SpawnSpots.Count; i += perRow)
                {
                    GUILayout.BeginHorizontal();
                    for (int j = i; j < Mathf.Min(i + perRow, _stageLoader.SpawnSpots.Count); j++)
                    {
                        bool active = slot.AssignedSpotIndex == j;
                        if (GUILayout.Button(_stageLoader.SpawnSpots[j].Name, active ? _btnActiveStyle : _btnStyle, GUILayout.Height(21)))
                            SnapSlotToStageSpot(slot, j, alignCamera: true);
                    }
                    GUILayout.EndHorizontal();
                }
            }

            // 2. Multi-Actress Formation & Active Actress Placement
            if (slot != null)
            {
                GUILayout.Space(6);
                GUILayout.BeginHorizontal();
                GUILayout.Label($"Placement ({slot.ShortLabel})", _headerStyle);
                slot.Visible = GUILayout.Toggle(slot.Visible, " Visible", GUILayout.Width(64));
                if (GUILayout.Button("Reset Pos", _resetBtnStyle, GUILayout.Width(70)))
                {
                    slot.Position = slot.DefaultPosition;
                    slot.Yaw = slot.DefaultYaw;
                    slot.ApplyTransform();
                    _orbitCam.FocusFullBody();
                }
                GUILayout.EndHorizontal();

                if (_slots.Count > 1)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Group:", _smallLabelStyle, GUILayout.Width(44));
                    if (GUILayout.Button("Line", _btnStyle)) ApplyGroupFormation(0);
                    if (GUILayout.Button("V-Form", _btnStyle)) ApplyGroupFormation(1);
                    if (GUILayout.Button("Arc", _btnStyle)) ApplyGroupFormation(2);
                    GUILayout.EndHorizontal();
                }

                bool charMoved = false;
                float cx = slot.Position.x, cy = slot.Position.y, cz = slot.Position.z;
                charMoved |= DrawSliderWithReset("Actress X", ref cx, slot.DefaultPosition.x - 5f, slot.DefaultPosition.x + 5f, slot.DefaultPosition.x);
                charMoved |= DrawSliderWithReset("Actress Y", ref cy, slot.DefaultPosition.y - 3f, slot.DefaultPosition.y + 3f, slot.DefaultPosition.y);
                charMoved |= DrawSliderWithReset("Actress Z", ref cz, slot.DefaultPosition.z - 5f, slot.DefaultPosition.z + 5f, slot.DefaultPosition.z);
                charMoved |= DrawSliderWithReset("Actress Yaw", ref slot.Yaw, 0f, 360f, slot.DefaultYaw);
                if (charMoved)
                    slot.Position = new Vector3(cx, cy, cz);
                slot.ApplyTransform();
            }

            // Stage Transform Fine-Tune
            if (_stageLoader != null && _stageLoader.HasStage)
            {
                GUILayout.Space(6);
                GUILayout.BeginHorizontal();
                GUILayout.Label("Stage Transform", _headerStyle);
                if (GUILayout.Button("Reset Stage", _resetBtnStyle, GUILayout.Width(80)))
                    _stageLoader.ResetStageTransform();
                GUILayout.EndHorizontal();

                bool stgChanged = false;
                Vector3 soff = _stageLoader.StageOffset;
                float syaw = _stageLoader.Yaw;
                float sscale = _stageLoader.Scale;
                stgChanged |= DrawSliderWithReset("Stage X", ref soff.x, -10f, 10f, 0f);
                stgChanged |= DrawSliderWithReset("Stage Y", ref soff.y, -10f, 10f, 0f);
                stgChanged |= DrawSliderWithReset("Stage Z", ref soff.z, -10f, 10f, 0f);
                stgChanged |= DrawSliderWithReset("Stage Yaw", ref syaw, 0f, 360f, 0f);
                stgChanged |= DrawSliderWithReset("Stage Scale", ref sscale, 0.1f, 3f, 1f);
                if (stgChanged)
                {
                    _stageLoader.StageOffset = soff;
                    _stageLoader.Yaw = syaw;
                    _stageLoader.Scale = sscale;
                    _stageLoader.ApplyTransform();
                }
            }

            // 3. Official In-Game Lighting
            GUILayout.Space(8);
            GUILayout.BeginHorizontal();
            GUILayout.Label("In-Game Lighting (AvatarAmbientColor)", _headerStyle);
            if (GUILayout.Button("Reset All", _resetBtnStyle, GUILayout.Width(68))) ResetAllLighting();
            GUILayout.EndHorizontal();

            for (int r = 0; r < 3; r++)
            {
                GUILayout.BeginHorizontal();
                for (int c = 0; c < 3; c++)
                {
                    int idx = r * 3 + c;
                    if (idx >= LightPresets.Length) break;
                    if (GUILayout.Button(LightPresets[idx].Label, _lightPresetIdx == idx ? _btnActiveStyle : _btnStyle, GUILayout.Height(21)))
                        ApplyLightPreset(idx);
                }
                GUILayout.EndHorizontal();
            }

            var defPreset = LightPresets[_lightPresetIdx];
            bool lightChanged = false;
            float ambR = _agaAmbientColor.r, ambG = _agaAmbientColor.g, ambB = _agaAmbientColor.b;
            lightChanged |= DrawSliderWithReset("Ambient R", ref ambR, 0f, 1.3f, defPreset.AmbientColor.r);
            lightChanged |= DrawSliderWithReset("Ambient G", ref ambG, 0f, 1.3f, defPreset.AmbientColor.g);
            lightChanged |= DrawSliderWithReset("Ambient B", ref ambB, 0f, 1.3f, defPreset.AmbientColor.b);
            if (lightChanged) _agaAmbientColor = new Color(ambR, ambG, ambB, 1f);
            lightChanged |= DrawSliderWithReset("Fill Light", ref _agaFillLight, 0f, 0.5f, defPreset.FillLight);
            lightChanged |= DrawSliderWithReset("Rim Strength", ref _agaRimScale, 0f, 2.5f, defPreset.RimScale);
            lightChanged |= DrawSliderWithReset("Brightness", ref _toonBrightness, 0.5f, 1.5f, 1.0f);
            lightChanged |= DrawSliderWithReset("Outline Scale", ref _outlineScale, 0f, 2.5f, 1.0f);
            lightChanged |= DrawSliderWithReset("Dir Light Yaw", ref _lightYaw, 0f, 360f, 155f);
            lightChanged |= DrawSliderWithReset("Dir Light Pitch", ref _lightPitch, -20f, 90f, 38f);
            lightChanged |= DrawSliderWithReset("Dir Intensity", ref _lightIntensity, 0f, 2.5f, 1.15f);
            lightChanged |= DrawSliderWithReset("Scene Ambient", ref _sceneAmbient, 0.1f, 1.5f, 0.80f);
            if (lightChanged) ApplyLighting();

            // 4. Physics & Cache
            GUILayout.Space(6);
            GUILayout.Label("Physics (PhysBone)", _headerStyle);
            GUILayout.BeginHorizontal();
            PhysBone.Body.GlobalPhysicsEnabled = GUILayout.Toggle(PhysBone.Body.GlobalPhysicsEnabled, " Enable Hair/Skirt Sway");
            if (GUILayout.Button("Reset", _resetBtnStyle, GUILayout.Width(56)))
            {
                foreach (var s in _slots)
                {
                    if (s.Assembler?.CharacterRoot == null) continue;
                    foreach (var pb in s.Assembler.CharacterRoot.GetComponentsInChildren<PhysBone.Body>(true))
                        pb.ResetPhysics();
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            if (GUILayout.Button("Re-index Local Game Cache", _btnStyle))
                StartCoroutine(InitializeRoutine(forceReindex: true));

            GUILayout.EndScrollView();
        }

        private void DrawPhotoTab()
        {
            _photoScroll = GUILayout.BeginScrollView(_photoScroll);

            // 1. Shutter (BattleSnapMode.SSExporter-style clean UI-free PNG capture)
            GUILayout.Label("Photo Studio Shutter", _headerStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Take Clean Photo (PNG, No UI)", _btnActiveStyle, GUILayout.Height(28)))
                StartCoroutine(CaptureCleanScreenshotRoutine());
            GUILayout.EndHorizontal();

            // 2. Camera Framing, FOV & Roll (BattleSnapMode.CameraCtrl)
            GUILayout.Space(8);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Photo Camera", _headerStyle);
            if (GUILayout.Button("Reset Cam", _resetBtnStyle, GUILayout.Width(72)))
            {
                _cameraFov = 35f;
                _mainCamera.fieldOfView = _cameraFov;
                _orbitCam.Roll = 0f;
                if (_slots.Count > 1) FocusCameraOnGroup(); else _orbitCam.FocusFullBody();
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Full Body [F]", _btnStyle)) _orbitCam.FocusFullBody();
            if (GUILayout.Button("Bust", _btnStyle)) _orbitCam.FocusBust();
            if (GUILayout.Button("Face [H]", _btnStyle)) _orbitCam.FocusFace();
            if (GUILayout.Button("Group", _btnStyle)) FocusCameraOnGroup();
            GUILayout.EndHorizontal();

            if (DrawSliderWithReset("Camera FOV", ref _cameraFov, 15f, 75f, 35f))
                _mainCamera.fieldOfView = _cameraFov;
            DrawSliderWithReset("Camera Roll", ref _orbitCam.Roll, -45f, 45f, 0f);

            // 3. Group Look-At & Freeze Controls
            GUILayout.Space(8);
            GUILayout.Label("Group Pose & Eye Contact", _headerStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("All Look At Cam", _btnStyle))
            {
                foreach (var s in _slots) { s.LookAtEnabled = true; s.SyncLookAt(); }
            }
            if (GUILayout.Button("Clear Look-At", _resetBtnStyle, GUILayout.Width(90)))
            {
                foreach (var s in _slots) { s.LookAtEnabled = false; s.SyncLookAt(); }
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Freeze All Poses", _btnStyle))
                foreach (var s in _slots) s.AnimPlayer?.SetPlaying(false);
            if (GUILayout.Button("Resume All", _btnStyle))
                foreach (var s in _slots) s.AnimPlayer?.SetPlaying(true);
            GUILayout.EndHorizontal();

            // 4. Post-FX Color Grading (BattleSnapMode.PostFx)
            if (_photoFx != null)
            {
                GUILayout.Space(8);
                GUILayout.BeginHorizontal();
                GUILayout.Label("Photo Post-FX Filters", _headerStyle);
                if (GUILayout.Button("Reset FX", _resetBtnStyle, GUILayout.Width(68)))
                    ApplyPhotoFxPreset(0);
                GUILayout.EndHorizontal();

                for (int r = 0; r < 2; r++)
                {
                    GUILayout.BeginHorizontal();
                    for (int c = 0; c < 3; c++)
                    {
                        int idx = r * 3 + c;
                        if (idx >= FxPresets.Length) break;
                        if (GUILayout.Button(FxPresets[idx].Label, _fxPresetIdx == idx ? _btnActiveStyle : _btnStyle, GUILayout.Height(21)))
                            ApplyPhotoFxPreset(idx);
                    }
                    GUILayout.EndHorizontal();
                }

                var defFx = FxPresets[_fxPresetIdx];
                DrawSliderWithReset("FX Brightness", ref _photoFx.Brightness, 0.5f, 1.5f, defFx.Brightness);
                DrawSliderWithReset("FX Contrast", ref _photoFx.Contrast, 0.5f, 1.6f, defFx.Contrast);
                DrawSliderWithReset("FX Saturation", ref _photoFx.Saturation, 0f, 1.8f, defFx.Saturation);
                DrawSliderWithReset("Vignette", ref _photoFx.Vignette, 0f, 1.5f, defFx.Vignette);
                float tr = _photoFx.Tint.r, tg = _photoFx.Tint.g, tb = _photoFx.Tint.b;
                bool tintChg = false;
                tintChg |= DrawSliderWithReset("Tint R", ref tr, 0.7f, 1.3f, defFx.Tint.r);
                tintChg |= DrawSliderWithReset("Tint G", ref tg, 0.7f, 1.3f, defFx.Tint.g);
                tintChg |= DrawSliderWithReset("Tint B", ref tb, 0.7f, 1.3f, defFx.Tint.b);
                if (tintChg) _photoFx.Tint = new Color(tr, tg, tb, 1f);
            }

            // 5. Studio Backdrop
            GUILayout.Space(8);
            GUILayout.Label("Backdrop Color & Floor", _headerStyle);
            GUILayout.BeginHorizontal();
            string[] bgNames = { "Dark", "Gray", "Light", "Green" };
            for (int i = 0; i < bgNames.Length; i++)
            {
                if (GUILayout.Button(bgNames[i], _bgPreset == i ? _btnActiveStyle : _btnStyle))
                {
                    _bgPreset = i;
                    _mainCamera.backgroundColor = BgPresets[i];
                }
            }
            GUILayout.EndHorizontal();

            if (_floorObj != null)
            {
                bool floorActive = GUILayout.Toggle(_floorObj.activeSelf, " Show Studio Floor");
                if (floorActive != _floorObj.activeSelf)
                    _floorObj.SetActive(floorActive);
            }

            GUILayout.EndScrollView();
        }

        private void DrawTimelineBar()
        {
            var player = _animPlayer;
            if (player == null) return;

            GUILayout.BeginArea(_timelineRect, _panelStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(player.IsPlaying ? "Pause" : "Play", _btnActiveStyle, GUILayout.Width(54)))
                player.SetPlaying(!player.IsPlaying);
            if (GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(24)))
                player.ReplayFromStart();

            GUILayout.Label($"[{ActiveSlot?.ShortLabel}] {player.ActiveStageLabel}  ({player.CurrentTime:F2}s / {player.Duration:F2}s)", _smallLabelStyle);
            player.Loop = GUILayout.Toggle(player.Loop, " Loop", GUILayout.Width(54));
            GUILayout.Label($"{player.PlaybackSpeed:F2}x", _smallLabelStyle, GUILayout.Width(36));
            player.PlaybackSpeed = GUILayout.HorizontalSlider(player.PlaybackSpeed, 0.1f, 2.0f, GUILayout.Width(72));
            if (GUILayout.Button("1x", _resetBtnStyle, GUILayout.Width(26)))
                player.PlaybackSpeed = 1.0f;
            GUILayout.EndHorizontal();

            float t = player.CurrentTime;
            float nextT = GUILayout.HorizontalSlider(t, 0f, player.Duration);
            if (Mathf.Abs(nextT - t) > 0.005f)
                player.CurrentTime = nextT;

            GUILayout.EndArea();
        }

        private bool DrawSliderWithReset(string label, ref float value, float min, float max, float defaultValue)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _smallLabelStyle, GUILayout.Width(92));
            float next = GUILayout.HorizontalSlider(value, min, max);
            GUILayout.Label($"{next:F2}", _smallLabelStyle, GUILayout.Width(36));
            if (GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(22)))
                next = defaultValue;
            GUILayout.EndHorizontal();

            if (Mathf.Abs(next - value) > 0.0005f)
            {
                value = next;
                return true;
            }
            return false;
        }

        private string GetActiveSlotId(PartCategory cat)
        {
            if (_assembler == null) return null;
            switch (cat)
            {
                case PartCategory.Body: return _assembler.CurrentBody?.partId;
                case PartCategory.Face: return _assembler.CurrentFace?.partId;
                case PartCategory.Hair: return _assembler.CurrentHair?.partId;
                case PartCategory.TopGear: return _assembler.CurrentTopGear?.partId;
                case PartCategory.BottomGear: return _assembler.CurrentBottomGear?.partId;
                case PartCategory.ShotWeapon: return _assembler.CurrentShotWeapon?.partId;
                case PartCategory.MeleeWeapon: return _assembler.CurrentMeleeWeapon?.partId;
                case PartCategory.Accessory: return _assembler.CurrentAccessory?.partId;
                default: return null;
            }
        }

        private IEnumerator CaptureCleanScreenshotRoutine()
        {
            string dir = Path.Combine(Application.dataPath, "..", "Screenshots");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"aga_photo_{DateTime.Now:yyyyMMdd_HHmmss}.png");

            _hidingForScreenshot = true;
            yield return new WaitForEndOfFrame();
            ScreenCapture.CaptureScreenshot(file);
            yield return null;
            _hidingForScreenshot = false;

            _statusText = $"Saved clean photo: {file}";
        }

        private void OnDestroy()
        {
            ClearAllSlots();
            _stageLoader?.UnloadAll();
            _bundles?.Dispose();
        }
    }
}
