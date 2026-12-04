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
            public AnimationEffectPlayer EffectPlayer;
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
                EffectPlayer?.StopEffects();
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

        private struct VirtualPartRow
        {
            public bool IsHeader;
            public string GroupKey;
            public string Label;
            public bool IsExpanded;
            public IndexedPart Part;
        }

        private struct VirtualClipRow
        {
            public bool IsPackHeader;
            public int PackIndex;
            public string HeaderLabel;
            public bool IsExpanded;
            public CachedClipEntry Entry;
        }

        private struct VirtualStageRow
        {
            public bool IsHeader;
            public string GroupKey;
            public string Label;
            public bool IsExpanded;
            public IndexedStage Stage;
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
            public float Bloom;
            public float Bokeh;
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

        // BattleSnapMode.PostFx-inspired Photo Mode color grading presets + balanced GakuMas grade
        private static readonly PhotoFxPreset[] FxPresets =
        {
            new PhotoFxPreset { Label = "Default",     Brightness = 1.00f, Contrast = 1.00f, Saturation = 1.00f, Vignette = 0.00f, Bloom = 0.00f, Bokeh = 0.00f, Tint = Color.white },
            new PhotoFxPreset { Label = "学マス Idol",  Brightness = 1.00f, Contrast = 1.02f, Saturation = 1.04f, Vignette = 0.04f, Bloom = 0.00f, Bokeh = 0.18f, Tint = Color.white },
            new PhotoFxPreset { Label = "Vivid Anime", Brightness = 1.02f, Contrast = 1.08f, Saturation = 1.16f, Vignette = 0.12f, Bloom = 0.08f, Bokeh = 0.00f, Tint = Color.white },
            new PhotoFxPreset { Label = "Warm Photo",  Brightness = 1.01f, Contrast = 1.04f, Saturation = 1.06f, Vignette = 0.22f, Bloom = 0.08f, Bokeh = 0.00f, Tint = new Color(1.03f, 0.97f, 0.91f, 1f) },
            new PhotoFxPreset { Label = "Cool Sci-Fi", Brightness = 0.99f, Contrast = 1.10f, Saturation = 0.95f, Vignette = 0.26f, Bloom = 0.10f, Bokeh = 0.00f, Tint = new Color(0.93f, 0.97f, 1.05f, 1f) },
            new PhotoFxPreset { Label = "Soft Pastel", Brightness = 1.03f, Contrast = 0.93f, Saturation = 0.94f, Vignette = 0.08f, Bloom = 0.12f, Bokeh = 0.15f, Tint = new Color(1.01f, 1.00f, 1.01f, 1f) }
        };

        private AssetBundleManager _bundles;
        private AgaCatalog _catalog;
        private StageBackgroundLoader _stageLoader;
        private OrbitCameraController _orbitCam;
        private DemoCameraDirector _demoCam;
        private PhotoPostFx _photoFx;
        private ViewportSupersampler _supersampler;
        private BgmPlayer _bgmPlayer;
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
        private int _screenshotResMode = 1; // 0=1x Window, 1=2x, 2=4x, 3=4K (3840x2160), 4=8K (7680x4320)

        // UI state
        private bool _showUI = true;
        private DrawerTab _activeTab = DrawerTab.Parts;
        private PartCategory _selectedCategory = PartCategory.Body;
        private string _partSearch = string.Empty;
        private string _clipSearch = string.Empty;
        private int _clipFilterMode = 1; // 1 = Home (default), 3 = Battle, 5 = Demos, 4 = Skills, 2 = Hangar, 0 = All
        private int _clipSubFilter;      // Contextual sub-tab inside the active animation tab
        private bool _onlyActiveActressClips;
        private bool _hideGearSubClips = true;
        private bool _autoPairFaceHair = true;
        private bool _autoPlayDefaultHomePose = false;
        private bool _specialGfxEnabled = true;
        private float _specialGfxScale = 1.0f;
        private bool _wideDrawer;
        private int _expandedClipPackIdx = -1;

        // Direct in-viewport Actress Repositioning state
        private bool _actressMoveMode;
        private bool _draggingActressPos;
        private bool _draggingActressYaw;
        private bool _draggingActressY;
        private Vector3 _dragPlaneOffset;
        private Vector3 _dragLastMouse;
        private Vector3 _dragDownMouse;
        private bool _dragMovedSignificantly;

        // BGM list search & scroll state
        private bool _bgmPickerOpen;
        private string _bgmSearch = string.Empty;
        private readonly List<int> _filteredBgmIndices = new List<int>();
        private bool _bgmListDirty = true;
        private Vector2 _bgmPopupScroll;
        private int _bgmPopupVisFirst, _bgmPopupVisLast = -1;

        private readonly List<IndexedPart> _filteredParts = new List<IndexedPart>();
        private readonly List<VirtualPartRow> _virtualPartRows = new List<VirtualPartRow>();
        private readonly HashSet<string> _expandedActressGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _groupPartsByActress = true;
        private bool _onlyActiveActressParts;
        private int _activeAccessorySlot;
        private bool _accAdjustOpen;
        private bool _gearPaintOpen;
        private int _gearPaintTarget = 0; // 0=All (全体), 1=Shot, 2=Melee, 3=Top, 4=Btm
        private int _gearPaintChannel = 0; // 0=Color A, 1=Color B, 2=Color C, 3=Color D
        private int _gearPalettePage = 0; // 0=00-59, 1=60-119
        private bool _gearActressPaletteOpen;
        private string _gearColorSearch = string.Empty;
        private Vector2 _gearColorScroll;
        private Texture2D _whiteTex;
        private Color[] _csPaletteColors;

        private static readonly (int Id, string Name, Color Col)[] CsMetallicPresets =
        {
            (520, "Gold",     new Color(0.92f, 0.74f, 0.24f)),
            (521, "Silver",   new Color(0.84f, 0.87f, 0.91f)),
            (522, "Copper",   new Color(0.80f, 0.45f, 0.26f)),
            (523, "Gunmetal", new Color(0.28f, 0.31f, 0.36f)),
            (524, "Titanium", new Color(0.58f, 0.64f, 0.74f)),
        };

        private void EnsureCsPalette()
        {
            if (_csPaletteColors != null) return;
            _csPaletteColors = new Color[120];
            // Row 0 (00-09): AGA CS Teal + Greyscale ramp (exact layout of AGA CS Paint page 1)
            _csPaletteColors[0] = new Color(0.14f, 0.56f, 0.60f);
            for (int c = 1; c < 10; c++)
            {
                float v = Mathf.Lerp(0.18f, 0.98f, (c - 1) / 8f);
                _csPaletteColors[c] = new Color(v, v, v);
            }
            // Rows 1..11: 11 hue families x 10 value/chroma steps (dark -> vivid -> pastel -> muted -> dark)
            float[] rowHues = { 0.98f, 0.00f, 0.04f, 0.09f, 0.11f, 0.16f, 0.36f, 0.52f, 0.60f, 0.74f, 0.88f };
            float[] rowBaseSat = { 0.45f, 0.88f, 0.16f, 0.42f, 0.85f, 0.82f, 0.72f, 0.78f, 0.80f, 0.68f, 0.74f };
            float[] colVal = { 0.22f, 0.40f, 0.58f, 0.76f, 0.94f, 0.96f, 0.74f, 0.56f, 0.38f, 0.20f };
            float[] colSatMul = { 0.75f, 0.85f, 0.92f, 1.00f, 1.00f, 0.52f, 0.62f, 0.68f, 0.72f, 0.75f };
            for (int r = 0; r < 11; r++)
            {
                for (int c = 0; c < 10; c++)
                {
                    _csPaletteColors[(r + 1) * 10 + c] = Color.HSVToRGB(rowHues[r], Mathf.Clamp01(rowBaseSat[r] * colSatMul[c]), colVal[c]);
                }
            }
        }
        private int _totalCategoryParts;
        private int _visibleActressGroupCount;
        private bool _partsDirty = true;

        private readonly List<CachedClipPack> _allClipPacks = new List<CachedClipPack>();
        private readonly List<CachedClipPack> _filteredClipPacks = new List<CachedClipPack>();
        private readonly List<VirtualClipRow> _virtualClipRows = new List<VirtualClipRow>();
        private bool _clipsDirty = true;

        private string _stageSearch = string.Empty;
        private int _stageFilterMode = 1; // 1=Home, 2=Sky BG, 3=Battle, 4=Hangar, 5=Gacha, 6=Cut-ins, 7=Maps/Etc, 0=All
        private bool _groupStages = true;
        private bool _onlyActiveActressStages;
        private bool _stagePickerOpen;
        private readonly List<IndexedStage> _filteredStages = new List<IndexedStage>();
        private readonly List<VirtualStageRow> _virtualStageRows = new List<VirtualStageRow>();
        private readonly HashSet<string> _expandedStageGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _stagesDirty = true;
        private Vector2 _stageListScroll;
        private Vector2 _stagePopupScroll;
        private int _stagePopupVisFirst, _stagePopupVisLast = -1;

        // Custom Asset Folder, Display Mode & Auto-Save Scene state
        private string _customAssetPathInput = string.Empty;
        private string _activeAssetDir = string.Empty;
        private int _lastWindowedWidth = 1440;
        private int _lastWindowedHeight = 900;
        private bool _autoSaveScene = true;
        private bool _sceneSaveDirty;
        private float _sceneSaveTimer;
        private bool _isRestoringScene;

        private Vector2 _partsScroll;
        private Vector2 _clipsScroll;
        private Vector2 _faceScroll;
        private Vector2 _sceneScroll;
        private Vector2 _photoScroll;
        private int _partsVisFirst, _partsVisLast = -1;
        private int _clipsVisFirst, _clipsVisLast = -1;
        private int _stagesVisFirst, _stagesVisLast = -1;

        // Lighting, Shading Style & Photo state
        private int _shadingStyleMode; // 0 = Original AGA, 1 = Gakuen Idolmaster (学マス)
        private float _gakuShadowStrength = 0.72f;
        private float _gakuRimStrength = 0.65f;
        private float _gakuSssWarmth = 0.65f;
        private float _gakuShadowSoftness = 0.28f;
        private float _gakuShadowOffset = 0.14f;
        private int _shadowResolution; // 0 = Off, 512, 1024, 2048, 4096, 8192
        private bool _shadowSelfEnabled;
        private float _shadowCastStrength = 0.55f;
        private float _shadowDistance = 12f;
        private float _shadowBias = 0.015f;
        private float _shadowNormalBias = 0.35f;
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
        private GUIStyle _resetBtnActiveStyle;
        private GUIStyle _textFieldStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _smallLabelStyle;
        private Texture2D _panelBgTex;
        private Texture2D _btnBgTex;
        private Texture2D _btnHoverBgTex;
        private Texture2D _btnActiveBgTex;
        private Texture2D _fieldBgTex;
        private bool _stylesBuilt;

        private Rect _drawerRect;
        private Rect _timelineRect;
        private Rect _moveBarRect;
        private Rect _bgmPickerRect;
        private Rect _stagePickerRect;
        private Rect _debugLogRect;
        private bool _debugLogOpen;
        private bool _debugLogErrorsOnly;
        private Vector2 _debugLogScroll;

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
            AgaDebugLog.Initialize();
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

            bool altHeld = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            if (Input.GetKeyDown(KeyCode.F11) || (altHeld && Input.GetKeyDown(KeyCode.Return)))
                ToggleBorderlessFullscreen();

            bool typingInField = GUIUtility.keyboardControl != 0;
            if (!typingInField && Input.GetKeyDown(KeyCode.M))
                _actressMoveMode = !_actressMoveMode;
            if (_actressMoveMode && Input.GetKeyDown(KeyCode.Escape))
                _actressMoveMode = false;

            HandleActressViewportReposition();

            // Periodic debounced auto-save so scene state is preserved even if closed unexpectedly
            if (_isReady && !_isBusy && !_isRestoringScene && _autoSaveScene && _slots.Count > 0)
            {
                _sceneSaveTimer += Time.unscaledDeltaTime;
                if ((_sceneSaveDirty && _sceneSaveTimer >= 2.0f) || _sceneSaveTimer >= 12.0f)
                {
                    _sceneSaveTimer = 0f;
                    _sceneSaveDirty = false;
                    SaveSceneNow();
                }
            }
        }

        private readonly Vector4[] _actressPosBuffer = new Vector4[6];

        private void LateUpdate()
        {
            // Push active actress foot positions to 3D stage shader for GakuMas Capsule Contact AO grounding
            int count = 0;
            for (int i = 0; i < _slots.Count && count < 6; i++)
            {
                var s = _slots[i];
                if (s == null || !s.Visible || s.Assembler?.CharacterRoot == null || !s.Assembler.CharacterRoot.activeInHierarchy)
                    continue;
                Vector3 wp = s.Assembler.CharacterRoot.transform.position;
                _actressPosBuffer[count++] = new Vector4(wp.x, wp.y, wp.z, 1f);
            }
            Shader.SetGlobalFloat("_AgaActressCount", count);
            Shader.SetGlobalVectorArray("_AgaActressPos", _actressPosBuffer);

            // Sync GakuMas custom Background DOF focus distance with the live orbit camera distance
            if (_photoFx != null && _orbitCam != null)
            {
                _photoFx.FocusDistance = _orbitCam.Distance;
            }
        }

        private void MarkSceneDirty()
        {
            if (_isReady && !_isRestoringScene)
                _sceneSaveDirty = true;
        }

        private void HandleActressViewportReposition()
        {
            bool shiftHeld = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            bool moveActive = _actressMoveMode || shiftHeld;

            if (_orbitCam != null)
                _orbitCam.InputSuppressed = moveActive || _draggingActressPos || _draggingActressYaw || _draggingActressY;

            if (!moveActive && !_draggingActressPos && !_draggingActressYaw && !_draggingActressY)
                return;

            var slot = ActiveSlot;
            if (slot == null || _mainCamera == null) return;

            Vector3 mousePos = Input.mousePosition;
            Vector2 guiPos = new Vector2(mousePos.x, Screen.height - mousePos.y);
            bool overUI = IsPointerOverDrawerOrBar(guiPos);

            // Left mouse: click to select any actress in viewport, or drag on camera-aligned XZ ground plane
            if (Input.GetMouseButtonDown(0) && !overUI)
            {
                _dragDownMouse = mousePos;
                _dragLastMouse = mousePos;
                _dragMovedSignificantly = false;

                // Check if user clicked directly on another actress slot
                int hitSlot = PickActressSlotUnderMouse(mousePos);
                if (hitSlot >= 0 && hitSlot != _activeSlotIdx)
                {
                    SelectSlot(hitSlot, focusCamera: false);
                    slot = ActiveSlot;
                }

                if (slot != null && TryRaycastActressGroundPlane(mousePos, slot.Position.y, out Vector3 hitPt))
                {
                    _draggingActressPos = true;
                    _dragPlaneOffset = slot.Position - hitPt;
                }
            }
            if (Input.GetMouseButtonUp(0))
                _draggingActressPos = false;

            // Right mouse: drag horizontally to rotate actress Yaw
            if (Input.GetMouseButtonDown(1) && !overUI)
            {
                _draggingActressYaw = true;
                _dragLastMouse = mousePos;
            }
            if (Input.GetMouseButtonUp(1))
                _draggingActressYaw = false;

            // Middle mouse: drag vertically to adjust actress Y height
            if (Input.GetMouseButtonDown(2) && !overUI)
            {
                _draggingActressY = true;
                _dragLastMouse = mousePos;
            }
            if (Input.GetMouseButtonUp(2))
                _draggingActressY = false;

            Vector3 mouseDelta = mousePos - _dragLastMouse;
            _dragLastMouse = mousePos;

            if ((mousePos - _dragDownMouse).sqrMagnitude > 16f)
                _dragMovedSignificantly = true;

            bool changed = false;
            if (_draggingActressPos && _dragMovedSignificantly &&
                TryRaycastActressGroundPlane(mousePos, slot.Position.y, out Vector3 curPt))
            {
                Vector3 nextPos = curPt + _dragPlaneOffset;
                nextPos.y = slot.Position.y;
                slot.Position = nextPos;
                changed = true;
            }

            if (_draggingActressYaw && Mathf.Abs(mouseDelta.x) > 0.01f)
            {
                slot.Yaw = Mathf.Repeat(slot.Yaw - mouseDelta.x * 0.65f, 360f);
                changed = true;
            }

            if (_draggingActressY && Mathf.Abs(mouseDelta.y) > 0.01f)
            {
                float distScale = _orbitCam != null ? Mathf.Clamp(_orbitCam.Distance * 0.0025f, 0.002f, 0.02f) : 0.006f;
                slot.Position += new Vector3(0f, mouseDelta.y * distScale, 0f);
                changed = true;
            }

            if (!overUI && moveActive)
            {
                float scroll = Input.mouseScrollDelta.y;
                if (Mathf.Abs(scroll) > 0.001f)
                {
                    slot.Position += new Vector3(0f, scroll * 0.08f, 0f);
                    changed = true;
                }
            }

            if (changed)
            {
                slot.ApplyTransform();
                if (_orbitCam != null && slot.Assembler?.CharacterRoot != null)
                    _orbitCam.CharacterAnchor = slot.Assembler.CharacterRoot.transform;
            }
        }

        private bool TryRaycastActressGroundPlane(Vector3 mousePos, float planeY, out Vector3 hitPoint)
        {
            hitPoint = Vector3.zero;
            if (_mainCamera == null) return false;
            Ray ray = _mainCamera.ScreenPointToRay(mousePos);
            Plane plane = new Plane(Vector3.up, new Vector3(0f, planeY, 0f));
            if (plane.Raycast(ray, out float enter) && enter > 0.05f && enter < 200f)
            {
                hitPoint = ray.GetPoint(enter);
                return true;
            }
            return false;
        }

        private int PickActressSlotUnderMouse(Vector3 mousePos)
        {
            if (_mainCamera == null || _slots.Count == 0) return -1;
            Ray ray = _mainCamera.ScreenPointToRay(mousePos);
            int bestIdx = -1;
            float bestDist = 0.45f;

            for (int i = 0; i < _slots.Count; i++)
            {
                var s = _slots[i];
                if (!s.Visible || s.Assembler?.CharacterRoot == null) continue;
                // Sample chest/waist/head vertical segment for generous click-to-select
                Vector3 pLow = s.Position + new Vector3(0f, 0.45f, 0f);
                Vector3 pMid = s.Position + new Vector3(0f, 0.90f, 0f);
                Vector3 pTop = s.Position + new Vector3(0f, 1.35f, 0f);
                float d = Mathf.Min(
                    DistancePointToRay(pLow, ray),
                    Mathf.Min(DistancePointToRay(pMid, ray), DistancePointToRay(pTop, ray)));
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        private static float DistancePointToRay(Vector3 point, Ray ray)
        {
            float t = Vector3.Dot(point - ray.origin, ray.direction);
            if (t < 0f) return float.MaxValue;
            Vector3 closest = ray.origin + ray.direction * t;
            return Vector3.Distance(point, closest);
        }

        private void NudgeActiveActress(Vector3 cameraRelativeDelta, float yawDelta = 0f)
        {
            var slot = ActiveSlot;
            if (slot == null) return;
            if (cameraRelativeDelta.sqrMagnitude > 1e-6f && _mainCamera != null)
            {
                Vector3 fwd = _mainCamera.transform.forward;
                fwd.y = 0f;
                if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
                fwd.Normalize();
                Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;
                slot.Position += right * cameraRelativeDelta.x + Vector3.up * cameraRelativeDelta.y + fwd * cameraRelativeDelta.z;
            }
            if (Mathf.Abs(yawDelta) > 0.001f)
                slot.Yaw = Mathf.Repeat(slot.Yaw + yawDelta, 360f);
            slot.ApplyTransform();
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

            _demoCam = _mainCamera.GetComponent<DemoCameraDirector>();
            if (_demoCam == null)
                _demoCam = _mainCamera.gameObject.AddComponent<DemoCameraDirector>();
            _demoCam.Init(_mainCamera, _orbitCam);

            _supersampler = GetComponent<ViewportSupersampler>();
            if (_supersampler == null)
                _supersampler = gameObject.AddComponent<ViewportSupersampler>();
            _supersampler.Init(_mainCamera);

            _bgmPlayer = GetComponent<BgmPlayer>();
            if (_bgmPlayer == null)
                _bgmPlayer = gameObject.AddComponent<BgmPlayer>();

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
                    Shader floorSh = Shader.Find("AgaViewer/Alice_Map_01") ?? Shader.Find("Standard") ?? Shader.Find("Sprites/Default");
                    if (floorSh != null)
                    {
                        var mat = new Material(floorSh);
                        mat.color = new Color(0.18f, 0.20f, 0.24f, 1f);
                        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", new Color(0.18f, 0.20f, 0.24f, 1f));
                        if (mat.HasProperty("_AmbientColor")) mat.SetColor("_AmbientColor", Color.white);
                        if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0.2f);
                        rend.sharedMaterial = mat;
                        rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                        rend.receiveShadows = true;
                    }
                }
            }
        }

        private IEnumerator InitializeRoutine(bool forceReindex, bool tryRestoreSavedScene = true)
        {
            _isReady = false;
            _isBusy = true;
            _initProgress = 0f;

            string assetPath = AliceGearLocator.FindAssetPath();
            if (!string.IsNullOrEmpty(assetPath))
                _customAssetPathInput = assetPath;

            if (string.IsNullOrEmpty(assetPath) || !Directory.Exists(assetPath))
            {
                _activeAssetDir = string.Empty;
                _statusText = "Asset folder not found. Select your Alice Gear Aegis cache or AGA Helper decrypted folder below.";
                _isBusy = false;
                yield break;
            }

            _activeAssetDir = assetPath;
            if (forceReindex)
                AgaCatalog.ClearDiskCache();

            ClearAllSlots();
            _stageLoader?.UnloadAll();
            SyncCameraSkyboxMode();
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
            _stagesDirty = true;
            _bgmListDirty = true;

            _stageLoader = new StageBackgroundLoader(_bundles);
            if (_bgmPlayer != null)
                _bgmPlayer.Initialize(assetPath, _catalog.BgmTracks, autoPlayHomeBgm: false);

            _isReady = true;
            _isBusy = false;

            // Restore previously auto-saved scene if available and compatible with this asset folder
            SavedSceneState saved = (tryRestoreSavedScene && _autoSaveScene) ? ScenePersistence.Load() : null;
            if (saved != null && HasAnyRestorableBody(saved))
            {
                yield return RestoreSavedSceneRoutine(saved);
                yield break;
            }

            // Otherwise spawn initial Actress #1 in T-pose, or open Scene tab directly for stage-only folders
            if (_catalog.PartsByCategory.TryGetValue(PartCategory.Body, out var bodies) && bodies.Count > 0)
            {
                StartCoroutine(AddActressSlotTask(bodies[0]));
            }
            else if (_catalog.Stages.Count > 0)
            {
                _activeTab = DrawerTab.Scene;
                if (!_catalog.Stages.Any(s => MatchesStageTab(s, _stageFilterMode)))
                    _stageFilterMode = 0;
                _stagesDirty = true;
            }
        }

        private ActressSlot CreateEmptySlot()
        {
            int id = _nextSlotId++;
            var host = new GameObject($"ActressSlot_{id}");
            host.transform.SetParent(transform, false);
            var player = host.AddComponent<AvatarAnimationPlayer>();
            var assembler = new AvatarAssembler(_bundles, _catalog);
            var effectPlayer = host.AddComponent<AnimationEffectPlayer>();
            effectPlayer.Initialize(_bundles, _catalog, assembler, player);
            effectPlayer.SetEffectsEnabled(_specialGfxEnabled);
            effectPlayer.SetEffectScale(_specialGfxScale);

            var slot = new ActressSlot
            {
                Id = id,
                ControllerHost = host,
                Assembler = assembler,
                AnimPlayer = player,
                EffectPlayer = effectPlayer
            };

            assembler.OnAvatarChanged += () =>
            {
                slot.AnimPlayer.BindFaceRenderer(assembler.FaceRenderer, assembler.HomeFaceObject, assembler.BattleFaceObjects);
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
            EnsureActiveActressExpanded();
            if (_onlyActiveActressParts)
                _partsDirty = true;
            if (_onlyActiveActressClips)
                _clipsDirty = true;
            if (_onlyActiveActressStages)
                _stagesDirty = true;
        }

        private void EnsureActiveActressExpanded()
        {
            var body = ActiveSlot?.Assembler?.CurrentBody;
            if (body == null) return;
            string gk = GetPartGroupKey(body);
            if (!string.IsNullOrEmpty(gk) && _expandedActressGroups.Add(gk))
                _partsDirty = true;
        }

        private static string GetPartGroupKey(IndexedPart p)
        {
            if (p == null) return "_shared";
            if (!string.IsNullOrEmpty(p.actressId)) return p.actressId;
            if (!string.IsNullOrEmpty(p.actressName)) return p.actressName;
            return "_shared";
        }

        private static string GetPartGroupTitle(IndexedPart p)
        {
            if (p == null) return "Shared / Generic";
            if (!string.IsNullOrEmpty(p.actressName)) return p.actressName;
            if (!string.IsNullOrEmpty(p.actressId)) return $"Actress #{p.actressId}";
            return "Shared / Generic";
        }

        private static string TrimActressPrefix(IndexedPart p)
        {
            if (p == null) return string.Empty;
            if (!string.IsNullOrEmpty(p.actressName))
            {
                string prefix = p.actressName + " — ";
                if (p.displayName.StartsWith(prefix, StringComparison.Ordinal))
                    return p.displayName.Substring(prefix.Length);
                string prefixParen = p.actressName + " (";
                if (p.displayName.StartsWith(prefixParen, StringComparison.Ordinal))
                    return p.displayName.Substring(p.actressName.Length + 1);
            }
            return p.displayName;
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
                EnsureActiveActressExpanded();
                if (_autoPlayDefaultHomePose)
                    yield return PlayDefaultHomePoseInternal(slot);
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
            MarkSceneDirty();
        }

        private IEnumerator PlayDefaultHomePoseInternal(ActressSlot slot)
        {
            if (slot == null || _catalog == null || slot.Assembler == null || slot.AnimPlayer == null)
                yield break;

            string actressId = slot.Assembler.CurrentBody?.actressId;
            if (!_catalog.TryFindDefaultHomePose(actressId, out string bundleFile, out string clipPath))
                yield break;

            slot.EffectPlayer?.StopEffects();
            if (slot.AnimPlayer.AutoPairedFaceExpression)
                slot.ActiveFacePresetIdx = 0;

            yield return slot.AnimPlayer.LoadAndPlayClipAsync(_bundles, _catalog, slot.Assembler, bundleFile, clipPath, msg => _statusText = msg);
            slot.Assembler.ResetPhysics();
            slot.EffectPlayer?.OnClipPlayed(clipPath);
        }

        private IEnumerator PlayDefaultHomePoseShortcutTask()
        {
            var slot = ActiveSlot;
            if (_isBusy || slot == null) yield break;
            _isBusy = true;
            _demoCam?.StopDemoCamera();
            yield return PlayDefaultHomePoseInternal(slot);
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
            MarkSceneDirty();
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

                string packHeader = !string.IsNullOrEmpty(cb.displayName)
                    ? cb.displayName
                    : AnimationLabeler.DescribeBundleGroup(cb.groupName, cb.clipPaths);

                var pack = new CachedClipPack
                {
                    BundleFile = cb.bundleFile,
                    GroupName = cb.groupName,
                    PackHeader = packHeader,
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
                        SearchKey = info.DisplayLabel + " " + packHeader + " " + cb.groupName
                    });
                }

                _allClipPacks.Add(pack);
            }
        }

        private static bool IsEyeglassesAccessory(IndexedPart p)
        {
            if (p == null || p.category != PartCategory.Accessory) return false;
            string s = (p.displayName ?? string.Empty) + " " + (p.partId ?? string.Empty);
            return s.IndexOf("眼鏡", StringComparison.Ordinal) >= 0 ||
                   s.IndexOf("メガネ", StringComparison.Ordinal) >= 0 ||
                   s.IndexOf("めがね", StringComparison.Ordinal) >= 0 ||
                   s.IndexOf("サングラス", StringComparison.Ordinal) >= 0 ||
                   s.IndexOf("ゴーグル", StringComparison.Ordinal) >= 0 ||
                   s.IndexOf("グラス", StringComparison.Ordinal) >= 0 ||
                   s.IndexOf("アイウェア", StringComparison.Ordinal) >= 0 ||
                   s.IndexOf("モノクル", StringComparison.Ordinal) >= 0 ||
                   s.IndexOf("バイザー", StringComparison.Ordinal) >= 0 ||
                   s.IndexOf("眼帯", StringComparison.Ordinal) >= 0 ||
                   s.IndexOf("glasses", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void RebuildFilteredParts()
        {
            _filteredParts.Clear();
            _virtualPartRows.Clear();
            _totalCategoryParts = 0;
            _visibleActressGroupCount = 0;

            if (_catalog == null || !_catalog.PartsByCategory.TryGetValue(_selectedCategory, out var list))
            {
                _partsDirty = false;
                return;
            }

            bool hasSearch = !string.IsNullOrEmpty(_partSearch);
            string activeActressKey = (_onlyActiveActressParts && ActiveSlot?.Assembler?.CurrentBody != null)
                ? GetPartGroupKey(ActiveSlot.Assembler.CurrentBody)
                : null;

            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p.isOptionalPart) continue;
                _totalCategoryParts++;

                if (activeActressKey != null)
                {
                    string gk = GetPartGroupKey(p);
                    if (!string.Equals(gk, activeActressKey, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                if (!hasSearch ||
                    p.displayName.IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    p.partId.IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (!string.IsNullOrEmpty(p.actressName) && p.actressName.IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    _filteredParts.Add(p);
                }
            }

            if (!_groupPartsByActress)
            {
                if (_selectedCategory == PartCategory.Accessory)
                {
                    string curAct = ActiveSlot?.Assembler?.CurrentBody?.actressId ?? string.Empty;
                    _filteredParts.Sort((a, b) =>
                    {
                        bool aCur = !string.IsNullOrEmpty(curAct) && string.Equals(a.actressId, curAct, StringComparison.OrdinalIgnoreCase);
                        bool bCur = !string.IsNullOrEmpty(curAct) && string.Equals(b.actressId, curAct, StringComparison.OrdinalIgnoreCase);
                        if (aCur != bCur) return aCur ? -1 : 1;
                        bool aHas = !string.IsNullOrEmpty(a.actressId);
                        bool bHas = !string.IsNullOrEmpty(b.actressId);
                        if (aHas != bHas) return aHas ? -1 : 1;
                        if (aHas)
                        {
                            int cmpA = string.Compare(a.actressId, b.actressId, StringComparison.OrdinalIgnoreCase);
                            if (cmpA != 0) return cmpA;
                        }
                        return string.Compare(a.partId, b.partId, StringComparison.OrdinalIgnoreCase);
                    });
                }

                for (int i = 0; i < _filteredParts.Count; i++)
                {
                    var p = _filteredParts[i];
                    _virtualPartRows.Add(new VirtualPartRow
                    {
                        IsHeader = false,
                        Label = p.displayName,
                        Part = p
                    });
                }
                _partsDirty = false;
                return;
            }

            // Group parts cleanly under collapsible Actress tabs (with dedicated Eyeglasses group under Acc)
            var groups = new Dictionary<string, (string title, List<IndexedPart> items)>(StringComparer.OrdinalIgnoreCase);
            var orderedKeys = new List<string>();
            for (int i = 0; i < _filteredParts.Count; i++)
            {
                var p = _filteredParts[i];
                bool isGlasses = _selectedCategory == PartCategory.Accessory && IsEyeglassesAccessory(p);
                string gk = isGlasses ? "_eyeglasses" : GetPartGroupKey(p);
                if (!groups.TryGetValue(gk, out var bucket))
                {
                    string title = isGlasses ? "★ Eyeglasses / 眼鏡" : GetPartGroupTitle(p);
                    bucket = (title, new List<IndexedPart>());
                    groups[gk] = bucket;
                    orderedKeys.Add(gk);
                }
                bucket.items.Add(p);
            }

            // Sort actress groups cleanly: Eyeglasses & Active Actress first (for Acc), then other Actress groups, Shared / Generic at bottom
            string curActGroup = (_selectedCategory == PartCategory.Accessory && ActiveSlot?.Assembler?.CurrentBody != null)
                ? GetPartGroupKey(ActiveSlot.Assembler.CurrentBody)
                : null;
            orderedKeys.Sort((a, b) =>
            {
                bool aEye = string.Equals(a, "_eyeglasses", StringComparison.OrdinalIgnoreCase);
                bool bEye = string.Equals(b, "_eyeglasses", StringComparison.OrdinalIgnoreCase);
                if (aEye != bEye) return aEye ? -1 : 1;
                if (curActGroup != null)
                {
                    bool aCur = string.Equals(a, curActGroup, StringComparison.OrdinalIgnoreCase);
                    bool bCur = string.Equals(b, curActGroup, StringComparison.OrdinalIgnoreCase);
                    if (aCur != bCur) return aCur ? -1 : 1;
                }
                bool aShared = string.Equals(a, "_shared", StringComparison.OrdinalIgnoreCase);
                bool bShared = string.Equals(b, "_shared", StringComparison.OrdinalIgnoreCase);
                if (aShared != bShared) return aShared ? 1 : -1;
                return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            });

            _visibleActressGroupCount = orderedKeys.Count;
            bool autoExpandAll = hasSearch || activeActressKey != null || orderedKeys.Count == 1;

            for (int g = 0; g < orderedKeys.Count; g++)
            {
                string gk = orderedKeys[g];
                var bucket = groups[gk];
                bool expanded = autoExpandAll || _expandedActressGroups.Contains(gk);

                _virtualPartRows.Add(new VirtualPartRow
                {
                    IsHeader = true,
                    GroupKey = gk,
                    IsExpanded = expanded,
                    Label = $"{(expanded ? "▼ " : "▶ ")}{bucket.title} ({bucket.items.Count})"
                });

                if (expanded)
                {
                    for (int k = 0; k < bucket.items.Count; k++)
                    {
                        var p = bucket.items[k];
                        _virtualPartRows.Add(new VirtualPartRow
                        {
                            IsHeader = false,
                            GroupKey = gk,
                            Label = "   • " + TrimActressPrefix(p),
                            Part = p
                        });
                    }
                }
            }

            _partsDirty = false;
        }

        private void RebuildFilteredClips()
        {
            _filteredClipPacks.Clear();
            _virtualClipRows.Clear();
            bool hasSearch = !string.IsNullOrEmpty(_clipSearch);

            string activeActressName = null;
            string activeActressId = null;
            if (_onlyActiveActressClips && ActiveSlot?.Assembler?.CurrentBody != null)
            {
                activeActressName = ActiveSlot.Assembler.CurrentBody.actressName;
                activeActressId = ActiveSlot.Assembler.CurrentBody.actressId;
            }

            for (int i = 0; i < _allClipPacks.Count; i++)
            {
                var pack = _allClipPacks[i];
                pack.VisibleClips.Clear();

                for (int c = 0; c < pack.Clips.Count; c++)
                {
                    var entry = pack.Clips[c];
                    if (_hideGearSubClips && entry.Info.IsGearSubClip) continue;
                    if (!MatchesAnimFilter(entry.Info.Category)) continue;
                    if (!MatchesAnimSubFilter(entry)) continue;
                    if (_onlyActiveActressClips && (!string.IsNullOrEmpty(activeActressName) || !string.IsNullOrEmpty(activeActressId)))
                    {
                        bool matchName = !string.IsNullOrEmpty(activeActressName) &&
                            entry.SearchKey.IndexOf(activeActressName, StringComparison.OrdinalIgnoreCase) >= 0;
                        bool matchId = !string.IsNullOrEmpty(activeActressId) &&
                            entry.Info.RawName.IndexOf("_" + activeActressId + "_", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!matchName && !matchId)
                            continue;
                    }
                    if (hasSearch && entry.SearchKey.IndexOf(_clipSearch, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    pack.VisibleClips.Add(entry);
                }

                if (pack.VisibleClips.Count > 0)
                    _filteredClipPacks.Add(pack);
            }

            if (_expandedClipPackIdx >= _filteredClipPacks.Count)
                _expandedClipPackIdx = -1;

            bool autoExpandPack = hasSearch || _onlyActiveActressClips || _filteredClipPacks.Count == 1;

            for (int i = 0; i < _filteredClipPacks.Count; i++)
            {
                var pack = _filteredClipPacks[i];
                if (pack.IsSingle)
                {
                    _virtualClipRows.Add(new VirtualClipRow
                    {
                        IsPackHeader = false,
                        PackIndex = i,
                        Entry = pack.VisibleClips[0]
                    });
                }
                else
                {
                    bool expanded = autoExpandPack || _expandedClipPackIdx == i;
                    _virtualClipRows.Add(new VirtualClipRow
                    {
                        IsPackHeader = true,
                        PackIndex = i,
                        IsExpanded = expanded,
                        HeaderLabel = (expanded ? "▼ " : "▶ ") + pack.PackHeader + $" [{pack.VisibleClips.Count}]"
                    });
                    if (expanded)
                    {
                        for (int c = 0; c < pack.VisibleClips.Count; c++)
                        {
                            _virtualClipRows.Add(new VirtualClipRow
                            {
                                IsPackHeader = false,
                                PackIndex = i,
                                Entry = pack.VisibleClips[c]
                            });
                        }
                    }
                }
            }

            _clipsDirty = false;
        }

        private bool MatchesAnimSubFilter(CachedClipEntry entry)
        {
            if (_clipSubFilter == 0 || entry == null) return true;
            string raw = (entry.Info.RawName ?? string.Empty).ToLowerInvariant();
            string lbl = (entry.Info.DisplayLabel ?? string.Empty).ToLowerInvariant();

            switch (_clipFilterMode)
            {
                case 1: // Home: 1=Idle/Poses, 2=Reactions(Entry), 3=Loops
                    if (_clipSubFilter == 1)
                        return raw.StartsWith("anim_n01_") || raw.StartsWith("anim_o01_") || raw.StartsWith("anim_p01_") || raw.StartsWith("anim_q01_") || lbl.Contains("idle") || lbl.Contains("stand");
                    if (_clipSubFilter == 2)
                        return (raw.StartsWith("anim_n") && !raw.StartsWith("anim_n01_")) || (raw.StartsWith("anim_p") && !raw.StartsWith("anim_p01_"));
                    if (_clipSubFilter == 3)
                        return raw.StartsWith("anim_o") || raw.StartsWith("anim_q") || lbl.Contains("loop");
                    return true;

                case 3: // Battle: 1=Shot, 2=Melee, 3=Move/Stance
                    if (_clipSubFilter == 1)
                        return raw.StartsWith("anim_a") || raw.StartsWith("anim_b0") || raw.StartsWith("anim_b1") || lbl.Contains("shot") || lbl.Contains("rifle") || lbl.Contains("bazooka") || lbl.Contains("sniper") || lbl.Contains("fire");
                    if (_clipSubFilter == 2)
                        return raw.StartsWith("anim_d") || lbl.Contains("melee") || lbl.Contains("slash") || lbl.Contains("sword") || lbl.Contains("hammer") || lbl.Contains("lance") || lbl.Contains("combo");
                    if (_clipSubFilter == 3)
                        return entry.Info.Category == AnimCategory.BattleMove || raw.StartsWith("anim_c") || raw.StartsWith("anim_m") || lbl.Contains("stance") || lbl.Contains("dash") || lbl.Contains("step") || lbl.Contains("idle");
                    return true;

                case 5: // Demos: 1=Intro, 2=Win, 3=Victory Loop
                    if (_clipSubFilter == 1) return entry.Info.IsBattleIntro;
                    if (_clipSubFilter == 2) return entry.Info.IsBattleWin && !raw.StartsWith("anim_b32") && !raw.StartsWith("anim_b33") && !raw.StartsWith("anim_b34");
                    if (_clipSubFilter == 3) return raw.StartsWith("anim_b32") || raw.StartsWith("anim_b33") || raw.StartsWith("anim_b34") || lbl.Contains("loop");
                    return true;

                case 4: // Skills: 1=SP Skills, 2=Gear / Counter
                    if (_clipSubFilter == 1) return raw.Contains("sp") || entry.SearchKey.IndexOf("SP", StringComparison.OrdinalIgnoreCase) >= 0 || raw.StartsWith("anim_e");
                    if (_clipSubFilter == 2) return raw.StartsWith("anim_f") || raw.StartsWith("anim_s") || lbl.Contains("gear") || lbl.Contains("special");
                    return true;

                case 2: // Hangar: 1=Idle/Pose, 2=Action/Inspect
                    if (_clipSubFilter == 1) return lbl.Contains("idle") || lbl.Contains("stand") || raw.StartsWith("anim_h01") || raw.StartsWith("anim_h02");
                    if (_clipSubFilter == 2) return !(lbl.Contains("idle") || lbl.Contains("stand") || raw.StartsWith("anim_h01") || raw.StartsWith("anim_h02"));
                    return true;

                default:
                    return true;
            }
        }

        private void RebuildFilteredBgmList()
        {
            _filteredBgmIndices.Clear();
            if (_catalog != null && _catalog.BgmTracks != null)
            {
                bool hasSearch = !string.IsNullOrEmpty(_bgmSearch);
                for (int i = 0; i < _catalog.BgmTracks.Count; i++)
                {
                    var tr = _catalog.BgmTracks[i];
                    if (!hasSearch ||
                        tr.displayName.IndexOf(_bgmSearch, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        tr.fileName.IndexOf(_bgmSearch, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _filteredBgmIndices.Add(i);
                    }
                }
            }
            _bgmListDirty = false;
        }

        private void RebuildFilteredStages()
        {
            _filteredStages.Clear();
            _virtualStageRows.Clear();
            if (_catalog == null || _catalog.Stages == null)
            {
                _stagesDirty = false;
                return;
            }

            bool hasSearch = !string.IsNullOrEmpty(_stageSearch);
            string activeActressName = (_onlyActiveActressStages && ActiveSlot?.Assembler?.CurrentBody != null)
                ? ActiveSlot.Assembler.CurrentBody.actressName
                : null;
            string activeActressId = (_onlyActiveActressStages && ActiveSlot?.Assembler?.CurrentBody != null)
                ? ActiveSlot.Assembler.CurrentBody.actressId
                : null;

            for (int i = 0; i < _catalog.Stages.Count; i++)
            {
                var stg = _catalog.Stages[i];
                if (!MatchesStageTab(stg, _stageFilterMode))
                    continue;

                if (_onlyActiveActressStages && (!string.IsNullOrEmpty(activeActressName) || !string.IsNullOrEmpty(activeActressId)))
                {
                    bool hitName = !string.IsNullOrEmpty(activeActressName) &&
                        stg.displayName.IndexOf(activeActressName, StringComparison.OrdinalIgnoreCase) >= 0;
                    bool hitId = !string.IsNullOrEmpty(activeActressId) &&
                        stg.stageId.IndexOf("_" + activeActressId + "_", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!hitName && !hitId)
                        continue;
                }

                if (hasSearch &&
                    stg.displayName.IndexOf(_stageSearch, StringComparison.OrdinalIgnoreCase) < 0 &&
                    stg.stageId.IndexOf(_stageSearch, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                _filteredStages.Add(stg);
            }

            // Build flat or collapsible grouped rows for much cleaner stage selection
            if (!_groupStages || _filteredStages.Count <= 12)
            {
                for (int i = 0; i < _filteredStages.Count; i++)
                {
                    var s = _filteredStages[i];
                    _virtualStageRows.Add(new VirtualStageRow
                    {
                        IsHeader = false,
                        Label = FormatCleanStageItemLabel(s, grouped: false),
                        Stage = s
                    });
                }
                _stagesDirty = false;
                return;
            }

            var groups = new Dictionary<string, (string title, List<IndexedStage> items)>(StringComparer.OrdinalIgnoreCase);
            var orderedKeys = new List<string>();
            for (int i = 0; i < _filteredStages.Count; i++)
            {
                var s = _filteredStages[i];
                GetStageGroupInfo(s, out string gKey, out string gTitle);
                if (!groups.TryGetValue(gKey, out var bucket))
                {
                    bucket = (gTitle, new List<IndexedStage>());
                    groups[gKey] = bucket;
                    orderedKeys.Add(gKey);
                }
                bucket.items.Add(s);
            }

            bool autoExpand = hasSearch || _onlyActiveActressStages || orderedKeys.Count <= 3;
            for (int g = 0; g < orderedKeys.Count; g++)
            {
                string gk = orderedKeys[g];
                var bucket = groups[gk];
                if (bucket.items.Count == 1)
                {
                    var only = bucket.items[0];
                    _virtualStageRows.Add(new VirtualStageRow
                    {
                        IsHeader = false,
                        GroupKey = gk,
                        Label = FormatCleanStageItemLabel(only, grouped: false),
                        Stage = only
                    });
                    continue;
                }

                bool expanded = autoExpand || _expandedStageGroups.Contains(gk);
                _virtualStageRows.Add(new VirtualStageRow
                {
                    IsHeader = true,
                    GroupKey = gk,
                    IsExpanded = expanded,
                    Label = $"{(expanded ? "▼ " : "▶ ")}{bucket.title} ({bucket.items.Count})"
                });
                if (expanded)
                {
                    for (int k = 0; k < bucket.items.Count; k++)
                    {
                        var item = bucket.items[k];
                        _virtualStageRows.Add(new VirtualStageRow
                        {
                            IsHeader = false,
                            GroupKey = gk,
                            Label = "   • " + FormatCleanStageItemLabel(item, grouped: true),
                            Stage = item
                        });
                    }
                }
            }

            _stagesDirty = false;
        }

        private static bool MatchesStageTab(IndexedStage stg, int mode)
        {
            if (stg == null) return false;
            string id = (stg.stageId ?? string.Empty).ToLowerInvariant();
            switch (mode)
            {
                case 1: // Home Rooms ONLY (hstg1_*)
                    return stg.category == StageCategory.HomeRoom;
                case 2: // Sky Domes ONLY (bg1_*)
                    return stg.category == StageCategory.HomeBg;
                case 3: // Battle Arenas (stg0_*, stg1_*)
                    return stg.category == StageCategory.BattleStage;
                case 4: // Hangar / Fitting / UI Rooms
                    return stg.category == StageCategory.HangarOrUi || id.StartsWith("bg_accessory") || id.StartsWith("homebg");
                case 5: // Gacha Stages (gch_*, cut_gacha_001/101, chanceup)
                    return stg.category == StageCategory.GachaStage &&
                           (id.StartsWith("gch") || id == "chanceup" || (id.StartsWith("cut_gacha_") && !id.StartsWith("cut_gacha_chr_")));
                case 6: // Actress Scout Cut-in Scenes (cut_gacha_chr_*)
                    return id.StartsWith("cut_gacha_chr_");
                case 7: // Tactical Quest Maps & Other
                    return id.StartsWith("qmap") ||
                           (stg.category == StageCategory.GachaStage &&
                            !id.StartsWith("gch") && !id.StartsWith("cut_gacha_") && !id.StartsWith("bg_accessory") &&
                            !id.StartsWith("homebg") && id != "chanceup");
                default: // 0 = All
                    return true;
            }
        }

        private static void GetStageGroupInfo(IndexedStage s, out string key, out string title)
        {
            string id = s.stageId ?? string.Empty;
            string lower = id.ToLowerInvariant();
            string[] segs = id.Split('_');

            if (s.category == StageCategory.HomeRoom && segs.Length >= 2)
            {
                bool isMirrorRoom = lower.StartsWith("dstg");
                key = (isMirrorRoom ? "mirror_" : "home_") + segs[1];
                string baseName = StripStageTag(s.displayName);
                int paren = baseName.IndexOf(" (", StringComparison.Ordinal);
                if (paren > 0) baseName = baseName.Substring(0, paren).Trim();
                title = isMirrorRoom ? $"Mirror {baseName} #{segs[1]}" : $"{baseName} #{segs[1]}";
                return;
            }
            if (s.category == StageCategory.HomeBg && segs.Length >= 2)
            {
                key = "sky_" + segs[1];
                string baseName = StripStageTag(s.displayName);
                int paren = baseName.LastIndexOf(" (", StringComparison.Ordinal);
                if (paren > 0) baseName = baseName.Substring(0, paren).Trim();
                title = $"{baseName} (bg1_{segs[1]})";
                return;
            }
            if (s.category == StageCategory.BattleStage && segs.Length >= 2)
            {
                key = "btl_" + segs[1];
                string baseName = StripStageTag(s.displayName);
                int areaIdx = baseName.IndexOf(" Area ", StringComparison.OrdinalIgnoreCase);
                if (areaIdx > 0) baseName = baseName.Substring(0, areaIdx).Trim();
                title = $"Sector #{segs[1]}: {baseName}";
                return;
            }
            if (lower.StartsWith("cut_gacha_chr_") && segs.Length >= 4)
            {
                key = "cut_" + segs[3];
                string clean = StripStageTag(s.displayName);
                int scoutIdx = clean.IndexOf(" Scout Cut-in", StringComparison.OrdinalIgnoreCase);
                title = scoutIdx > 0 ? clean.Substring(0, scoutIdx).Trim() : $"Actress #{segs[3]}";
                return;
            }
            if (lower.StartsWith("gch_") && segs.Length >= 2)
            {
                key = "gch_" + segs[1];
                title = $"Gacha Stage ({segs[0]}_{segs[1]})";
                return;
            }

            key = "cat_" + s.category;
            title = s.category.ToString();
        }

        private static string StripStageTag(string displayName)
        {
            if (string.IsNullOrEmpty(displayName)) return string.Empty;
            if (displayName.StartsWith("["))
            {
                int close = displayName.IndexOf(']');
                if (close > 0 && close + 1 < displayName.Length)
                    return displayName.Substring(close + 1).Trim();
            }
            return displayName;
        }

        private static string FormatCleanStageItemLabel(IndexedStage s, bool grouped)
        {
            string clean = StripStageTag(s.displayName);
            string[] segs = (s.stageId ?? string.Empty).Split('_');

            if (s.category == StageCategory.HomeRoom && segs.Length >= 3)
            {
                string timeLabel = segs[2] == "01" ? "Day"
                                 : segs[2] == "02" ? "Evening / Night"
                                 : segs[2] == "03" ? "Late Night"
                                 : $"Variant {segs[2]}";
                bool isMirrorRoom = (s.stageId ?? string.Empty).StartsWith("dstg", StringComparison.OrdinalIgnoreCase);
                string roomPrefix = isMirrorRoom ? $"Mirror Room #{segs[1]}" : $"Room #{segs[1]}";
                return grouped
                    ? $"{timeLabel} ({s.stageId})"
                    : $"{roomPrefix} — {timeLabel} ({s.stageId})";
            }
            if (grouped && s.category == StageCategory.BattleStage && segs.Length >= 3)
            {
                string areaNum = segs[2].TrimStart('0');
                if (string.IsNullOrEmpty(areaNum)) areaNum = "0";
                return $"Area {areaNum} ({s.stageId})";
            }
            if (grouped && (s.stageId ?? string.Empty).StartsWith("cut_gacha_chr_", StringComparison.OrdinalIgnoreCase) && segs.Length >= 5)
            {
                return $"Scout Cut-in #{segs[4]} ({s.stageId})";
            }
            return clean;
        }

        private void LoadQuickStage(params string[] prefixes)
        {
            if (_catalog == null || _catalog.Stages == null || prefixes == null) return;
            for (int i = 0; i < prefixes.Length; i++)
            {
                string pfx = prefixes[i];
                if (string.IsNullOrEmpty(pfx)) continue;
                var hit = _catalog.Stages.FirstOrDefault(s =>
                    s != null && s.stageId != null && s.stageId.StartsWith(pfx, StringComparison.OrdinalIgnoreCase));
                if (hit != null)
                {
                    StartCoroutine(LoadStageTask(hit));
                    return;
                }
            }
            _statusText = $"Stage '{prefixes[0]}' not found in current asset folder.";
        }

        private void ToggleBorderlessFullscreen()
        {
            if (Screen.fullScreenMode == FullScreenMode.FullScreenWindow)
                SetDisplayMode(FullScreenMode.Windowed);
            else
                SetDisplayMode(FullScreenMode.FullScreenWindow);
        }

        private void SetDisplayMode(FullScreenMode targetMode)
        {
            if (Screen.fullScreenMode == FullScreenMode.Windowed && targetMode != FullScreenMode.Windowed)
            {
                if (Screen.width >= 640 && Screen.height >= 480)
                {
                    _lastWindowedWidth = Screen.width;
                    _lastWindowedHeight = Screen.height;
                }
            }

            if (targetMode == FullScreenMode.FullScreenWindow || targetMode == FullScreenMode.ExclusiveFullScreen)
            {
                int w = Display.main != null && Display.main.systemWidth > 0 ? Display.main.systemWidth : Screen.currentResolution.width;
                int h = Display.main != null && Display.main.systemHeight > 0 ? Display.main.systemHeight : Screen.currentResolution.height;
                Screen.SetResolution(w, h, targetMode);
                _statusText = targetMode == FullScreenMode.FullScreenWindow
                    ? $"Display: Borderless Fullscreen ({w}×{h}) — press F11 to exit"
                    : $"Display: Exclusive Fullscreen ({w}×{h}) — press F11 to exit";
            }
            else
            {
                int maxW = Display.main != null && Display.main.systemWidth > 0 ? Display.main.systemWidth : 1920;
                int maxH = Display.main != null && Display.main.systemHeight > 0 ? Display.main.systemHeight : 1080;
                int w = Mathf.Clamp(_lastWindowedWidth, 800, maxW);
                int h = Mathf.Clamp(_lastWindowedHeight, 600, maxH);
                Screen.SetResolution(w, h, FullScreenMode.Windowed);
                _statusText = $"Display: Windowed ({w}×{h})";
            }
        }

        private void ApplyCustomAssetFolder(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                _statusText = "Enter or browse to a valid asset folder first.";
                return;
            }
            string clean = folderPath.Trim().Trim('"');
            if (!Directory.Exists(clean))
            {
                _statusText = $"Folder does not exist: {clean}";
                return;
            }
            _customAssetPathInput = clean;
            AliceGearLocator.SetAssetPath(clean);
            StartCoroutine(InitializeRoutine(forceReindex: false, tryRestoreSavedScene: true));
        }

        private bool HasAnyRestorableBody(SavedSceneState state)
        {
            if (state == null || state.slots == null || _catalog == null) return false;
            for (int i = 0; i < state.slots.Count; i++)
            {
                string bid = state.slots[i]?.bodyPartId;
                if (!string.IsNullOrEmpty(bid) && _catalog.PartById.ContainsKey(bid))
                    return true;
            }
            return false;
        }

        private void SaveSceneNow()
        {
            if (!_isReady || _slots.Count == 0) return;

            var state = new SavedSceneState
            {
                assetDir = _activeAssetDir,
                activeSlotIdx = _activeSlotIdx,
                stageId = _stageLoader?.CurrentStage?.stageId ?? string.Empty,
                skyBgId = _stageLoader?.CurrentSkyBg?.stageId ?? string.Empty,
                stageOffset = _stageLoader != null ? _stageLoader.StageOffset : Vector3.zero,
                stageYaw = _stageLoader != null ? _stageLoader.Yaw : 0f,
                stageScale = _stageLoader != null ? _stageLoader.Scale : 1f,
                studioFloorVisible = _floorObj != null && _floorObj.activeSelf,
                bgPreset = _bgPreset,

                camTarget = _orbitCam != null ? _orbitCam.Target : new Vector3(0f, 0.85f, 0f),
                camDistance = _orbitCam != null ? _orbitCam.Distance : 2.6f,
                camYaw = _orbitCam != null ? _orbitCam.Yaw : 180f,
                camPitch = _orbitCam != null ? _orbitCam.Pitch : 8f,
                camRoll = _orbitCam != null ? _orbitCam.Roll : 0f,
                camFov = _cameraFov,

                lightPresetIdx = _lightPresetIdx,
                ambientColor = _agaAmbientColor,
                fillLight = _agaFillLight,
                rimScale = _agaRimScale,
                toonBrightness = _toonBrightness,
                outlineScale = _outlineScale,
                cheekBlush = _cheekBlush,
                forceOpaqueGear = _forceOpaqueGear,
                lightYaw = _lightYaw,
                lightPitch = _lightPitch,
                lightIntensity = _lightIntensity,
                sceneAmbient = _sceneAmbient,

                shadingStyleMode = _shadingStyleMode,
                gakuShadowStrength = _gakuShadowStrength,
                gakuRimStrength = _gakuRimStrength,
                gakuSssWarmth = _gakuSssWarmth,
                gakuShadowSoftness = _gakuShadowSoftness,
                gakuShadowOffset = _gakuShadowOffset,
                shadowResolution = _shadowResolution,
                shadowSelfEnabled = _shadowSelfEnabled,
                shadowCastStrength = _shadowCastStrength,
                shadowDistance = _shadowDistance,
                shadowBias = _shadowBias,
                shadowNormalBias = _shadowNormalBias,

                fxPresetIdx = _fxPresetIdx,
                photoBrightness = _photoFx != null ? _photoFx.Brightness : 1f,
                photoContrast = _photoFx != null ? _photoFx.Contrast : 1f,
                photoSaturation = _photoFx != null ? _photoFx.Saturation : 1f,
                photoVignette = _photoFx != null ? _photoFx.Vignette : 0f,
                photoBloom = _photoFx != null ? _photoFx.Bloom : 0f,
                photoBokeh = _photoFx != null ? _photoFx.BackgroundBokeh : 0f,
                photoTint = _photoFx != null ? _photoFx.Tint : Color.white,

                physicsEnabled = PhysBone.Body.GlobalPhysicsEnabled,
                specialGfxEnabled = _specialGfxEnabled,
                specialGfxScale = _specialGfxScale,

                bgmTrackId = _bgmPlayer?.CurrentTrack?.fileName ?? string.Empty,
                bgmVolume = _bgmPlayer != null ? _bgmPlayer.Volume : 0.35f,
                bgmMuted = _bgmPlayer != null && _bgmPlayer.Muted
            };

            for (int i = 0; i < _slots.Count; i++)
            {
                var s = _slots[i];
                var asm = s.Assembler;
                if (asm?.CurrentBody == null) continue;

                var savedSlot = new SavedActressSlot
                {
                    bodyPartId = asm.CurrentBody?.partId ?? string.Empty,
                    facePartId = asm.CurrentFace?.partId ?? string.Empty,
                    hairPartId = asm.CurrentHair?.partId ?? string.Empty,
                    topGearPartId = asm.CurrentTopGear?.partId ?? string.Empty,
                    bottomGearPartId = asm.CurrentBottomGear?.partId ?? string.Empty,
                    shotWeaponPartId = asm.CurrentShotWeapon?.partId ?? string.Empty,
                    meleeWeaponPartId = asm.CurrentMeleeWeapon?.partId ?? string.Empty,
                    accessoryPartId = asm.GetAccessorySlot(0)?.partId ?? string.Empty,
                    accessoryPartIds = new[]
                    {
                        asm.GetAccessorySlot(0)?.partId ?? string.Empty,
                        asm.GetAccessorySlot(1)?.partId ?? string.Empty,
                        asm.GetAccessorySlot(2)?.partId ?? string.Empty,
                        asm.GetAccessorySlot(3)?.partId ?? string.Empty
                    },

                    displayMode = (int)asm.DisplayMode,
                    useBlendShapeFaceInBattle = asm.UseBlendShapeFaceInBattle,
                    showGearSkillProps = asm.ShowGearSkillProps,
                    topGearOpen = asm.TopGearOpen,
                    bottomGearOpen = asm.BottomGearOpen,

                    position = s.Position,
                    defaultPosition = s.DefaultPosition,
                    yaw = s.Yaw,
                    defaultYaw = s.DefaultYaw,
                    visible = s.Visible,
                    lookAtEnabled = s.LookAtEnabled,
                    lookAtWeight = s.LookAtWeight,
                    assignedSpotIndex = s.AssignedSpotIndex,

                    clipBundleFile = s.AnimPlayer?.CurrentClipBundleFile ?? string.Empty,
                    clipAssetPath = s.AnimPlayer?.CurrentClipAssetPath ?? string.Empty,
                    clipLoop = s.AnimPlayer == null || s.AnimPlayer.Loop,
                    clipSpeed = s.AnimPlayer != null ? s.AnimPlayer.PlaybackSpeed : 1f,
                    clipPlaying = s.AnimPlayer == null || s.AnimPlayer.IsPlaying,
                    activeFacePresetIdx = s.ActiveFacePresetIdx
                };

                if (s.AnimPlayer != null && s.AnimPlayer.BlendShapeOverrides != null &&
                    asm.FaceRenderer != null && asm.FaceRenderer.sharedMesh != null)
                {
                    var mesh = asm.FaceRenderer.sharedMesh;
                    foreach (var kv in s.AnimPlayer.BlendShapeOverrides)
                    {
                        if (kv.Key >= 0 && kv.Key < mesh.blendShapeCount)
                        {
                            savedSlot.blendShapes.Add(new SavedBlendShape
                            {
                                name = mesh.GetBlendShapeName(kv.Key),
                                weight = kv.Value
                            });
                        }
                    }
                }

                state.slots.Add(savedSlot);
            }

            if (state.slots.Count > 0)
                ScenePersistence.Save(state);
        }

        private IEnumerator RestoreSavedSceneRoutine(SavedSceneState state)
        {
            _isRestoringScene = true;
            _isBusy = true;
            _statusText = $"Restoring previous scene ({state.slots.Count} actress(es))...";

            // 1. Restore lighting, Post-FX, physics, FX scale, backdrop, and BGM selection (no auto-play)
            _lightPresetIdx = Mathf.Clamp(state.lightPresetIdx, 0, LightPresets.Length - 1);
            _agaAmbientColor = state.ambientColor;
            _agaFillLight = state.fillLight;
            _agaRimScale = state.rimScale;
            _toonBrightness = state.toonBrightness;
            _outlineScale = state.outlineScale;
            _cheekBlush = state.cheekBlush;
            _forceOpaqueGear = state.forceOpaqueGear;
            _lightYaw = state.lightYaw;
            _lightPitch = state.lightPitch;
            _lightIntensity = state.lightIntensity;
            _sceneAmbient = state.sceneAmbient;
            ApplyLighting();

            _shadingStyleMode = Mathf.Clamp(state.shadingStyleMode, 0, 1);
            _gakuShadowStrength = state.gakuShadowStrength > 0.001f ? state.gakuShadowStrength : 0.72f;
            _gakuRimStrength = state.gakuRimStrength > 0.001f ? state.gakuRimStrength : 0.65f;
            _gakuSssWarmth = state.gakuSssWarmth > 0.001f ? state.gakuSssWarmth : 0.65f;
            _gakuShadowSoftness = state.gakuShadowSoftness > 0.005f ? Mathf.Clamp(state.gakuShadowSoftness, 0.02f, 0.65f) : 0.28f;
            _gakuShadowOffset = Mathf.Clamp(state.gakuShadowOffset, -0.25f, 0.45f);
            if (Mathf.Approximately(_gakuShadowOffset, 0f) && state.gakuShadowSoftness <= 0.005f) _gakuShadowOffset = 0.14f;
            _shadowResolution = Mathf.Clamp(state.shadowResolution, 0, 8192);
            _shadowSelfEnabled = state.shadowSelfEnabled;
            _shadowCastStrength = state.shadowCastStrength > 0.001f ? Mathf.Clamp01(state.shadowCastStrength) : 0.55f;
            _shadowDistance = state.shadowDistance > 1f ? Mathf.Clamp(state.shadowDistance, 4f, 50f) : 12f;
            _shadowBias = state.shadowBias > 0.0001f ? Mathf.Clamp(state.shadowBias, 0f, 0.1f) : 0.015f;
            _shadowNormalBias = state.shadowNormalBias > 0.0001f ? Mathf.Clamp(state.shadowNormalBias, 0f, 1.5f) : 0.35f;
            ApplyLighting();

            if (_photoFx != null)
            {
                _fxPresetIdx = Mathf.Clamp(state.fxPresetIdx, 0, FxPresets.Length - 1);
                _photoFx.Brightness = state.photoBrightness;
                _photoFx.Contrast = state.photoContrast;
                _photoFx.Saturation = state.photoSaturation;
                _photoFx.Vignette = state.photoVignette;
                _photoFx.Bloom = state.photoBloom;
                _photoFx.BackgroundBokeh = Mathf.Clamp01(state.photoBokeh);
                _photoFx.Tint = state.photoTint;
            }

            PhysBone.Body.GlobalPhysicsEnabled = state.physicsEnabled;
            _specialGfxEnabled = state.specialGfxEnabled;
            _specialGfxScale = Mathf.Clamp(state.specialGfxScale > 0.05f ? state.specialGfxScale : 1f, 0.1f, 3f);

            _bgPreset = Mathf.Clamp(state.bgPreset, 0, BgPresets.Length - 1);
            if (_mainCamera != null)
            {
                _mainCamera.backgroundColor = BgPresets[_bgPreset];
                _cameraFov = Mathf.Clamp(state.camFov > 5f ? state.camFov : 35f, 15f, 75f);
                _mainCamera.fieldOfView = _cameraFov;
            }

            if (_bgmPlayer != null)
            {
                _bgmPlayer.Volume = state.bgmVolume;
                _bgmPlayer.Muted = state.bgmMuted;
                if (!string.IsNullOrEmpty(state.bgmTrackId))
                {
                    int idx = _bgmPlayer.FindTrackIndexById(state.bgmTrackId);
                    if (idx >= 0) _bgmPlayer.SelectTrackWithoutPlaying(idx);
                }
            }

            // 2. Restore 3D stage & sky backdrop if previously loaded
            if (_stageLoader != null && _catalog != null)
            {
                if (!string.IsNullOrEmpty(state.stageId))
                {
                    var stg = _catalog.Stages.FirstOrDefault(s => string.Equals(s.stageId, state.stageId, StringComparison.OrdinalIgnoreCase));
                    if (stg != null)
                    {
                        yield return _stageLoader.LoadStageAsync(stg, msg => _statusText = msg);
                        SyncCameraSkyboxMode();
                        _stageLoader.StageOffset = state.stageOffset;
                        _stageLoader.Yaw = state.stageYaw;
                        _stageLoader.Scale = state.stageScale > 0.05f ? state.stageScale : 1f;
                        _stageLoader.ApplyTransform();
                    }
                }
                if (!string.IsNullOrEmpty(state.skyBgId))
                {
                    var sky = _catalog.Stages.FirstOrDefault(s => string.Equals(s.stageId, state.skyBgId, StringComparison.OrdinalIgnoreCase));
                    if (sky != null)
                        yield return _stageLoader.LoadSkyBgAsync(sky, msg => _statusText = msg);
                }
            }
            if (_floorObj != null)
                _floorObj.SetActive(_stageLoader != null && _stageLoader.HasStage ? false : state.studioFloorVisible);

            // 3. Restore every saved actress slot (body + face/hair/gears/weapons/acc + transform + pose + facial overrides)
            for (int i = 0; i < state.slots.Count && _slots.Count < MaxActresses; i++)
            {
                var ss = state.slots[i];
                if (ss == null || string.IsNullOrEmpty(ss.bodyPartId) || !_catalog.PartById.TryGetValue(ss.bodyPartId, out var bodyPart))
                    continue;

                var slot = CreateEmptySlot();
                slot.Position = ss.position;
                slot.DefaultPosition = ss.defaultPosition;
                slot.Yaw = ss.yaw;
                slot.DefaultYaw = ss.defaultYaw;
                slot.Visible = ss.visible;
                slot.LookAtEnabled = ss.lookAtEnabled;
                slot.LookAtWeight = ss.lookAtWeight;
                slot.AssignedSpotIndex = ss.assignedSpotIndex;
                slot.Assembler.UseBlendShapeFaceInBattle = ss.useBlendShapeFaceInBattle;
                slot.Assembler.ShowGearSkillProps = ss.showGearSkillProps;

                bool hasCustomFaceOrHair = !string.IsNullOrEmpty(ss.facePartId) || !string.IsNullOrEmpty(ss.hairPartId);
                yield return slot.Assembler.LoadBodyAsync(bodyPart, autoLoadFaceAndHair: !hasCustomFaceOrHair, msg => _statusText = msg);

                string[] attachIds =
                {
                    ss.facePartId, ss.hairPartId, ss.topGearPartId, ss.bottomGearPartId,
                    ss.shotWeaponPartId, ss.meleeWeaponPartId
                };
                for (int p = 0; p < attachIds.Length; p++)
                {
                    if (!string.IsNullOrEmpty(attachIds[p]) && _catalog.PartById.TryGetValue(attachIds[p], out var part))
                        yield return slot.Assembler.AttachPartAsync(part, msg => _statusText = msg);
                }

                // Restore multi-slot Accessories (Slots 1..4, falling back to legacy single accessoryPartId)
                if (ss.accessoryPartIds != null && ss.accessoryPartIds.Length > 0)
                {
                    int accCount = Mathf.Min(ss.accessoryPartIds.Length, AvatarAssembler.MaxAccessorySlots);
                    for (int a = 0; a < accCount; a++)
                    {
                        string aid = ss.accessoryPartIds[a];
                        if (!string.IsNullOrEmpty(aid) && _catalog.PartById.TryGetValue(aid, out var accPart))
                            yield return slot.Assembler.AttachAccessoryToSlotAsync(accPart, a, msg => _statusText = msg);
                    }
                }
                else if (!string.IsNullOrEmpty(ss.accessoryPartId) && _catalog.PartById.TryGetValue(ss.accessoryPartId, out var legacyAcc))
                {
                    yield return slot.Assembler.AttachAccessoryToSlotAsync(legacyAcc, 0, msg => _statusText = msg);
                }

                slot.Assembler.SetDisplayMode((AvatarDisplayMode)Mathf.Clamp(ss.displayMode, 0, 1));
                if (ss.topGearOpen) slot.Assembler.SetTopGearOpen(true, instant: true);
                if (ss.bottomGearOpen) slot.Assembler.SetBottomGearOpen(true, instant: true);
                slot.ApplyTransform();
                slot.SyncLookAt();

                if (!string.IsNullOrEmpty(ss.clipBundleFile) && !string.IsNullOrEmpty(ss.clipAssetPath) && _bundles.Exists(ss.clipBundleFile))
                {
                    yield return slot.AnimPlayer.LoadAndPlayClipAsync(_bundles, _catalog, slot.Assembler, ss.clipBundleFile, ss.clipAssetPath, msg => _statusText = msg);
                    slot.AnimPlayer.Loop = ss.clipLoop;
                    slot.AnimPlayer.PlaybackSpeed = Mathf.Clamp(ss.clipSpeed > 0.01f ? ss.clipSpeed : 1f, 0.1f, 2f);
                    slot.AnimPlayer.SetPlaying(ss.clipPlaying);
                    slot.Assembler.ResetPhysics();
                    slot.EffectPlayer?.OnClipPlayed(ss.clipAssetPath);
                }

                slot.ActiveFacePresetIdx = ss.activeFacePresetIdx;
                if (ss.blendShapes != null && ss.blendShapes.Count > 0 && slot.Assembler.FaceRenderer != null && slot.Assembler.FaceRenderer.sharedMesh != null)
                {
                    var mesh = slot.Assembler.FaceRenderer.sharedMesh;
                    for (int b = 0; b < ss.blendShapes.Count; b++)
                    {
                        int bsIdx = mesh.GetBlendShapeIndex(ss.blendShapes[b].name);
                        if (bsIdx >= 0)
                            slot.AnimPlayer.SetBlendShapeOverride(bsIdx, ss.blendShapes[b].weight);
                    }
                }
            }

            if (_slots.Count > 0)
            {
                SelectSlot(Mathf.Clamp(state.activeSlotIdx, 0, _slots.Count - 1), focusCamera: false);
            }

            // 4. Restore exact camera pose
            if (_orbitCam != null)
            {
                _orbitCam.Target = state.camTarget;
                _orbitCam.Distance = Mathf.Clamp(state.camDistance > 0.2f ? state.camDistance : 2.6f, _orbitCam.MinDistance, _orbitCam.MaxDistance);
                _orbitCam.Yaw = state.camYaw;
                _orbitCam.Pitch = state.camPitch;
                _orbitCam.Roll = state.camRoll;
                _orbitCam.ApplyTransform();
            }

            _isBusy = false;
            _isRestoringScene = false;
            _statusText = $"Restored scene ({_slots.Count} actress(es)).";
        }

        private void ResetSavedSceneToFresh()
        {
            ScenePersistence.Clear();
            _stageLoader?.UnloadAll();
            SyncCameraSkyboxMode();
            if (_floorObj != null) _floorObj.SetActive(true);
            ResetAllLighting();
            ApplyPhotoFxPreset(0);
            StartCoroutine(InitializeRoutine(forceReindex: false, tryRestoreSavedScene: false));
        }

        private IEnumerator LoadBodyTask(IndexedPart body)
        {
            var slot = ActiveSlot;
            if (_isBusy || slot == null) yield break;
            _isBusy = true;
            slot.EffectPlayer?.StopEffects();
            slot.AnimPlayer.Stop();
            _demoCam?.StopDemoCamera();
            yield return slot.Assembler.LoadBodyAsync(body, _autoPairFaceHair, msg => _statusText = msg);
            slot.ApplyTransform();
            if (slot.Assembler.CharacterRoot != null)
                _orbitCam.CharacterAnchor = slot.Assembler.CharacterRoot.transform;
            EnsureActiveActressExpanded();
            if (_onlyActiveActressParts)
                _partsDirty = true;
            if (_onlyActiveActressClips)
                _clipsDirty = true;
            if (_autoPlayDefaultHomePose)
                yield return PlayDefaultHomePoseInternal(slot);
            _isBusy = false;
            MarkSceneDirty();
        }

        private IEnumerator AttachPartTask(IndexedPart part)
        {
            var slot = ActiveSlot;
            if (_isBusy || slot == null) yield break;
            _isBusy = true;
            if (part != null && part.category == PartCategory.Accessory)
            {
                var curInSlot = slot.Assembler.GetAccessorySlot(_activeAccessorySlot);
                if (curInSlot != null && string.Equals(curInSlot.partId, part.partId, StringComparison.OrdinalIgnoreCase))
                {
                    slot.Assembler.RemoveAccessorySlot(_activeAccessorySlot);
                    _statusText = $"Removed Acc #{_activeAccessorySlot + 1}";
                }
                else
                {
                    yield return slot.Assembler.AttachAccessoryToSlotAsync(part, _activeAccessorySlot, msg => _statusText = msg);
                }
            }
            else
            {
                yield return slot.Assembler.AttachPartAsync(part, msg => _statusText = msg);
            }
            _isBusy = false;
            MarkSceneDirty();
        }

        private IEnumerator PlayClipTask(string bundleFile, string clipPath)
        {
            var slot = ActiveSlot;
            if (_isBusy || slot == null) yield break;
            _isBusy = true;
            slot.EffectPlayer?.StopEffects();
            if (slot.AnimPlayer.AutoPairedFaceExpression)
                slot.ActiveFacePresetIdx = 0;
            yield return slot.AnimPlayer.LoadAndPlayClipAsync(_bundles, _catalog, slot.Assembler, bundleFile, clipPath, msg => _statusText = msg);
            slot.Assembler?.ResetPhysics();
            slot.EffectPlayer?.OnClipPlayed(clipPath);

            if (_demoCam != null)
            {
                var info = slot.AnimPlayer.PrimaryClipInfo;
                Transform anchor = slot.Assembler?.CharacterRoot != null ? slot.Assembler.CharacterRoot.transform : null;

                // Prefer official native hd/cutdemo camera when cached; otherwise use built-in AGA Intro/Win camera choreography
                IndexedCutDemo nativeCut = null;
                if (_demoCam.AutoDemoCameraEnabled && _catalog != null && _catalog.CutDemos.Count > 0 && (info.IsBattleIntro || info.IsBattleWin))
                {
                    nativeCut = _catalog.CutDemos.FirstOrDefault(cd => cd.isWinDemo == info.IsBattleWin);
                }

                if (nativeCut != null)
                    yield return _demoCam.PlayNativeCutDemoAsync(_bundles, nativeCut, anchor, msg => _statusText = msg);
                else
                    _demoCam.BindClipPlayback(slot.AnimPlayer, anchor);
            }

            _isBusy = false;
            MarkSceneDirty();
        }

        private IEnumerator PlayBattleDemoShortcutTask(bool isWin)
        {
            var slot = ActiveSlot;
            if (_isBusy || slot == null || _catalog == null) yield break;

            string actressId = slot.Assembler?.CurrentBody?.actressId;
            string shotWeaponHint = slot.Assembler?.CurrentShotWeapon?.displayName;
            if (!_catalog.TryFindBattleDemoClip(isWin, actressId, _activeSlotIdx, out string bundleFile, out string clipPath, shotWeaponHint))
            {
                _statusText = isWin
                    ? "No Battle Win clip (anim_b27..b30 / u02) found in local cache."
                    : "No Battle Intro clip (anim_b23..b26 / u01) found in local cache.";
                yield break;
            }

            // Free Camera is default for Battle Intro & Win; Demo Cam only runs when explicitly enabled
            yield return PlayClipTask(bundleFile, clipPath);
        }

        private IEnumerator LoadStageTask(IndexedStage stage)
        {
            if (_isBusy || _stageLoader == null) yield break;
            _isBusy = true;

            if (stage.category == StageCategory.HomeBg && _stageLoader.HasStage)
            {
                yield return _stageLoader.LoadSkyBgAsync(stage, msg => _statusText = msg);
                AutoApplyStageLightPreset(stage);
                _isBusy = false;
                yield break;
            }

            yield return _stageLoader.LoadStageAsync(stage, msg => _statusText = msg);
            SyncCameraSkyboxMode();
            AutoApplyStageLightPreset(stage);
            if (_floorObj != null)
                _floorObj.SetActive(!_stageLoader.HasStage);

            if (_stageLoader.SpawnSpots.Count > 0)
            {
                if (_slots.Count > 0)
                {
                    // Auto-place every spawned actress onto consecutive in-game spots (Spot 0, Spot 1, Spot 2...)!
                    for (int i = 0; i < _slots.Count; i++)
                    {
                        int spotIdx = i % _stageLoader.SpawnSpots.Count;
                        SnapSlotToStageSpot(_slots[i], spotIdx, alignCamera: i == _activeSlotIdx);
                    }
                }
                else if (_stageLoader.TryGetSpotPose(0, out Vector3 spotPos, out _, out StageSpawnSpot firstSpot))
                {
                    // Stage-only custom folder: still frame the in-game stage camera / mirror room properly!
                    if (_stageLoader.TryGetInGameCameraPose(0, spotPos, out Vector3 camPos, out Vector3 lookPos))
                        _orbitCam.AlignToInGameCamera(camPos, lookPos);
                    else
                        _orbitCam.FocusGroup(spotPos + Vector3.up * 0.85f, 0.9f);
                }
            }
            else
            {
                for (int i = 0; i < _slots.Count; i++)
                {
                    AssignInitialPlacementForNewSlot(_slots[i], i);
                    _slots[i].ApplyTransform();
                }
                Vector3 fbPos = ActiveSlot != null ? ActiveSlot.Position : Vector3.zero;
                if (_stageLoader.TryGetInGameCameraPose(-1, fbPos, out Vector3 camPos, out Vector3 lookPos))
                    _orbitCam.AlignToInGameCamera(camPos, lookPos);
                else
                    FocusCameraOnGroup();
            }

            _isBusy = false;
            MarkSceneDirty();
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
                if (_stageLoader.TryGetInGameCameraPose(spotIndex, pos, out Vector3 camPos, out Vector3 lookPos))
                    _orbitCam.AlignToInGameCamera(camPos, lookPos);
                else
                    _orbitCam.FocusFullBody();
            }
        }

        private void AutoApplyStageLightPreset(IndexedStage stage)
        {
            if (stage == null) return;
            int idx = InferInGameLightPresetForStage(stage);
            ApplyLightPreset(idx);
        }

        private int InferInGameLightPresetForStage(IndexedStage stage)
        {
            string id = (stage.stageId ?? string.Empty).ToLowerInvariant();
            string name = (stage.displayName ?? string.Empty).ToLowerInvariant();

            string skyTexName = string.Empty;
            var skyMat = _stageLoader?.StageSkyboxMaterial;
            if (skyMat != null)
            {
                Texture t = (skyMat.HasProperty("_FrontTex") ? skyMat.GetTexture("_FrontTex") : null)
                         ?? (skyMat.HasProperty("_UpTex") ? skyMat.GetTexture("_UpTex") : null);
                if (t != null)
                    skyTexName = t.name.ToLowerInvariant();
            }

            string combined = $"{id} {name} {skyTexName}";

            // 1. Dark caves / underground / abyss -> 闇 Dark (7)
            if (combined.Contains("cave") || combined.Contains("洞窟") || combined.Contains("abyss") || combined.Contains("underground") || combined.Contains("dark"))
                return 7;

            // 2. Sunset / Dusk / Evening glow -> 夕焼け Sunset (3)
            if (combined.Contains("sunset") || combined.Contains("dusk") || combined.Contains("夕") ||
                id.StartsWith("bg1_002") || id.StartsWith("bg1_007") || combined.Contains("evening glow"))
                return 3;

            // 3. Snow / Winter / Ice -> 雪空 Snowy (4)
            if (combined.Contains("snow") || combined.Contains("winter") || combined.Contains("雪") || combined.Contains("ice"))
                return 4;

            // 4. Night / Moon / Starry / Late Night / Space Nebula -> 夜 Night (6)
            if (combined.Contains("night") || combined.Contains("moon") || combined.Contains("starry") || combined.Contains("夜") ||
                id.StartsWith("bg1_003") || id.EndsWith("_03") ||
                skyTexName.Contains("space_nebula") || combined.Contains("nebula") || combined.Contains("space") || combined.Contains("orbital") || combined.Contains("asteroid"))
                return 6;

            // 5. Cloudy / Overcast / Rain / Factory / Industrial -> 曇り空 Cloudy (5)
            if (combined.Contains("cloud") || combined.Contains("overcast") || combined.Contains("rain") || combined.Contains("曇") ||
                id.StartsWith("bg1_009") || id.StartsWith("stg1_015") || combined.Contains("factory") || combined.Contains("plant"))
                return 5;

            // 6. Daytime / Summer Sky / Ocean / Clear Day -> 昼間 Day (1)
            if (skyTexName.Contains("sky_day") || skyTexName.Contains("summersky") || skyTexName.Contains("bluesky") ||
                combined.Contains("clear day") || combined.Contains("daytime") || combined.Contains("ocean") ||
                id.StartsWith("bg1_001") || id.StartsWith("stg1_008") || id.StartsWith("stg1_013") || id.StartsWith("stg1_030"))
                return 1;

            // 7. Indoor rooms, mirror rooms, hangars, fitting rooms -> 室内 Indoor (2)
            if (stage.category == StageCategory.HomeRoom || stage.category == StageCategory.HangarOrUi ||
                id.StartsWith("bg_accessory") || id.StartsWith("gch_stage_0001") || id.StartsWith("gch_stage_0927") ||
                combined.Contains("office") || combined.Contains("room") || combined.Contains("hangar") || combined.Contains("studio"))
                return 2;

            // Fallback: Daytime for outdoor/battle, Default otherwise
            return stage.category == StageCategory.BattleStage ? 1 : 0;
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

        private void ApplyShadingStylePreset(int mode)
        {
            _shadingStyleMode = Mathf.Clamp(mode, 0, 1);
            if (_shadingStyleMode == 1)
            {
                // Authentic Gakuen Idolmaster (学マス / GakumasSample) energy-conserving preset:
                // MatCap-space studio light (0.34, 0.57, 0.74), smooth anti-aliased cel ramp,
                // cool cloth / warm peach skin shade colors, tight ViewSpace rim (pow 8.5), and zero blowout!
                _gakuShadowStrength = 0.72f;
                _gakuRimStrength = 0.65f;
                _gakuSssWarmth = 0.65f;
                _gakuShadowSoftness = 0.28f;
                _gakuShadowOffset = 0.14f;
                if (_shadowResolution == 0) _shadowResolution = 2048;
                _lightYaw = 152f;
                _lightPitch = 34f;
                _agaAmbientColor = Color.white;
                _agaFillLight = 0.0f;
                _agaRimScale = 1.0f;
                _toonBrightness = 0.98f;
                _outlineScale = 0.90f;
                ApplyPhotoFxPreset(1); // Neutral balanced exposure (Brightness=1.0, Bloom=0.0)
                _statusText = "Shading Style: 学マス Gakuen Idolmaster";
            }
            else
            {
                _shadowResolution = 0;
                _shadowSelfEnabled = false;
                _lightYaw = 155f;
                _lightPitch = 38f;
                _agaAmbientColor = LightPresets[_lightPresetIdx].AmbientColor;
                _agaFillLight = LightPresets[_lightPresetIdx].FillLight;
                _agaRimScale = LightPresets[_lightPresetIdx].RimScale;
                _toonBrightness = 1.0f;
                _outlineScale = 1.0f;
                if (_fxPresetIdx == 1)
                    ApplyPhotoFxPreset(0);
                _statusText = "Shading Style: Original Alice Gear Aegis";
            }
            ApplyLighting();
            MarkSceneDirty();
        }

        private void ResetAllLighting()
        {
            _shadingStyleMode = 0;
            _gakuShadowStrength = 0.72f;
            _gakuRimStrength = 0.65f;
            _gakuSssWarmth = 0.65f;
            _gakuShadowSoftness = 0.28f;
            _gakuShadowOffset = 0.14f;
            _shadowResolution = 0;
            _shadowSelfEnabled = false;
            _shadowCastStrength = 0.55f;
            _shadowDistance = 12f;
            _shadowBias = 0.015f;
            _shadowNormalBias = 0.35f;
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
            Vector3 lightDirToLight = new Vector3(0.35f, 0.55f, 0.75f).normalized;
            int clampedShadowRes = _shadowResolution > 0
                ? Mathf.Clamp(_shadowResolution, 512, Mathf.Min(8192, SystemInfo.maxTextureSize))
                : 0;

            if (clampedShadowRes > 0)
            {
                QualitySettings.shadows = ShadowQuality.All;
                QualitySettings.shadowCascades = 4;
                QualitySettings.shadowProjection = ShadowProjection.StableFit;
                QualitySettings.shadowDistance = Mathf.Clamp(_shadowDistance, 4f, 50f);
                if (clampedShadowRes <= 512) QualitySettings.shadowResolution = ShadowResolution.Low;
                else if (clampedShadowRes <= 1024) QualitySettings.shadowResolution = ShadowResolution.Medium;
                else if (clampedShadowRes <= 2048) QualitySettings.shadowResolution = ShadowResolution.High;
                else QualitySettings.shadowResolution = ShadowResolution.VeryHigh;
            }
            else
            {
                QualitySettings.shadows = ShadowQuality.Disable;
            }

            if (_mainLight != null)
            {
                _mainLight.transform.rotation = Quaternion.Euler(_lightPitch, _lightYaw, 0f);
                _mainLight.intensity = _lightIntensity;
                _mainLight.color = Color.white;
                if (clampedShadowRes > 0)
                {
                    _mainLight.shadows = LightShadows.Soft;
                    _mainLight.shadowResolution = UnityEngine.Rendering.LightShadowResolution.FromQualitySettings;
                    _mainLight.shadowCustomResolution = clampedShadowRes;
                    _mainLight.shadowStrength = 1f;
                    _mainLight.shadowBias = Mathf.Clamp(_shadowBias, 0f, 0.1f);
                    _mainLight.shadowNormalBias = Mathf.Clamp(_shadowNormalBias, 0f, 1.5f);
                    _mainLight.shadowNearPlane = 0.15f;
                }
                else
                {
                    _mainLight.shadows = LightShadows.None;
                    _mainLight.shadowCustomResolution = 0;
                }
                lightDirToLight = (-_mainLight.transform.forward).normalized;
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

            Shader.SetGlobalFloat("_AgaStyleMode", _shadingStyleMode);
            Shader.SetGlobalVector("_AgaLightDir", new Vector4(lightDirToLight.x, lightDirToLight.y, lightDirToLight.z, 0f));
            Shader.SetGlobalFloat("_AgaGakuShadowStrength", _gakuShadowStrength);
            Shader.SetGlobalFloat("_AgaGakuRimStrength", _gakuRimStrength);
            Shader.SetGlobalFloat("_AgaGakuSssWarmth", _gakuSssWarmth);
            Shader.SetGlobalFloat("_AgaGakuShadowSoftness", Mathf.Clamp(_gakuShadowSoftness, 0.02f, 0.65f));
            Shader.SetGlobalFloat("_AgaGakuShadowOffset", Mathf.Clamp(_gakuShadowOffset, -0.25f, 0.45f));
            Shader.SetGlobalFloat("_AgaCastShadowStrength", clampedShadowRes > 0 ? Mathf.Clamp01(_shadowCastStrength) : 0f);
            Shader.SetGlobalFloat("_AgaSelfShadowEnabled", _shadowSelfEnabled ? 1f : 0f);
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
            _photoFx.Bloom = p.Bloom;
            _photoFx.BackgroundBokeh = p.Bokeh;
            _photoFx.Tint = p.Tint;
        }

        private void SwitchGraphicsApiAndRelaunch(string forceFlag, string apiLabel)
        {
#if UNITY_EDITOR
            _statusText = $"GPU API switch ({apiLabel}) is available in the standalone Windows build.";
            return;
#else
            try
            {
                if (_autoSaveScene)
                    SaveSceneNow();

                string exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                {
                    _statusText = $"Could not locate executable to relaunch with {apiLabel}.";
                    return;
                }

                // Preserve --asset-dir if explicitly provided on command line; strip any previous -force-* graphics flag
                var passArgs = new List<string> { forceFlag };
                string[] rawArgs = Environment.GetCommandLineArgs();
                for (int i = 1; i < rawArgs.Length; i++)
                {
                    string a = rawArgs[i];
                    if (a.StartsWith("-force-", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (string.Equals(a, "--asset-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < rawArgs.Length)
                    {
                        passArgs.Add("--asset-dir");
                        passArgs.Add("\"" + rawArgs[i + 1].Trim('"') + "\"");
                        i++;
                    }
                }

                AgaDebugLog.Info("Render", $"Relaunching '{exePath}' with {forceFlag} ({apiLabel})...");
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = string.Join(" ", passArgs),
                    UseShellExecute = true
                };
                System.Diagnostics.Process.Start(psi);
                Application.Quit();
            }
            catch (Exception ex)
            {
                _statusText = $"Failed switching GPU API to {apiLabel}: {ex.Message}";
                AgaDebugLog.Error("Render", _statusText);
            }
#endif
        }

        private bool IsPointerOverDrawerOrBar(Vector2 guiPos)
        {
            if (!_showUI || _hidingForScreenshot) return false;
            if (_drawerRect.Contains(guiPos)) return true;
            if (_actressMoveMode && _moveBarRect.Contains(guiPos)) return true;
            if (_bgmPickerOpen && _bgmPickerRect.Contains(guiPos)) return true;
            if (_stagePickerOpen && _stagePickerRect.Contains(guiPos)) return true;
            if (_debugLogOpen && _debugLogRect.Contains(guiPos)) return true;
            if (_animPlayer != null && _animPlayer.CurrentClip != null && _timelineRect.Contains(guiPos)) return true;
            return false;
        }

        private void EnsureStyles()
        {
            if (_stylesBuilt) return;

            // Load bundled NotoSansJP font first so Japanese Kanji/Kana render crisply on every Windows PC
            _cjkFont = Resources.Load<Font>("Fonts/NotoSansJP");
            if (_cjkFont == null)
            {
                _cjkFont = Font.CreateDynamicFontFromOSFont(
                    new[] { "Yu Gothic UI", "Meiryo UI", "Meiryo", "MS UI Gothic", "Segoe UI", "Arial" }, 13);
            }

            // AGA in-game UI palette: deep royal-blue header, clean silver-white cards/buttons, sky-cyan active tabs, crimson-magenta accents
            _panelBgTex = MakeBorderedTex(new Color(0.11f, 0.14f, 0.21f, 0.92f), new Color(0.28f, 0.45f, 0.72f, 0.85f));
            _btnBgTex = MakeBorderedTex(new Color(0.92f, 0.94f, 0.97f, 0.98f), new Color(0.68f, 0.74f, 0.84f, 1.00f));
            _btnHoverBgTex = MakeBorderedTex(new Color(0.84f, 0.92f, 0.99f, 1.00f), new Color(0.12f, 0.62f, 0.92f, 1.00f));
            _btnActiveBgTex = MakeBorderedTex(new Color(0.08f, 0.60f, 0.90f, 1.00f), new Color(0.45f, 0.86f, 1.00f, 1.00f));
            _fieldBgTex = MakeBorderedTex(new Color(0.96f, 0.97f, 0.99f, 1.00f), new Color(0.55f, 0.64f, 0.76f, 1.00f));

            _panelStyle = new GUIStyle(GUI.skin.box)
            {
                font = _cjkFont,
                border = new RectOffset(2, 2, 2, 2),
                normal = { background = _panelBgTex, textColor = Color.white },
                padding = new RectOffset(12, 12, 10, 10)
            };

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                font = _cjkFont,
                fontStyle = FontStyle.Bold,
                fontSize = 15,
                wordWrap = false,
                clipping = TextClipping.Clip,
                normal = { textColor = new Color(0.96f, 0.98f, 1.00f, 1f) }
            };

            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                font = _cjkFont,
                fontSize = 14,
                wordWrap = true,
                normal = { textColor = new Color(0.95f, 0.96f, 0.99f, 1f) }
            };

            _smallLabelStyle = new GUIStyle(_labelStyle)
            {
                fontSize = 13,
                wordWrap = false,
                clipping = TextClipping.Clip,
                normal = { textColor = new Color(0.80f, 0.87f, 0.96f, 1f) }
            };

            _btnStyle = new GUIStyle(GUI.skin.button)
            {
                font = _cjkFont,
                fontSize = 13,
                border = new RectOffset(2, 2, 2, 2),
                clipping = TextClipping.Clip,
                alignment = TextAnchor.MiddleLeft,
                normal = { background = _btnBgTex, textColor = new Color(0.14f, 0.18f, 0.26f, 1f) },
                hover = { background = _btnHoverBgTex, textColor = new Color(0.06f, 0.25f, 0.48f, 1f) },
                active = { background = _btnActiveBgTex, textColor = Color.white },
                padding = new RectOffset(8, 8, 3, 3)
            };

            _btnActiveStyle = new GUIStyle(_btnStyle)
            {
                normal = { background = _btnActiveBgTex, textColor = Color.white },
                hover = { background = _btnActiveBgTex, textColor = Color.white },
                fontStyle = FontStyle.Bold
            };

            _resetBtnStyle = new GUIStyle(_btnStyle)
            {
                fontSize = 12,
                alignment = TextAnchor.MiddleCenter,
                padding = new RectOffset(4, 4, 2, 2)
            };

            _resetBtnActiveStyle = new GUIStyle(_resetBtnStyle)
            {
                normal = { background = _btnActiveBgTex, textColor = Color.white },
                hover = { background = _btnActiveBgTex, textColor = Color.white },
                fontStyle = FontStyle.Bold
            };

            _textFieldStyle = new GUIStyle(GUI.skin.textField)
            {
                font = _cjkFont,
                fontSize = 12,
                border = new RectOffset(2, 2, 2, 2),
                normal = { background = _fieldBgTex, textColor = new Color(0.12f, 0.16f, 0.24f, 1f) },
                focused = { background = _fieldBgTex, textColor = Color.black },
                clipping = TextClipping.Clip
            };

            _stylesBuilt = true;
        }

        private void SyncCameraSkyboxMode()
        {
            if (_mainCamera == null) return;
            if (_stageLoader != null && _stageLoader.StageSkyboxMaterial != null)
            {
                RenderSettings.skybox = _stageLoader.StageSkyboxMaterial;
                _mainCamera.clearFlags = CameraClearFlags.Skybox;
            }
            else
            {
                RenderSettings.skybox = null;
                _mainCamera.clearFlags = CameraClearFlags.SolidColor;
                _mainCamera.backgroundColor = BgPresets[Mathf.Clamp(_bgPreset, 0, BgPresets.Length - 1)];
            }
        }

        private static Texture2D MakeBorderedTex(Color fill, Color border, int size = 16)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Point;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool isEdge = x == 0 || y == 0 || x == size - 1 || y == size - 1;
                    tex.SetPixel(x, y, isEdge ? border : fill);
                }
            }
            tex.Apply();
            return tex;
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
            if (_cjkFont != null && GUI.skin != null)
            {
                if (GUI.skin.font != _cjkFont)
                    GUI.skin.font = _cjkFont;
                GUI.skin.toggle.fontSize = 13;
                GUI.skin.textField.fontSize = 13;
            }

            if (!_showUI)
            {
                if (GUI.Button(new Rect(10, 10, 140, 30), "Show UI [Tab]", _btnStyle))
                    _showUI = true;
                return;
            }

            float maxAllowedW = Mathf.Max(340f, Screen.width - 20f);
            float drawerWidth = _wideDrawer
                ? Mathf.Min(maxAllowedW, Mathf.Clamp(Screen.width * 0.45f, 560f, 720f))
                : Mathf.Min(maxAllowedW, Mathf.Clamp(Screen.width * 0.37f, 450f, 560f));
            _drawerRect = new Rect(10f, 10f, drawerWidth, Screen.height - 20f);
            float innerW = Mathf.Max(300f, drawerWidth - 24f);

            GUILayout.BeginArea(_drawerRect, _panelStyle);

            GUILayout.BeginHorizontal(GUILayout.MaxWidth(innerW));
            GUILayout.Label("ALICE GEAR AEGIS // VIEWER", _headerStyle, GUILayout.ExpandWidth(true), GUILayout.MinWidth(80));
            bool isBorderless = Screen.fullScreenMode == FullScreenMode.FullScreenWindow;
            if (GUILayout.Button(isBorderless ? "Window" : "Borderless", isBorderless ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(76), GUILayout.Height(24)))
                ToggleBorderlessFullscreen();
            if (GUILayout.Button(_wideDrawer ? "Narrow" : "Wide", _resetBtnStyle, GUILayout.Width(54), GUILayout.Height(24)))
                _wideDrawer = !_wideDrawer;
            if (GUILayout.Button("Hide [Tab]", _resetBtnStyle, GUILayout.Width(74), GUILayout.Height(24)))
                _showUI = false;
            GUILayout.EndHorizontal();

            GUILayout.Label(_statusText, _smallLabelStyle, GUILayout.MaxWidth(innerW));
            // Persistent Custom Asset Folder bar — always visible on top regardless of active tab
            if (!_isBusy)
                DrawPersistentAssetFolderBar(innerW);

            if (!_isReady)
            {
                if (_isBusy)
                {
                    Rect pb = GUILayoutUtility.GetRect(100, 16);
                    GUI.Box(pb, GUIContent.none);
                    GUI.DrawTexture(new Rect(pb.x, pb.y, pb.width * Mathf.Clamp01(_initProgress), pb.height), _btnActiveBgTex);
                }
                GUILayout.EndArea();
                return;
            }

            // Multi-Actress Switcher Bar & Compact BGM Strip
            DrawActressSwitcherBar();
            DrawCompactBgmStrip();
            GUILayout.Space(6);

            // 5 Main Tabs
            GUILayout.BeginHorizontal();
            DrawTabButton("Parts", DrawerTab.Parts);
            DrawTabButton("Anims", DrawerTab.Animations);
            DrawTabButton("Face", DrawerTab.Face);
            DrawTabButton("Scene", DrawerTab.Scene);
            DrawTabButton("Photo", DrawerTab.Photo);
            GUILayout.EndHorizontal();

            GUILayout.Space(6);

            switch (_activeTab)
            {
                case DrawerTab.Parts: DrawPartsTab(); break;
                case DrawerTab.Animations: DrawAnimationsTab(); break;
                case DrawerTab.Face: DrawFaceTab(); break;
                case DrawerTab.Scene: DrawSceneTab(); break;
                case DrawerTab.Photo: DrawPhotoTab(); break;
            }

            GUILayout.EndArea();

            if (_actressMoveMode && ActiveSlot != null)
            {
                float barX = _drawerRect.xMax + 14f;
                float barW = Mathf.Clamp(Screen.width - barX - 14f, 520f, 780f);
                _moveBarRect = new Rect(barX, 10f, barW, 68f);
                DrawActressMoveBar();
            }

            if (_bgmPickerOpen && _bgmPlayer != null && _catalog != null && _catalog.BgmTracks != null && _catalog.BgmTracks.Count > 0)
            {
                float popX = _drawerRect.xMax + 14f;
                float popY = _actressMoveMode ? 88f : 10f;
                float popW = Mathf.Clamp(Screen.width - popX - 14f, 340f, 440f);
                float bottomMargin = (_animPlayer != null && _animPlayer.CurrentClip != null) ? 98f : 20f;
                float popH = Mathf.Clamp(Screen.height - popY - bottomMargin, 260f, 520f);
                _bgmPickerRect = new Rect(popX, popY, popW, popH);
                DrawBgmPickerPanel();
            }

            if (_stagePickerOpen && _catalog != null && _catalog.Stages != null && _catalog.Stages.Count > 0)
            {
                float popX = _drawerRect.xMax + 14f;
                float popY = _actressMoveMode ? 88f : 10f;
                float popW = Mathf.Clamp(Screen.width - popX - 14f, 380f, 520f);
                float bottomMargin = (_animPlayer != null && _animPlayer.CurrentClip != null) ? 98f : 20f;
                float popH = Mathf.Clamp(Screen.height - popY - bottomMargin, 300f, 620f);
                _stagePickerRect = new Rect(popX, popY, popW, popH);
                DrawStagePickerPanel();
            }

            if (_debugLogOpen)
            {
                float popX = _drawerRect.xMax + 14f;
                float popY = _actressMoveMode ? 88f : 10f;
                float popW = Mathf.Clamp(Screen.width - popX - 14f, 420f, 680f);
                float bottomMargin = (_animPlayer != null && _animPlayer.CurrentClip != null) ? 98f : 20f;
                float popH = Mathf.Clamp(Screen.height - popY - bottomMargin, 280f, 560f);
                _debugLogRect = new Rect(popX, popY, popW, popH);
                DrawDebugLogPanel();
            }

            if (_animPlayer != null && _animPlayer.CurrentClip != null)
            {
                float barX = _drawerRect.xMax + 14f;
                float barW = Mathf.Max(360f, Screen.width - barX - 14f);
                _timelineRect = new Rect(barX, Screen.height - 86f, barW, 76f);
                DrawTimelineBar();
            }
        }

        private void DrawCompactBgmStrip()
        {
            if (_bgmPlayer == null || _bgmPlayer.Tracks == null || _bgmPlayer.Tracks.Count == 0)
                return;

            GUILayout.Space(2);
            GUILayout.BeginHorizontal();
            string trackLabel = _bgmPlayer.CurrentTrack != null
                ? _bgmPlayer.CurrentTrack.displayName
                : "Select BGM...";
            if (_bgmPlayer.IsLoading) trackLabel = "Loading BGM...";
            int maxChars = _wideDrawer ? 36 : 24;
            if (trackLabel.Length > maxChars) trackLabel = trackLabel.Substring(0, maxChars) + "…";

            var pickerStyle = _bgmPickerOpen ? _btnActiveStyle : _btnStyle;
            pickerStyle.alignment = TextAnchor.MiddleLeft;
            if (GUILayout.Button($"♪ {trackLabel} {(_bgmPickerOpen ? "▴" : "▾")}", pickerStyle, GUILayout.Height(23)))
            {
                _bgmPickerOpen = !_bgmPickerOpen;
                if (_bgmPickerOpen) _stagePickerOpen = false;
            }

            if (GUILayout.Button("◀", _resetBtnStyle, GUILayout.Width(26), GUILayout.Height(23)))
                _bgmPlayer.PrevTrack();
            if (GUILayout.Button(_bgmPlayer.IsPlaying ? "⏸" : "▶", _bgmPlayer.IsPlaying ? _btnActiveStyle : _resetBtnStyle, GUILayout.Width(28), GUILayout.Height(23)))
                _bgmPlayer.TogglePlayPause();
            if (GUILayout.Button("▶", _resetBtnStyle, GUILayout.Width(26), GUILayout.Height(23)))
                _bgmPlayer.NextTrack();
            if (GUILayout.Button(_bgmPlayer.Muted ? "Mute" : "Vol", _bgmPlayer.Muted ? _btnStyle : _resetBtnStyle, GUILayout.Width(44), GUILayout.Height(23)))
                _bgmPlayer.Muted = !_bgmPlayer.Muted;
            _bgmPlayer.Volume = GUILayout.HorizontalSlider(_bgmPlayer.Volume, 0f, 1f, GUILayout.Width(60));
            GUILayout.EndHorizontal();
        }

        private void DrawBgmPickerPanel()
        {
            GUILayout.BeginArea(_bgmPickerRect, _panelStyle);

            GUILayout.BeginHorizontal();
            GUILayout.Label($"BGM Track List ({_catalog.BgmTracks.Count})", _headerStyle);
            if (_bgmPlayer.IsPlaying && GUILayout.Button("Stop", _resetBtnStyle, GUILayout.Width(48), GUILayout.Height(22)))
                _bgmPlayer.Stop();
            if (GUILayout.Button("✕", _resetBtnStyle, GUILayout.Width(28), GUILayout.Height(22)))
                _bgmPickerOpen = false;
            GUILayout.EndHorizontal();

            // Quick-pick favorite tracks
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Home (bgm01)", _btnStyle, GUILayout.Height(23))) _bgmPlayer.PlayById("bgm01");
            if (GUILayout.Button("Hangar (bgm02)", _btnStyle, GUILayout.Height(23))) _bgmPlayer.PlayById("bgm02");
            if (GUILayout.Button("Lounge (bgm03)", _btnStyle, GUILayout.Height(23))) _bgmPlayer.PlayById("bgm03");
            GUILayout.EndHorizontal();

            // Search box
            GUILayout.BeginHorizontal();
            GUILayout.Label("Search:", _smallLabelStyle, GUILayout.Width(54));
            string nextSearch = GUILayout.TextField(_bgmSearch, _textFieldStyle, GUILayout.ExpandWidth(true), GUILayout.MinWidth(80));
            if (nextSearch != _bgmSearch)
            {
                _bgmSearch = nextSearch;
                _bgmPopupScroll = Vector2.zero;
                _bgmListDirty = true;
            }
            if (!string.IsNullOrEmpty(_bgmSearch) && GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(26), GUILayout.Height(21)))
            {
                _bgmSearch = string.Empty;
                _bgmPopupScroll = Vector2.zero;
                _bgmListDirty = true;
            }
            GUILayout.EndHorizontal();

            if (_bgmListDirty && Event.current.type == EventType.Layout)
                RebuildFilteredBgmList();

            string statusLine = _bgmPlayer.IsLoading
                ? "Decoding via vgmstream..."
                : (_bgmPlayer.CurrentTrack != null
                    ? $"{(_bgmPlayer.IsPlaying ? "Playing" : "Ready")}: {_bgmPlayer.CurrentTrack.displayName}  ({_filteredBgmIndices.Count} shown)"
                    : $"Showing {_filteredBgmIndices.Count} tracks");
            GUILayout.Label(statusLine, _smallLabelStyle);

            const float rowH = 25f;
            const float rowStride = 27f;
            int total = _filteredBgmIndices.Count;
            if (Event.current.type == EventType.Layout)
            {
                if (total > 0)
                {
                    float viewH = Mathf.Max(140f, _bgmPickerRect.height - 130f);
                    _bgmPopupVisFirst = Mathf.Clamp(Mathf.FloorToInt(_bgmPopupScroll.y / rowStride) - 2, 0, total - 1);
                    _bgmPopupVisLast = Mathf.Clamp(Mathf.CeilToInt((_bgmPopupScroll.y + viewH) / rowStride) + 3, 0, total - 1);
                }
                else
                {
                    _bgmPopupVisFirst = 0;
                    _bgmPopupVisLast = -1;
                }
            }
            int first = _bgmPopupVisFirst;
            int last = Mathf.Min(_bgmPopupVisLast, total - 1);

            _bgmPopupScroll = GUILayout.BeginScrollView(_bgmPopupScroll);
            if (total > 0 && last >= first)
            {
                if (first > 0)
                    GUILayout.Space(first * rowStride);
                for (int i = first; i <= last; i++)
                {
                    int trackIdx = _filteredBgmIndices[i];
                    var tr = _catalog.BgmTracks[trackIdx];
                    bool isCurr = _bgmPlayer.CurrentIndex == trackIdx;
                    var st = isCurr ? _btnActiveStyle : _btnStyle;
                    st.alignment = TextAnchor.MiddleLeft;
                    string prefix = (isCurr && _bgmPlayer.IsPlaying) ? "♪ " : "   ";
                    if (GUILayout.Button(prefix + tr.displayName, st, GUILayout.Height(rowH)))
                        _bgmPlayer.PlayIndex(trackIdx);
                }
                if (last < total - 1)
                    GUILayout.Space((total - 1 - last) * rowStride);
            }
            GUILayout.EndScrollView();

            GUILayout.EndArea();
        }

        private void DrawStagePickerPanel()
        {
            GUILayout.BeginArea(_stagePickerRect, _panelStyle);

            GUILayout.BeginHorizontal();
            GUILayout.Label($"3D Scene Browser ({_filteredStages.Count} / {_catalog.Stages.Count})", _headerStyle);
            if (GUILayout.Button("Clear Stage", _resetBtnStyle, GUILayout.Width(82), GUILayout.Height(22)))
                ClearLoadedStage();
            if (GUILayout.Button("✕", _resetBtnStyle, GUILayout.Width(28), GUILayout.Height(22)))
                _stagePickerOpen = false;
            GUILayout.EndHorizontal();

            DrawStageCategoryAndFilterControls();

            float viewH = Mathf.Max(160f, _stagePickerRect.height - 178f);
            DrawStageVirtualList(ref _stagePopupScroll, ref _stagePopupVisFirst, ref _stagePopupVisLast, viewH, useFixedHeight: false);

            GUILayout.EndArea();
        }

        private void ClearLoadedStage()
        {
            _stageLoader?.UnloadAll();
            SyncCameraSkyboxMode();
            ApplyLightPreset(0);
            if (_floorObj != null) _floorObj.SetActive(true);
            for (int i = 0; i < _slots.Count; i++)
            {
                AssignInitialPlacementForNewSlot(_slots[i], i);
                _slots[i].ApplyTransform();
            }
            FocusCameraOnGroup();
            MarkSceneDirty();
        }

        private void DrawStageCategoryAndFilterControls()
        {
            // Quick-Pick popular 3D scenes (including Mirror Dressing Room!)
            GUILayout.BeginHorizontal();
            GUILayout.Label("Quick:", _smallLabelStyle, GUILayout.Width(42));
            if (GUILayout.Button("Mirror", _resetBtnStyle, GUILayout.Height(21))) LoadQuickStage("dstg1_", "gch_stage_0927");
            if (GUILayout.Button("Office", _resetBtnStyle, GUILayout.Height(21))) LoadQuickStage("hstg1_001_01", "hstg1_");
            if (GUILayout.Button("Hangar", _resetBtnStyle, GUILayout.Height(21))) LoadQuickStage("hanger_stage", "gpup");
            if (GUILayout.Button("Fitting", _resetBtnStyle, GUILayout.Height(21))) LoadQuickStage("bg_accessory");
            if (GUILayout.Button("Space", _resetBtnStyle, GUILayout.Height(21))) LoadQuickStage("stg1_002_01", "stg1_");
            if (GUILayout.Button("Sky", _resetBtnStyle, GUILayout.Height(21))) LoadQuickStage("bg1_001_01", "bg1_");
            GUILayout.EndHorizontal();

            // Row 1: Primary 3D environments
            GUILayout.BeginHorizontal();
            DrawStageFilterBtn("Home", 1);
            DrawStageFilterBtn("Sky/VN", 2);
            DrawStageFilterBtn("Battle", 3);
            DrawStageFilterBtn("Hangar", 4);
            GUILayout.EndHorizontal();

            // Row 2: Gacha, Scout Cut-ins, Tactical Maps, All
            GUILayout.BeginHorizontal();
            DrawStageFilterBtn("Gacha", 5);
            DrawStageFilterBtn("Cut-ins", 6);
            DrawStageFilterBtn("Maps/Etc", 7);
            DrawStageFilterBtn("All", 0);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            bool nextGroup = GUILayout.Toggle(_groupStages, " Grouped");
            if (nextGroup != _groupStages)
            {
                _groupStages = nextGroup;
                _stageListScroll = Vector2.zero;
                _stagePopupScroll = Vector2.zero;
                _stagesDirty = true;
            }
            if (_stageFilterMode == 6 || _stageFilterMode == 0)
            {
                bool nextOnlyAct = GUILayout.Toggle(_onlyActiveActressStages, " Active Actress");
                if (nextOnlyAct != _onlyActiveActressStages)
                {
                    _onlyActiveActressStages = nextOnlyAct;
                    _stageListScroll = Vector2.zero;
                    _stagePopupScroll = Vector2.zero;
                    _stagesDirty = true;
                }
            }
            if (_groupStages && GUILayout.Button("Expand", _resetBtnStyle, GUILayout.Width(58), GUILayout.Height(20)))
            {
                foreach (var s in _filteredStages)
                {
                    GetStageGroupInfo(s, out string gk, out _);
                    _expandedStageGroups.Add(gk);
                }
                _stagesDirty = true;
            }
            if (_groupStages && GUILayout.Button("Collapse", _resetBtnStyle, GUILayout.Width(64), GUILayout.Height(20)))
            {
                _expandedStageGroups.Clear();
                _stageListScroll = Vector2.zero;
                _stagePopupScroll = Vector2.zero;
                _stagesDirty = true;
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Search:", _smallLabelStyle, GUILayout.Width(54));
            string nextStageSearch = GUILayout.TextField(_stageSearch, _textFieldStyle, GUILayout.ExpandWidth(true), GUILayout.MinWidth(80));
            if (nextStageSearch != _stageSearch)
            {
                _stageSearch = nextStageSearch;
                _stageListScroll = Vector2.zero;
                _stagePopupScroll = Vector2.zero;
                _stagesDirty = true;
            }
            if (!string.IsNullOrEmpty(_stageSearch) && GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(24), GUILayout.Height(21)))
            {
                _stageSearch = string.Empty;
                _stageListScroll = Vector2.zero;
                _stagePopupScroll = Vector2.zero;
                _stagesDirty = true;
            }
            GUILayout.EndHorizontal();

            if (_stagesDirty && Event.current.type == EventType.Layout)
                RebuildFilteredStages();
        }

        private void DrawStageFilterBtn(string label, int mode)
        {
            if (GUILayout.Button(label, _stageFilterMode == mode ? _btnActiveStyle : _btnStyle, GUILayout.Height(22)) && _stageFilterMode != mode)
            {
                _stageFilterMode = mode;
                _stageListScroll = Vector2.zero;
                _stagePopupScroll = Vector2.zero;
                _stagesDirty = true;
            }
        }

        private void DrawStageVirtualList(ref Vector2 scrollPos, ref int visFirst, ref int visLast, float heightPx, bool useFixedHeight)
        {
            const float stgRowH = 24f;
            const float stgRowStride = 26f;
            int totalRows = _virtualStageRows.Count;
            if (Event.current.type == EventType.Layout)
            {
                if (totalRows > 0)
                {
                    visFirst = Mathf.Clamp(Mathf.FloorToInt(scrollPos.y / stgRowStride) - 2, 0, totalRows - 1);
                    visLast = Mathf.Clamp(Mathf.CeilToInt((scrollPos.y + heightPx + 20f) / stgRowStride) + 3, 0, totalRows - 1);
                }
                else
                {
                    visFirst = 0;
                    visLast = -1;
                }
            }
            int sFirst = visFirst;
            int sLast = Mathf.Min(visLast, totalRows - 1);

            scrollPos = useFixedHeight
                ? GUILayout.BeginScrollView(scrollPos, GUILayout.Height(heightPx))
                : GUILayout.BeginScrollView(scrollPos);

            if (totalRows > 0 && sLast >= sFirst)
            {
                if (sFirst > 0)
                    GUILayout.Space(sFirst * stgRowStride);

                string activeStageId = _stageLoader?.CurrentStage?.stageId;
                string activeSkyId = _stageLoader?.CurrentSkyBg?.stageId;
                for (int i = sFirst; i <= sLast; i++)
                {
                    var row = _virtualStageRows[i];
                    if (row.IsHeader)
                    {
                        var hst = row.IsExpanded ? _btnActiveStyle : _btnStyle;
                        hst.alignment = TextAnchor.MiddleLeft;
                        if (GUILayout.Button(row.Label, hst, GUILayout.Height(stgRowH)))
                        {
                            if (!_expandedStageGroups.Remove(row.GroupKey))
                                _expandedStageGroups.Add(row.GroupKey);
                            _stagesDirty = true;
                        }
                    }
                    else
                    {
                        var stg = row.Stage;
                        bool isSelected = string.Equals(activeStageId, stg.stageId, StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(activeSkyId, stg.stageId, StringComparison.OrdinalIgnoreCase);
                        var st = isSelected ? _btnActiveStyle : _btnStyle;
                        st.alignment = TextAnchor.MiddleLeft;
                        if (GUILayout.Button(row.Label, st, GUILayout.Height(stgRowH)))
                            StartCoroutine(LoadStageTask(stg));
                    }
                }

                if (sLast < totalRows - 1)
                    GUILayout.Space((totalRows - 1 - sLast) * stgRowStride);
            }
            GUILayout.EndScrollView();
        }

        private void DrawPersistentAssetFolderBar(float innerW)
        {
            float fixedButtonsW = 46f + 56f + 42f + 42f + (_isReady ? 28f : 0f) + 28f;
            float fieldW = Mathf.Max(80f, innerW - fixedButtonsW);

            GUILayout.BeginHorizontal(GUILayout.MaxWidth(innerW));
            GUILayout.Label("Assets:", _smallLabelStyle, GUILayout.Width(46));
            GUI.SetNextControlName("AssetFolderField");
            _customAssetPathInput = GUILayout.TextField(_customAssetPathInput ?? string.Empty, _textFieldStyle, GUILayout.Width(fieldW), GUILayout.Height(22));
            if (GUILayout.Button("Browse", _resetBtnActiveStyle, GUILayout.Width(56), GUILayout.Height(22)))
            {
                string picked = WindowsFolderPicker.PickFolder("Select Alice Gear Aegis Cache or AGA Helper Decrypted Asset Folder");
                if (!string.IsNullOrEmpty(picked))
                {
                    _customAssetPathInput = picked;
                    ApplyCustomAssetFolder(picked);
                }
            }
            if (GUILayout.Button("Load", _resetBtnStyle, GUILayout.Width(42), GUILayout.Height(22)))
                ApplyCustomAssetFolder(_customAssetPathInput);
            if (GUILayout.Button("Auto", _resetBtnStyle, GUILayout.Width(42), GUILayout.Height(22)))
            {
                string defPath = AliceGearLocator.ResetToDefaultAssetPath();
                _customAssetPathInput = defPath ?? AliceGearLocator.GetDefaultAssetPath();
                StartCoroutine(InitializeRoutine(forceReindex: false, tryRestoreSavedScene: true));
            }
            if (_isReady && GUILayout.Button("↻", _resetBtnStyle, GUILayout.Width(28), GUILayout.Height(22)))
                StartCoroutine(InitializeRoutine(forceReindex: true, tryRestoreSavedScene: true));
            GUILayout.EndHorizontal();
        }

        private void DrawActressMoveBar()
        {
            var slot = ActiveSlot;
            if (slot == null) return;

            GUILayout.BeginArea(_moveBarRect, _panelStyle);
            GUILayout.BeginHorizontal();
            GUILayout.Label($"Move Mode [M]: {slot.ShortLabel}  (L-Drag: Move XZ | R-Drag: Rotate | Scroll: Height | Shift-Drag anytime)", _smallLabelStyle);
            if (GUILayout.Button("Done [M]", _btnActiveStyle, GUILayout.Width(76), GUILayout.Height(22)))
                _actressMoveMode = false;
            GUILayout.EndHorizontal();

            GUILayout.Space(2);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("←", _resetBtnStyle, GUILayout.Width(30), GUILayout.Height(22))) NudgeActiveActress(new Vector3(-0.15f, 0f, 0f));
            if (GUILayout.Button("→", _resetBtnStyle, GUILayout.Width(30), GUILayout.Height(22))) NudgeActiveActress(new Vector3(0.15f, 0f, 0f));
            if (GUILayout.Button("↑ Fwd", _resetBtnStyle, GUILayout.Width(54), GUILayout.Height(22))) NudgeActiveActress(new Vector3(0f, 0f, 0.15f));
            if (GUILayout.Button("↓ Back", _resetBtnStyle, GUILayout.Width(58), GUILayout.Height(22))) NudgeActiveActress(new Vector3(0f, 0f, -0.15f));
            if (GUILayout.Button("Up", _resetBtnStyle, GUILayout.Width(36), GUILayout.Height(22))) NudgeActiveActress(new Vector3(0f, 0.10f, 0f));
            if (GUILayout.Button("Down", _resetBtnStyle, GUILayout.Width(48), GUILayout.Height(22))) NudgeActiveActress(new Vector3(0f, -0.10f, 0f));
            if (GUILayout.Button("Floor Y=0", _resetBtnStyle, GUILayout.Width(74), GUILayout.Height(22)))
            {
                slot.Position = new Vector3(slot.Position.x, slot.DefaultPosition.y, slot.Position.z);
                slot.ApplyTransform();
            }
            if (GUILayout.Button("↶ -45°", _resetBtnStyle, GUILayout.Width(56), GUILayout.Height(22))) NudgeActiveActress(Vector3.zero, -45f);
            if (GUILayout.Button("↷ +45°", _resetBtnStyle, GUILayout.Width(56), GUILayout.Height(22))) NudgeActiveActress(Vector3.zero, 45f);
            if (GUILayout.Button("Face Cam", _resetBtnStyle, GUILayout.Width(72), GUILayout.Height(22)) && _mainCamera != null)
            {
                Vector3 toCam = _mainCamera.transform.position - slot.Position;
                toCam.y = 0f;
                if (toCam.sqrMagnitude > 0.001f)
                {
                    slot.Yaw = Quaternion.LookRotation(toCam.normalized, Vector3.up).eulerAngles.y;
                    slot.ApplyTransform();
                }
            }
            if (GUILayout.Button("Reset", _resetBtnStyle, GUILayout.Width(54), GUILayout.Height(22)))
            {
                slot.Position = slot.DefaultPosition;
                slot.Yaw = slot.DefaultYaw;
                slot.ApplyTransform();
            }
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
        }

        private void DrawActressSwitcherBar()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label($"Scene Actresses ({_slots.Count}/{MaxActresses})", _smallLabelStyle);
            if (GUILayout.Button(_actressMoveMode ? "Move: ON" : "Move [M]", _actressMoveMode ? _btnActiveStyle : _btnStyle, GUILayout.Width(82), GUILayout.Height(23)))
                _actressMoveMode = !_actressMoveMode;
            if (_slots.Count < MaxActresses && GUILayout.Button("+ Add", _btnActiveStyle, GUILayout.Width(58), GUILayout.Height(23)))
                StartCoroutine(AddActressSlotTask());
            if (_slots.Count > 1 && GUILayout.Button("Remove", _resetBtnStyle, GUILayout.Width(60), GUILayout.Height(23)))
                RemoveActiveSlot();
            if (_slots.Count > 1 && GUILayout.Button("Frame", _resetBtnStyle, GUILayout.Width(54), GUILayout.Height(23)))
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
                    if (GUILayout.Button(lbl, st, GUILayout.Height(24)))
                        SelectSlot(j, focusCamera: true);
                }
                GUILayout.EndHorizontal();
            }
        }

        private void DrawTabButton(string label, DrawerTab tab)
        {
            var style = _activeTab == tab ? _btnActiveStyle : _btnStyle;
            style.alignment = TextAnchor.MiddleCenter;
            if (GUILayout.Button(label, style, GUILayout.Height(27)))
                _activeTab = tab;
        }

        private AvatarAssembler.GearRecolorSettings GetActiveGearPaint()
        {
            switch (_gearPaintTarget)
            {
                case 1: return _assembler.ShotWeaponPaint;
                case 2: return _assembler.MeleeWeaponPaint;
                case 4: return _assembler.BottomGearPaint;
                default: return _assembler.TopGearPaint;
            }
        }

        private void SyncAndApplyGearPaint(AvatarAssembler.GearRecolorSettings src)
        {
            if (_gearPaintTarget == 0)
            {
                _assembler.ShotWeaponPaint.CopyFrom(src);
                _assembler.MeleeWeaponPaint.CopyFrom(src);
                _assembler.TopGearPaint.CopyFrom(src);
                _assembler.BottomGearPaint.CopyFrom(src);
            }
            _assembler.ApplyGearRecolor();
        }

        private static Color GetChannelColor(AvatarAssembler.GearRecolorSettings p, int ch)
        {
            switch (ch)
            {
                case 1: return p.ColorB;
                case 2: return p.ColorC;
                case 3: return p.ColorD;
                default: return p.ColorA;
            }
        }

        private static void SetChannelColor(AvatarAssembler.GearRecolorSettings p, int ch, Color c)
        {
            switch (ch)
            {
                case 1: p.ColorB = c; break;
                case 2: p.ColorC = c; break;
                case 3: p.ColorD = c; break;
                default: p.ColorA = c; break;
            }
        }

        private void ApplyActressThemePreset(AvatarAssembler.GearRecolorSettings paint, Color imageCol, bool applyToAllSlots)
        {
            Color.RGBToHSV(imageCol, out float h, out float s, out float v);

            // Harmonious 4-zone AGA mecha palette derived from the actress's official imageColor:
            // A (Main Armor): Clean pearl/off-white subtly tinted by the actress's hue
            float mainSat = s < 0.12f ? 0.04f : Mathf.Clamp(s * 0.20f, 0.06f, 0.22f);
            Color colA = Color.HSVToRGB(h, mainSat, 0.93f);

            // B (Sub Armor / Trim): The actress's vibrant signature color for accent plates & stripes
            float subSat = s < 0.10f ? s : Mathf.Clamp(s * 1.05f, 0.45f, 0.95f);
            float subVal = Mathf.Clamp(v, 0.45f, 0.92f);
            Color colB = Color.HSVToRGB(h, subSat, subVal);

            // C (Mechanical Frame / Joints): Deep harmonized gunmetal
            float frameHue = (h + 0.04f) % 1f;
            float frameSat = Mathf.Clamp(s * 0.25f, 0.08f, 0.24f);
            Color colC = Color.HSVToRGB(frameHue, frameSat, 0.20f);

            // D (Energy Glow / Thrusters): Luminous shifted accent glow
            float glowHue = (h + 0.13f) % 1f;
            Color colD = Color.HSVToRGB(glowHue, 0.88f, 1.00f);

            paint.Enabled = true;
            paint.ColorA = new Color(colA.r, colA.g, colA.b, 0.82f);
            paint.ColorB = new Color(colB.r, colB.g, colB.b, 0.92f);
            paint.ColorC = new Color(colC.r, colC.g, colC.b, 0.72f);
            paint.ColorD = new Color(colD.r, colD.g, colD.b, 0.88f);
            paint.HueShift = 0f;
            paint.Saturation = 1f;
            paint.Brightness = 1f;

            if (applyToAllSlots)
            {
                _gearPaintTarget = 0; // All 全体 (Shot + Melee + Top + Btm)
                _assembler.ShotWeaponPaint.CopyFrom(paint);
                _assembler.MeleeWeaponPaint.CopyFrom(paint);
                _assembler.TopGearPaint.CopyFrom(paint);
                _assembler.BottomGearPaint.CopyFrom(paint);
            }
            _assembler.ApplyGearRecolor();
        }

        private void DrawGearPaintPanel()
        {
            if (_assembler == null) return;
            if (_whiteTex == null) _whiteTex = MakeTex(Color.white);
            EnsureCsPalette();

            GUILayout.BeginVertical(GUI.skin.box);
            GUILayout.BeginHorizontal();
            GUILayout.Label("PAINT // カスタムカラー (AGA CS)", _headerStyle, GUILayout.ExpandWidth(true));
            if (GUILayout.Button("Default", _resetBtnStyle, GUILayout.Width(54), GUILayout.Height(20)))
            {
                if (_gearPaintTarget == 0)
                {
                    _assembler.ShotWeaponPaint.Reset();
                    _assembler.MeleeWeaponPaint.Reset();
                    _assembler.TopGearPaint.Reset();
                    _assembler.BottomGearPaint.Reset();
                }
                else
                {
                    GetActiveGearPaint().Reset();
                }
                _assembler.ApplyGearRecolor();
                _statusText = "Reset gear/weapon paint to default";
            }
            GUILayout.EndHorizontal();

            // Target selector: All (全体一括) / Shot / Melee / Top / Bottom
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("All 全体", _gearPaintTarget == 0 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21))) _gearPaintTarget = 0;
            if (GUILayout.Button("Shot",     _gearPaintTarget == 1 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21))) _gearPaintTarget = 1;
            if (GUILayout.Button("Melee",    _gearPaintTarget == 2 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21))) _gearPaintTarget = 2;
            if (GUILayout.Button("Top",      _gearPaintTarget == 3 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21))) _gearPaintTarget = 3;
            if (GUILayout.Button("Btm",      _gearPaintTarget == 4 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21))) _gearPaintTarget = 4;
            GUILayout.EndHorizontal();

            var paint = GetActiveGearPaint();
            bool changed = false;
            Color prevGuiCol = GUI.color;

            // Enable + Protect Skin + Finish (Matte / Glossy / Metallic)
            GUILayout.BeginHorizontal();
            bool nextEnabled = GUILayout.Toggle(paint.Enabled, " Paint", GUILayout.Width(62));
            if (nextEnabled != paint.Enabled) { paint.Enabled = nextEnabled; changed = true; }
            bool nextSkin = GUILayout.Toggle(paint.ProtectSkin, " Keep Skin", GUILayout.Width(82));
            if (nextSkin != paint.ProtectSkin) { paint.ProtectSkin = nextSkin; changed = true; }
            if (GUILayout.Button("Matte",  paint.Finish == 0 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20))) { paint.Finish = 0; paint.Enabled = true; changed = true; }
            if (GUILayout.Button("Glossy", paint.Finish == 1 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20))) { paint.Finish = 1; paint.Enabled = true; changed = true; }
            if (GUILayout.Button("Metal",  paint.Finish == 2 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20))) { paint.Finish = 2; paint.Enabled = true; changed = true; }
            GUILayout.EndHorizontal();

            // 4 Color Channel Tabs: A (Main), B (Sub), C (Frame), D (Glow)
            string[] chNames = { "A Main", "B Sub", "C Frame", "D Glow" };
            GUILayout.BeginHorizontal();
            for (int ch = 0; ch < 4; ch++)
            {
                Color c = GetChannelColor(paint, ch);
                GUILayout.BeginHorizontal(GUILayout.Height(21));
                Rect sw = GUILayoutUtility.GetRect(10f, 20f, GUILayout.Width(10f));
                GUI.color = c.a > 0.01f ? new Color(c.r, c.g, c.b, 1f) : new Color(0.35f, 0.38f, 0.42f, 1f);
                GUI.DrawTexture(sw, _whiteTex);
                GUI.color = prevGuiCol;
                if (GUILayout.Button(chNames[ch], _gearPaintChannel == ch ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                    _gearPaintChannel = ch;
                GUILayout.EndHorizontal();
            }
            GUILayout.EndHorizontal();

            // Active Actress Own Color Preset (アクトレスカラー)
            string activeActId = _assembler.CurrentBody?.actressId ?? _assembler.CurrentTopGear?.actressId ?? _assembler.CurrentBottomGear?.actressId;
            string activeActName = _assembler.CurrentBody?.actressName ?? "Actress";
            if (!string.IsNullOrEmpty(activeActId) && _catalog != null && _catalog.TryGetActressColor(activeActId, out Color ownCol))
            {
                GUILayout.BeginHorizontal();
                Rect ownSw = GUILayoutUtility.GetRect(22f, 22f, GUILayout.Width(22f));
                GUI.color = ownCol;
                GUI.DrawTexture(ownSw, _whiteTex);
                GUI.color = prevGuiCol;
                if (GUILayout.Button($"★ アクトレスカラー: {activeActName} (All 4)", _btnActiveStyle, GUILayout.Height(22)))
                {
                    ApplyActressThemePreset(paint, ownCol, applyToAllSlots: true);
                    _statusText = $"Applied {activeActName} 4-zone actress theme to all gear & weapons";
                }
                GUILayout.EndHorizontal();
            }

            // AGA CS Numbered Color Palette Grid (10 cols x 6 rows, Page 1: 00-59, Page 2: 60-119)
            GUILayout.BeginHorizontal();
            GUILayout.Label($"Palette ({chNames[_gearPaintChannel]}):", _smallLabelStyle, GUILayout.ExpandWidth(true));
            if (GUILayout.Button("00-59",  _gearPalettePage == 0 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(52), GUILayout.Height(19))) _gearPalettePage = 0;
            if (GUILayout.Button("60-119", _gearPalettePage == 1 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(56), GUILayout.Height(19))) _gearPalettePage = 1;
            GUILayout.EndHorizontal();

            int pageBase = _gearPalettePage * 60;
            for (int r = 0; r < 6; r++)
            {
                GUILayout.BeginHorizontal();
                for (int c = 0; c < 10; c++)
                {
                    int idx = pageBase + r * 10 + c;
                    Color tileCol = _csPaletteColors[idx];
                    GUI.backgroundColor = tileCol;
                    Color prevContent = GUI.contentColor;
                    float luma = tileCol.r * 0.299f + tileCol.g * 0.587f + tileCol.b * 0.114f;
                    GUI.contentColor = luma > 0.55f ? Color.black : Color.white;
                    if (GUILayout.Button(idx.ToString(), _resetBtnStyle, GUILayout.Height(19)))
                    {
                        Color cur = GetChannelColor(paint, _gearPaintChannel);
                        float str = cur.a > 0.05f ? cur.a : (_gearPaintChannel == 0 ? 0.85f : 0.75f);
                        SetChannelColor(paint, _gearPaintChannel, new Color(tileCol.r, tileCol.g, tileCol.b, str));
                        paint.Enabled = true;
                        changed = true;
                    }
                    GUI.contentColor = prevContent;
                }
                GUI.backgroundColor = Color.white;
                GUILayout.EndHorizontal();
            }

            // Metallic 520-524 row
            GUILayout.BeginHorizontal();
            for (int m = 0; m < CsMetallicPresets.Length; m++)
            {
                var mp = CsMetallicPresets[m];
                GUI.backgroundColor = mp.Col;
                Color prevContent = GUI.contentColor;
                float luma = mp.Col.r * 0.299f + mp.Col.g * 0.587f + mp.Col.b * 0.114f;
                GUI.contentColor = luma > 0.55f ? Color.black : Color.white;
                if (GUILayout.Button($"{mp.Id} {mp.Name}", _resetBtnStyle, GUILayout.Height(20)))
                {
                    Color cur = GetChannelColor(paint, _gearPaintChannel);
                    float str = cur.a > 0.05f ? cur.a : 0.88f;
                    SetChannelColor(paint, _gearPaintChannel, new Color(mp.Col.r, mp.Col.g, mp.Col.b, str));
                    paint.Finish = 2;
                    paint.Enabled = true;
                    changed = true;
                }
                GUI.contentColor = prevContent;
            }
            GUI.backgroundColor = Color.white;
            GUILayout.EndHorizontal();

            // All Actresses Official ImageColor Picker
            if (_catalog != null && _catalog.ActressColors != null && _catalog.ActressColors.Count > 0)
            {
                if (GUILayout.Button(_gearActressPaletteOpen
                    ? $"Hide All Actress Colors ({_catalog.ActressColors.Count}) ▲"
                    : $"All Actress Colors ({_catalog.ActressColors.Count}) ▼", _resetBtnStyle, GUILayout.Height(21)))
                {
                    _gearActressPaletteOpen = !_gearActressPaletteOpen;
                }

                if (_gearActressPaletteOpen)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Filter:", _smallLabelStyle, GUILayout.Width(40));
                    _gearColorSearch = GUILayout.TextField(_gearColorSearch ?? string.Empty, _textFieldStyle);
                    GUILayout.EndHorizontal();

                    string q = (_gearColorSearch ?? string.Empty).Trim();
                    _gearColorScroll = GUILayout.BeginScrollView(_gearColorScroll, GUILayout.Height(110));
                    int shown = 0;
                    for (int i = 0; i < _catalog.ActressColors.Count; i++)
                    {
                        var ac = _catalog.ActressColors[i];
                        if (!string.IsNullOrEmpty(q) &&
                            ac.actressName.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                            ac.actressId.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        if (shown % 2 == 0) GUILayout.BeginHorizontal();
                        Rect sw = GUILayoutUtility.GetRect(12f, 20f, GUILayout.Width(12f));
                        GUI.color = ac.color;
                        GUI.DrawTexture(sw, _whiteTex);
                        GUI.color = prevGuiCol;
                        if (GUILayout.Button(ac.actressName, _resetBtnStyle, GUILayout.Height(20)))
                        {
                            ApplyActressThemePreset(paint, ac.color, applyToAllSlots: true);
                            _statusText = $"Applied {ac.actressName} 4-zone actress theme to all gear & weapons";
                        }
                        shown++;
                        if (shown % 2 == 0) GUILayout.EndHorizontal();
                    }
                    if (shown % 2 != 0) GUILayout.EndHorizontal();
                    GUILayout.EndScrollView();
                }
            }

            // Active Channel RGB + Strength sliders
            Color chCol = GetChannelColor(paint, _gearPaintChannel);
            float cR = chCol.r, cG = chCol.g, cB = chCol.b, cA = chCol.a;
            changed |= DrawSliderWithReset($"{chNames[_gearPaintChannel]} R", ref cR, 0f, 1f, 1f);
            changed |= DrawSliderWithReset($"{chNames[_gearPaintChannel]} G", ref cG, 0f, 1f, 1f);
            changed |= DrawSliderWithReset($"{chNames[_gearPaintChannel]} B", ref cB, 0f, 1f, 1f);
            changed |= DrawSliderWithReset($"{chNames[_gearPaintChannel]} Str", ref cA, 0f, 1f, _gearPaintChannel == 0 ? 0.85f : 0f);
            SetChannelColor(paint, _gearPaintChannel, new Color(cR, cG, cB, cA));

            // HSV Fine-Tune
            changed |= DrawSliderWithReset("Hue Shift", ref paint.HueShift, -180f, 180f, 0f);
            changed |= DrawSliderWithReset("Saturation", ref paint.Saturation, 0f, 2f, 1f);
            changed |= DrawSliderWithReset("Brightness", ref paint.Brightness, 0.4f, 1.6f, 1f);

            if (changed)
            {
                if (!paint.Enabled && (cA > 0.01f || Mathf.Abs(paint.HueShift) > 0.5f || Mathf.Abs(paint.Saturation - 1f) > 0.01f || Mathf.Abs(paint.Brightness - 1f) > 0.01f))
                    paint.Enabled = true;
                SyncAndApplyGearPaint(paint);
            }

            GUILayout.EndVertical();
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
            if (GUILayout.Button("Export .glb", _resetBtnActiveStyle, GUILayout.Width(74), GUILayout.Height(23)))
                StartExportCurrentActress(asGlb: true);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            _autoPairFaceHair = GUILayout.Toggle(_autoPairFaceHair, " Auto Face/Hair");
            _autoPlayDefaultHomePose = GUILayout.Toggle(_autoPlayDefaultHomePose, " Auto Home Pose");
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            bool nextOpaque = GUILayout.Toggle(_forceOpaqueGear, " Solid Gear");
            if (nextOpaque != _forceOpaqueGear)
            {
                _forceOpaqueGear = nextOpaque;
                ApplyLighting();
            }
            bool nextSkillProps = GUILayout.Toggle(_assembler.ShowGearSkillProps, " Gear Skill Props");
            if (nextSkillProps != _assembler.ShowGearSkillProps)
            {
                _assembler.ShowGearSkillProps = nextSkillProps;
                _assembler.SetDisplayMode(_assembler.DisplayMode);
            }
            GUILayout.EndHorizontal();

            // Top / Bottom Gear Open & Close Switch + AGA CS Gear/Weapon Paint
            if (_assembler.CurrentTopGear != null || _assembler.CurrentBottomGear != null ||
                _assembler.CurrentShotWeapon != null || _assembler.CurrentMeleeWeapon != null)
            {
                GUILayout.BeginHorizontal();
                if (_assembler.CurrentTopGear != null)
                {
                    GUILayout.Label("Top Gear:", _smallLabelStyle, GUILayout.Width(60));
                    bool topOpen = _assembler.TopGearOpen;
                    bool hasTopAnim = _assembler.HasTopGearToggle;
                    if (GUILayout.Button("Close", !topOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
                    {
                        _assembler.SetTopGearOpen(false);
                        _statusText = hasTopAnim ? "Top Gear: Closed" : "Top Gear has no open/close animation";
                        MarkSceneDirty();
                    }
                    if (GUILayout.Button(hasTopAnim ? "Open" : "Open (N/A)", topOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
                    {
                        _assembler.SetTopGearOpen(true);
                        _statusText = hasTopAnim ? "Top Gear: Opened / Deployed" : "Top Gear has no open/close animation";
                        MarkSceneDirty();
                    }
                }
                if (_assembler.CurrentBottomGear != null)
                {
                    GUILayout.Label("Btm Gear:", _smallLabelStyle, GUILayout.Width(60));
                    bool btmOpen = _assembler.BottomGearOpen;
                    bool hasBtmAnim = _assembler.HasBottomGearToggle;
                    if (GUILayout.Button("Close", !btmOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
                    {
                        _assembler.SetBottomGearOpen(false);
                        _statusText = hasBtmAnim ? "Bottom Gear: Closed" : "Bottom Gear has no open/close animation";
                        MarkSceneDirty();
                    }
                    if (GUILayout.Button(hasBtmAnim ? "Open" : "Open (N/A)", btmOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
                    {
                        _assembler.SetBottomGearOpen(true);
                        _statusText = hasBtmAnim ? "Bottom Gear: Opened / Deployed" : "Bottom Gear has no open/close animation";
                        MarkSceneDirty();
                    }
                }
                if (GUILayout.Button(_gearPaintOpen ? "Paint ▲" : "Paint ▼", _gearPaintOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(64), GUILayout.Height(21)))
                    _gearPaintOpen = !_gearPaintOpen;
                GUILayout.EndHorizontal();

                if (_gearPaintOpen)
                    DrawGearPaintPanel();
            }

            for (int row = 0; row < 2; row++)
            {
                GUILayout.BeginHorizontal();
                for (int col = 0; col < 4; col++)
                {
                    int idx = row * 4 + col;
                    PartCategory cat = BrowsableCategories[idx];
                    var style = _selectedCategory == cat ? _btnActiveStyle : _btnStyle;
                    if (GUILayout.Button(CategoryLabels[idx], style, GUILayout.Height(25)))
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
            GUILayout.Label("Search:", _smallLabelStyle, GUILayout.Width(54));
            string nextSearch = GUILayout.TextField(_partSearch, _textFieldStyle, GUILayout.ExpandWidth(true), GUILayout.MinWidth(80));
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
            {
                if (_selectedCategory == PartCategory.Accessory)
                    _assembler.RemoveAccessorySlot(_activeAccessorySlot);
                else
                    _assembler.RemoveCategory(_selectedCategory);
                MarkSceneDirty();
            }
            GUILayout.EndHorizontal();

            // Multi-Slot Accessory Selector (4 slots matching original Alice Gear Aegis Dressing Room)
            if (_selectedCategory == PartCategory.Accessory)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("Acc Slot:", _smallLabelStyle, GUILayout.Width(58));
                for (int s = 0; s < AvatarAssembler.MaxAccessorySlots; s++)
                {
                    bool hasItem = _assembler.GetAccessorySlot(s) != null;
                    string sLabel = hasItem ? $"#{s + 1}●" : $"#{s + 1}";
                    if (GUILayout.Button(sLabel, _activeAccessorySlot == s ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
                        _activeAccessorySlot = s;
                }
                if (_assembler.EquippedAccessoryCount > 0 && GUILayout.Button("Clear All", _resetBtnStyle, GUILayout.Width(62), GUILayout.Height(21)))
                {
                    _assembler.ClearAllAccessories();
                    _statusText = "Cleared all accessory slots.";
                    MarkSceneDirty();
                }
                GUILayout.EndHorizontal();

                if (_assembler.EquippedAccessoryCount > 0)
                {
                    for (int s = 0; s < AvatarAssembler.MaxAccessorySlots; s++)
                    {
                        var eq = _assembler.GetAccessorySlot(s);
                        if (eq == null) continue;
                        GUILayout.BeginHorizontal();
                        bool isCur = _activeAccessorySlot == s;
                        if (GUILayout.Button($"#{s + 1}: {eq.displayName}", isCur ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20), GUILayout.ExpandWidth(true)))
                            _activeAccessorySlot = s;
                        if (GUILayout.Button("×", _resetBtnStyle, GUILayout.Width(22), GUILayout.Height(20)))
                        {
                            _assembler.RemoveAccessorySlot(s);
                            MarkSceneDirty();
                        }
                        GUILayout.EndHorizontal();
                    }

                    // Per-slot Accessory Position / Rotation / Scale Fine-Tune
                    var activeAcc = _assembler.GetAccessorySlot(_activeAccessorySlot);
                    var accOff = _assembler.GetAccessoryOffset(_activeAccessorySlot);
                    if (activeAcc != null && accOff != null)
                    {
                        GUILayout.BeginHorizontal();
                        if (GUILayout.Button(_accAdjustOpen
                            ? $"Adjust Acc #{_activeAccessorySlot + 1} ▲"
                            : $"Adjust Acc #{_activeAccessorySlot + 1} (Pos/Rot/Scale) ▼",
                            _accAdjustOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                        {
                            _accAdjustOpen = !_accAdjustOpen;
                        }
                        if (GUILayout.Button("Reset", _resetBtnStyle, GUILayout.Width(48), GUILayout.Height(20)))
                        {
                            accOff.Reset();
                            _assembler.ApplyAccessoryOffset(_activeAccessorySlot);
                            MarkSceneDirty();
                        }
                        GUILayout.EndHorizontal();

                        if (_accAdjustOpen)
                        {
                            GUILayout.BeginVertical(GUI.skin.box);
                            bool accChg = false;
                            float px = accOff.Position.x, py = accOff.Position.y, pz = accOff.Position.z;
                            float rx = accOff.Rotation.x, ry = accOff.Rotation.y, rz = accOff.Rotation.z;
                            accChg |= DrawSliderWithReset("Pos X (L/R)", ref px, -0.20f, 0.20f, 0f);
                            accChg |= DrawSliderWithReset("Pos Y (U/D)", ref py, -0.20f, 0.20f, 0f);
                            accChg |= DrawSliderWithReset("Pos Z (F/B)", ref pz, -0.20f, 0.20f, 0f);
                            accChg |= DrawSliderWithReset("Rot X (Pitch)", ref rx, -45f, 45f, 0f);
                            accChg |= DrawSliderWithReset("Rot Y (Yaw)", ref ry, -45f, 45f, 0f);
                            accChg |= DrawSliderWithReset("Rot Z (Roll)", ref rz, -45f, 45f, 0f);
                            accChg |= DrawSliderWithReset("Scale", ref accOff.Scale, 0.50f, 1.60f, 1f);
                            if (accChg)
                            {
                                accOff.Position = new Vector3(px, py, pz);
                                accOff.Rotation = new Vector3(rx, ry, rz);
                                _assembler.ApplyAccessoryOffset(_activeAccessorySlot);
                                MarkSceneDirty();
                            }
                            GUILayout.EndVertical();
                        }
                    }
                }
            }

            if (_partsDirty && Event.current.type == EventType.Layout)
                RebuildFilteredParts();

            // Actress grouping controls
            GUILayout.BeginHorizontal();
            bool nextGroup = GUILayout.Toggle(_groupPartsByActress, " By Actress");
            if (nextGroup != _groupPartsByActress)
            {
                _groupPartsByActress = nextGroup;
                _partsScroll = Vector2.zero;
                _partsDirty = true;
            }
            bool nextOnly = GUILayout.Toggle(_onlyActiveActressParts, " Active Only");
            if (nextOnly != _onlyActiveActressParts)
            {
                _onlyActiveActressParts = nextOnly;
                _partsScroll = Vector2.zero;
                _partsDirty = true;
            }
            if (_groupPartsByActress && GUILayout.Button("Expand", _resetBtnStyle, GUILayout.Width(52)))
            {
                foreach (var p in _filteredParts)
                    _expandedActressGroups.Add(GetPartGroupKey(p));
                _partsDirty = true;
            }
            if (_groupPartsByActress && GUILayout.Button("Collapse", _resetBtnStyle, GUILayout.Width(58)))
            {
                _expandedActressGroups.Clear();
                _partsScroll = Vector2.zero;
                _partsDirty = true;
            }
            GUILayout.EndHorizontal();

            string partSummary = _groupPartsByActress
                ? $"Showing {_filteredParts.Count} / {_totalCategoryParts} across {_visibleActressGroupCount} actresses — {ActiveSlot?.ShortLabel}"
                : $"Showing {_filteredParts.Count} / {_totalCategoryParts} cached — {ActiveSlot?.ShortLabel}";
            GUILayout.Label(partSummary, _smallLabelStyle);

            // Virtualized scroll list: renders only the ~25 visible rows even with 1,000+ bodies!
            const float rowHeight = 25f;
            const float rowStride = 27f;
            int totalRows = _virtualPartRows.Count;
            if (Event.current.type == EventType.Layout)
            {
                if (totalRows > 0)
                {
                    float viewHeight = Mathf.Max(220f, Screen.height - 280f);
                    _partsVisFirst = Mathf.Clamp(Mathf.FloorToInt(_partsScroll.y / rowStride) - 2, 0, totalRows - 1);
                    _partsVisLast = Mathf.Clamp(Mathf.CeilToInt((_partsScroll.y + viewHeight) / rowStride) + 4, 0, totalRows - 1);
                }
                else
                {
                    _partsVisFirst = 0;
                    _partsVisLast = -1;
                }
            }
            int firstIdx = _partsVisFirst;
            int lastIdx = Mathf.Min(_partsVisLast, totalRows - 1);

            _partsScroll = GUILayout.BeginScrollView(_partsScroll);
            if (totalRows > 0 && lastIdx >= firstIdx)
            {
                if (firstIdx > 0)
                    GUILayout.Space(firstIdx * rowStride);

                string activeId = GetActiveSlotId(_selectedCategory);
                for (int i = firstIdx; i <= lastIdx; i++)
                {
                    var row = _virtualPartRows[i];
                    if (row.IsHeader)
                    {
                        var hst = row.IsExpanded ? _btnActiveStyle : _btnStyle;
                        hst.alignment = TextAnchor.MiddleLeft;
                        if (GUILayout.Button(row.Label, hst, GUILayout.Height(rowHeight)))
                        {
                            if (!_expandedActressGroups.Remove(row.GroupKey))
                                _expandedActressGroups.Add(row.GroupKey);
                            _partsDirty = true;
                        }
                    }
                    else
                    {
                        var p = row.Part;
                        int accSlotIdx = _selectedCategory == PartCategory.Accessory
                            ? _assembler.FindAccessorySlotIndex(p.partId)
                            : -1;
                        bool isSelected = _selectedCategory == PartCategory.Accessory
                            ? accSlotIdx >= 0
                            : string.Equals(activeId, p.partId, StringComparison.OrdinalIgnoreCase);
                        string rowText = accSlotIdx >= 0 ? $"[#{accSlotIdx + 1}] {row.Label}" : row.Label;
                        var st = isSelected ? _btnActiveStyle : _btnStyle;
                        st.alignment = TextAnchor.MiddleLeft;
                        if (GUILayout.Button(rowText, st, GUILayout.Height(rowHeight)))
                        {
                            if (_selectedCategory == PartCategory.Body)
                                StartCoroutine(LoadBodyTask(p));
                            else
                                StartCoroutine(AttachPartTask(p));
                        }
                    }
                }

                if (lastIdx < totalRows - 1)
                    GUILayout.Space((totalRows - 1 - lastIdx) * rowStride);
            }
            GUILayout.EndScrollView();
        }

        private void DrawAnimationsTab()
        {
            if (_animPlayer == null) return;

            // Main Animation Category Tabs (rearranged with Home first for easy browsing)
            GUILayout.BeginHorizontal();
            SetClipFilterButton("Home", 1);
            SetClipFilterButton("Battle", 3);
            SetClipFilterButton("Demos", 5);
            SetClipFilterButton("Skills", 4);
            SetClipFilterButton("Hangar", 2);
            SetClipFilterButton("All", 0);
            GUILayout.EndHorizontal();

            // Contextual Sub-Tabs inside the active animation category
            DrawAnimSubFilterBar();

            // One-click Home Pose / Battle Intro / Battle Win shortcuts (Free Camera default; optional Demo Cam toggle)
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("▶ Home", _btnStyle, GUILayout.Height(24)))
                StartCoroutine(PlayDefaultHomePoseShortcutTask());
            if (GUILayout.Button("▶ Intro", _btnStyle, GUILayout.Height(24)))
                StartCoroutine(PlayBattleDemoShortcutTask(isWin: false));
            if (GUILayout.Button("▶ Win", _btnStyle, GUILayout.Height(24)))
                StartCoroutine(PlayBattleDemoShortcutTask(isWin: true));
            if (_demoCam != null)
            {
                bool nextDemoCam = GUILayout.Toggle(_demoCam.AutoDemoCameraEnabled, " Demo Cam", GUILayout.Width(96));
                if (nextDemoCam != _demoCam.AutoDemoCameraEnabled)
                {
                    _demoCam.AutoDemoCameraEnabled = nextDemoCam;
                    if (!nextDemoCam) _demoCam.StopDemoCamera();
                    else _demoCam.BindClipPlayback(_animPlayer, ActiveSlot?.Assembler?.CharacterRoot?.transform);
                }
                if (_demoCam.ActiveMode != DemoCameraMode.None && GUILayout.Button("Free", _resetBtnStyle, GUILayout.Width(48), GUILayout.Height(24)))
                    _demoCam.StopDemoCamera();
            }
            GUILayout.EndHorizontal();

            // Replay embedded stage cutscene camera if a Gacha Cut-in stage (cut_gacha_chr_*) is loaded
            if (_stageLoader != null && _stageLoader.HasStage && _stageLoader.CurrentStage != null &&
                _stageLoader.CurrentStage.category == StageCategory.GachaStage && _demoCam != null)
            {
                if (GUILayout.Button("▶ Play Loaded Gacha Cutscene Camera", _btnStyle, GUILayout.Height(24)))
                {
                    if (!_demoCam.PlayStageCutsceneCamera(_stageLoader.StageRoot, _stageLoader.CurrentStage.stageId))
                        _statusText = "Loaded Gacha stage has no embedded camera animation.";
                }
            }

            GUILayout.BeginHorizontal();
            bool nextHide = GUILayout.Toggle(_hideGearSubClips, " Hide gear-only");
            if (nextHide != _hideGearSubClips)
            {
                _hideGearSubClips = nextHide;
                _clipsDirty = true;
            }
            _animPlayer.AutoChainEntryToLoop = GUILayout.Toggle(_animPlayer.AutoChainEntryToLoop, " Entry→Loop");
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            _animPlayer.AutoPairedFaceExpression = GUILayout.Toggle(_animPlayer.AutoPairedFaceExpression, " Auto Paired Face");
            bool nextGfx = GUILayout.Toggle(_specialGfxEnabled, " Special GFX");
            if (nextGfx != _specialGfxEnabled)
            {
                SetSpecialGfxEnabled(nextGfx);
            }
            GUILayout.EndHorizontal();

            if (_specialGfxEnabled)
            {
                if (DrawSliderWithReset("FX Scale", ref _specialGfxScale, 0.1f, 2.5f, 1.0f))
                {
                    for (int i = 0; i < _slots.Count; i++)
                        _slots[i].EffectPlayer?.SetEffectScale(_specialGfxScale);
                }
            }

            if (_slots.Count > 1)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Play All Actresses", _resetBtnStyle, GUILayout.Height(19)))
                    foreach (var s in _slots) s.AnimPlayer?.SetPlaying(true);
                if (GUILayout.Button("Pause All", _resetBtnStyle, GUILayout.Height(19)))
                    foreach (var s in _slots) s.AnimPlayer?.SetPlaying(false);
                GUILayout.EndHorizontal();
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label("Search:", _smallLabelStyle, GUILayout.Width(46));
            string nextSearch = GUILayout.TextField(_clipSearch, _textFieldStyle, GUILayout.ExpandWidth(true), GUILayout.MinWidth(80));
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
            {
                _animPlayer.Stop();
                ActiveSlot?.EffectPlayer?.StopEffects();
                _demoCam?.StopDemoCamera();
            }
            GUILayout.EndHorizontal();

            if (_clipsDirty && Event.current.type == EventType.Layout)
                RebuildFilteredClips();

            string fxTag = _specialGfxEnabled && !string.IsNullOrEmpty(ActiveSlot?.EffectPlayer?.ActiveEffectId)
                ? $" | FX: {ActiveSlot.EffectPlayer.ActiveEffectId}"
                : string.Empty;
            GUILayout.Label($"Showing {_filteredClipPacks.Count} packs/clips — {ActiveSlot?.ShortLabel}{fxTag}", _smallLabelStyle);

            // Virtualized clip scroll list: constant O(1) IMGUI cost even with thousands of clips!
            const float clipRowH = 25f;
            const float clipRowStride = 27f;
            int totalClipRows = _virtualClipRows.Count;
            if (Event.current.type == EventType.Layout)
            {
                if (totalClipRows > 0)
                {
                    float clipViewH = Mathf.Max(220f, Screen.height - 250f);
                    _clipsVisFirst = Mathf.Clamp(Mathf.FloorToInt(_clipsScroll.y / clipRowStride) - 2, 0, totalClipRows - 1);
                    _clipsVisLast = Mathf.Clamp(Mathf.CeilToInt((_clipsScroll.y + clipViewH) / clipRowStride) + 4, 0, totalClipRows - 1);
                }
                else
                {
                    _clipsVisFirst = 0;
                    _clipsVisLast = -1;
                }
            }
            int cFirst = _clipsVisFirst;
            int cLast = Mathf.Min(_clipsVisLast, totalClipRows - 1);

            _clipsScroll = GUILayout.BeginScrollView(_clipsScroll);
            if (totalClipRows > 0 && cLast >= cFirst)
            {
                if (cFirst > 0)
                    GUILayout.Space(cFirst * clipRowStride);

                for (int i = cFirst; i <= cLast; i++)
                {
                    var row = _virtualClipRows[i];
                    if (row.IsPackHeader)
                    {
                        var st = row.IsExpanded ? _btnActiveStyle : _btnStyle;
                        st.alignment = TextAnchor.MiddleLeft;
                        if (GUILayout.Button(row.HeaderLabel, st, GUILayout.Height(clipRowH)))
                        {
                            _expandedClipPackIdx = row.IsExpanded ? -1 : row.PackIndex;
                            _clipsDirty = true;
                        }
                    }
                    else
                    {
                        var entry = row.Entry;
                        bool active = _animPlayer.CurrentClipName == entry.Info.RawName;
                        var cst = active ? _btnActiveStyle : _btnStyle;
                        cst.alignment = TextAnchor.MiddleLeft;
                        bool isNested = row.PackIndex >= 0 && row.PackIndex < _filteredClipPacks.Count && !_filteredClipPacks[row.PackIndex].IsSingle;
                        string btnText = isNested ? "   • " + entry.Info.DisplayLabel : entry.Info.DisplayLabel;
                        if (GUILayout.Button(btnText, cst, GUILayout.Height(clipRowH)))
                            StartCoroutine(PlayClipTask(entry.BundleFile, entry.AssetPath));
                    }
                }

                if (cLast < totalClipRows - 1)
                    GUILayout.Space((totalClipRows - 1 - cLast) * clipRowStride);
            }
            GUILayout.EndScrollView();
        }

        private void SetSpecialGfxEnabled(bool enabled)
        {
            _specialGfxEnabled = enabled;
            for (int i = 0; i < _slots.Count; i++)
                _slots[i].EffectPlayer?.SetEffectsEnabled(enabled);
        }

        private void DrawAnimSubFilterBar()
        {
            GUILayout.BeginHorizontal();
            switch (_clipFilterMode)
            {
                case 1: // Home
                    SetClipSubFilterButton("All", 0);
                    SetClipSubFilterButton("Idle / Poses", 1);
                    SetClipSubFilterButton("Reactions", 2);
                    SetClipSubFilterButton("Loops", 3);
                    break;
                case 3: // Battle
                    SetClipSubFilterButton("All", 0);
                    SetClipSubFilterButton("Shot", 1);
                    SetClipSubFilterButton("Melee", 2);
                    SetClipSubFilterButton("Move", 3);
                    break;
                case 5: // Demos
                    SetClipSubFilterButton("All", 0);
                    SetClipSubFilterButton("Intro", 1);
                    SetClipSubFilterButton("Win", 2);
                    SetClipSubFilterButton("Loop", 3);
                    break;
                case 4: // Skills
                    SetClipSubFilterButton("All", 0);
                    SetClipSubFilterButton("SP Skills", 1);
                    SetClipSubFilterButton("Gear / Etc", 2);
                    break;
                case 2: // Hangar
                    SetClipSubFilterButton("All", 0);
                    SetClipSubFilterButton("Idle", 1);
                    SetClipSubFilterButton("Action", 2);
                    break;
            }

            if (_clipFilterMode == 3 || _clipFilterMode == 4 || _clipFilterMode == 5 || _clipFilterMode == 0)
            {
                bool nextOnlyAct = GUILayout.Toggle(_onlyActiveActressClips, " Active Only", GUILayout.Width(86));
                if (nextOnlyAct != _onlyActiveActressClips)
                {
                    _onlyActiveActressClips = nextOnlyAct;
                    _clipsScroll = Vector2.zero;
                    _clipsDirty = true;
                }
            }
            GUILayout.EndHorizontal();
        }

        private void SetClipSubFilterButton(string label, int subMode)
        {
            if (GUILayout.Button(label, _clipSubFilter == subMode ? _btnActiveStyle : _btnStyle, GUILayout.Height(19)))
            {
                if (_clipSubFilter != subMode)
                {
                    _clipSubFilter = subMode;
                    _clipsScroll = Vector2.zero;
                    _expandedClipPackIdx = -1;
                    _clipsDirty = true;
                }
            }
        }

        private void SetClipFilterButton(string label, int mode)
        {
            if (GUILayout.Button(label, _clipFilterMode == mode ? _btnActiveStyle : _btnStyle, GUILayout.Height(21)))
            {
                if (_clipFilterMode != mode)
                {
                    _clipFilterMode = mode;
                    _clipSubFilter = 0;
                    _clipsScroll = Vector2.zero;
                    _expandedClipPackIdx = -1;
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
                case 5: return cat == AnimCategory.BattleDemo;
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

            if (slot.ActiveFacePresetIdx > 0 && slot.Assembler != null)
            {
                slot.Assembler.UseBlendShapeFaceInBattle = true;
                slot.Assembler.SetFaceRigMode(useHomeBlendShapeFace: true);
            }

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

            slot.AnimPlayer.AutoPairedFaceExpression = GUILayout.Toggle(
                slot.AnimPlayer.AutoPairedFaceExpression,
                $" Auto Paired Face ({slot.AnimPlayer.ActiveAutoExpressionLabel})");

            bool nextUseHomFace = GUILayout.Toggle(_assembler.UseBlendShapeFaceInBattle, " High-Detail 19-BlendShape Face in Battle Mode");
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

            string faceTitle = _assembler.CurrentFace != null ? _assembler.CurrentFace.displayName : face.gameObject.name;
            GUILayout.Label($"Face: {faceTitle} ({face.sharedMesh.blendShapeCount} shapes)", _smallLabelStyle);

            _faceScroll = GUILayout.BeginScrollView(_faceScroll);
            int count = face.sharedMesh.blendShapeCount;
            for (int i = 0; i < count; i++)
            {
                string shapeName = face.sharedMesh.GetBlendShapeName(i);
                string shapeLabel = FormatBlendShapeLabel(shapeName);
                float curr = face.GetBlendShapeWeight(i);
                GUILayout.BeginHorizontal();
                GUILayout.Label(shapeLabel, _smallLabelStyle, GUILayout.Width(148));
                float next = GUILayout.HorizontalSlider(curr, 0f, 100f);
                GUILayout.Label($"{next:F0}", _smallLabelStyle, GUILayout.Width(26));
                if (GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(22)))
                    next = 0f;
                GUILayout.EndHorizontal();

                if (Mathf.Abs(next - curr) > 0.1f)
                {
                    if (!_assembler.UseBlendShapeFaceInBattle)
                    {
                        _assembler.UseBlendShapeFaceInBattle = true;
                        _assembler.SetFaceRigMode(useHomeBlendShapeFace: true);
                    }
                    slot.AnimPlayer.SetBlendShapeOverride(i, next);
                }
            }
            GUILayout.EndScrollView();
        }

        private static string FormatBlendShapeLabel(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return "Shape";
            switch (rawName.ToLowerInvariant())
            {
                case "brow_joy": return "Brow: Happy";
                case "brow_sad": return "Brow: Sad / Worried";
                case "brow_angry": return "Brow: Angry";
                case "brow_huh": return "Brow: Confused";
                case "eyes_pati": return "Eyes: Closed / Blink";
                case "eyes_joy": return "Eyes: Happy Smile";
                case "eyes_surprised": return "Eyes: Surprised";
                case "eyes_huh": return "Eyes: Half-Lidded";
                case "eyes_wobbly": return "Eyes: Wobbly / Flustered";
                case "eyes_left": return "Eyes: Look Left";
                case "eyes_right": return "Eyes: Look Right";
                case "eyes_up": return "Eyes: Look Up";
                case "eyes_down": return "Eyes: Look Down";
                case "mouth_smile": return "Mouth: Gentle Smile";
                case "mouth_joy": return "Mouth: Big Happy";
                case "mouth_sad": return "Mouth: Sad / Frown";
                case "mouth_surprised": return "Mouth: Surprised (O)";
                case "mouth_paku1": return "Mouth: Open Small";
                case "mouth_paku2": return "Mouth: Open Wide";
                default:
                    // Fallback: prettify snake_case -> Title Case
                    string[] tokens = rawName.Split(new[] { '_', '.' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < tokens.Length; i++)
                    {
                        if (tokens[i].Length > 0)
                            tokens[i] = char.ToUpperInvariant(tokens[i][0]) + tokens[i].Substring(1);
                    }
                    return string.Join(" ", tokens);
            }
        }

        private void DrawSceneTab()
        {
            var slot = ActiveSlot;
            _sceneScroll = GUILayout.BeginScrollView(_sceneScroll);

            // 1. Reorganized In-Game 3D Stage Background Browser
            GUILayout.BeginHorizontal();
            GUILayout.Label($"3D Scenes ({_filteredStages.Count}/{_catalog?.Stages.Count ?? 0})", _headerStyle);
            if (GUILayout.Button(_stagePickerOpen ? "List ▴" : "Pop Out ▾", _stagePickerOpen ? _btnActiveStyle : _resetBtnStyle, GUILayout.Width(82), GUILayout.Height(22)))
            {
                _stagePickerOpen = !_stagePickerOpen;
                if (_stagePickerOpen) _bgmPickerOpen = false;
            }
            if (GUILayout.Button("Clear", _resetBtnStyle, GUILayout.Width(54), GUILayout.Height(22)))
                ClearLoadedStage();
            GUILayout.EndHorizontal();

            DrawStageCategoryAndFilterControls();
            DrawStageVirtualList(ref _stageListScroll, ref _stagesVisFirst, ref _stagesVisLast, 210f, useFixedHeight: true);

            // In-Game Stage Spawn Spots & In-Game Camera
            if (_stageLoader != null && _stageLoader.HasStage && (_stageLoader.SpawnSpots.Count > 0 || _stageLoader.HasInGameCamera) && slot != null)
            {
                GUILayout.Space(4);
                GUILayout.BeginHorizontal();
                GUILayout.Label(_stageLoader.SpawnSpots.Count > 0
                    ? $"Move {slot.ShortLabel} to Spot:"
                    : "Stage Camera:", _smallLabelStyle);
                if (GUILayout.Button("In-Game Cam", _resetBtnStyle, GUILayout.Width(86)))
                {
                    if (_stageLoader.SpawnSpots.Count > 0)
                    {
                        int idx = Mathf.Clamp(slot.AssignedSpotIndex, 0, _stageLoader.SpawnSpots.Count - 1);
                        if (_stageLoader.TryGetInGameCameraPose(idx, slot.Position, out Vector3 camPos, out Vector3 lookPos))
                            _orbitCam.AlignToInGameCamera(camPos, lookPos);
                        else
                            SnapSlotToStageSpot(slot, idx, alignCamera: true);
                    }
                    else if (_stageLoader.TryGetInGameCameraPose(-1, slot.Position, out Vector3 camPos, out Vector3 lookPos))
                    {
                        _orbitCam.AlignToInGameCamera(camPos, lookPos);
                    }
                    else
                    {
                        _orbitCam.FocusFullBody();
                    }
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
                if (GUILayout.Button(_actressMoveMode ? "Move: ON" : "Move [M]", _actressMoveMode ? _btnActiveStyle : _resetBtnStyle, GUILayout.Width(68)))
                    _actressMoveMode = !_actressMoveMode;
                slot.Visible = GUILayout.Toggle(slot.Visible, " Visible", GUILayout.Width(64));
                if (GUILayout.Button("Reset", _resetBtnStyle, GUILayout.Width(48)))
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

            // 3. Shading Style Preset (Original AGA vs Gakuen Idolmaster) & Official In-Game Lighting
            GUILayout.Space(8);
            GUILayout.Label("Shading Style Preset", _headerStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Original AGA", _shadingStyleMode == 0 ? _btnActiveStyle : _btnStyle, GUILayout.Height(24)))
                ApplyShadingStylePreset(0);
            if (GUILayout.Button("学マス Gakuen Idolmaster", _shadingStyleMode == 1 ? _btnActiveStyle : _btnStyle, GUILayout.Height(24)))
                ApplyShadingStylePreset(1);
            GUILayout.EndHorizontal();

            if (_shadingStyleMode == 1)
            {
                bool gakuChanged = false;
                gakuChanged |= DrawSliderWithReset("Cel Shadow", ref _gakuShadowStrength, 0f, 1f, 0.72f);
                gakuChanged |= DrawSliderWithReset("Shadow Softness", ref _gakuShadowSoftness, 0.02f, 0.65f, 0.28f);
                gakuChanged |= DrawSliderWithReset("Shadow Offset", ref _gakuShadowOffset, -0.25f, 0.45f, 0.14f);
                gakuChanged |= DrawSliderWithReset("SSS Warmth", ref _gakuSssWarmth, 0f, 1.5f, 0.65f);
                gakuChanged |= DrawSliderWithReset("Idol Rim", ref _gakuRimStrength, 0f, 1.5f, 0.65f);
                if (gakuChanged) ApplyLighting();
            }

            // 3b. Real-Time Shadow Map Resolution & Fine-Tuning
            GUILayout.Space(6);
            GUILayout.Label($"Shadow Quality ({(_shadowResolution > 0 ? _shadowResolution + "px" : "Off")})", _headerStyle);
            bool shadowChanged = false;
            GUILayout.BeginHorizontal();
            int[] shResOpts = { 0, 512, 1024, 2048, 4096, 8192 };
            string[] shResLabels = { "Off", "512", "1K", "2K", "4K", "8K" };
            for (int i = 0; i < shResOpts.Length; i++)
            {
                bool active = _shadowResolution == shResOpts[i];
                if (GUILayout.Button(shResLabels[i], active ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                {
                    _shadowResolution = shResOpts[i];
                    shadowChanged = true;
                    AgaDebugLog.Info("Shadow", $"Shadow map resolution set to {(_shadowResolution > 0 ? _shadowResolution + "px" : "Off")}.");
                }
            }
            GUILayout.EndHorizontal();

            if (_shadowResolution > 0)
            {
                bool prevSelf = _shadowSelfEnabled;
                _shadowSelfEnabled = GUILayout.Toggle(_shadowSelfEnabled, " Character Self-Shadowing (uses shadow map)");
                if (_shadowSelfEnabled != prevSelf) shadowChanged = true;
                shadowChanged |= DrawSliderWithReset("Cast Strength", ref _shadowCastStrength, 0f, 1f, 0.55f);
                shadowChanged |= DrawSliderWithReset("Shadow Dist", ref _shadowDistance, 4f, 40f, 12f);
                shadowChanged |= DrawSliderWithReset("Depth Bias", ref _shadowBias, 0f, 0.10f, 0.015f);
                shadowChanged |= DrawSliderWithReset("Normal Bias", ref _shadowNormalBias, 0f, 1.50f, 0.35f);
            }
            if (shadowChanged)
            {
                ApplyLighting();
                MarkSceneDirty();
            }

            GUILayout.Space(6);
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

            // 4. Physics, Auto-Save Scene & Custom Asset Folder
            GUILayout.Space(8);
            GUILayout.Label("Physics (PhysBone)", _headerStyle);
            GUILayout.BeginHorizontal();
            PhysBone.Body.GlobalPhysicsEnabled = GUILayout.Toggle(PhysBone.Body.GlobalPhysicsEnabled, " Enable Hair/Skirt Sway");
            if (GUILayout.Button("Reset", _resetBtnStyle, GUILayout.Width(58)))
            {
                foreach (var s in _slots)
                {
                    if (s.Assembler?.CharacterRoot == null) continue;
                    foreach (var pb in s.Assembler.CharacterRoot.GetComponentsInChildren<PhysBone.Body>(true))
                        pb.ResetPhysics();
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            GUILayout.Label("Scene Persistence", _headerStyle);
            GUILayout.BeginHorizontal();
            _autoSaveScene = GUILayout.Toggle(_autoSaveScene, " Auto-Save Scene on Exit");
            if (GUILayout.Button("Save Now", _resetBtnStyle, GUILayout.Width(72), GUILayout.Height(22)))
            {
                SaveSceneNow();
                _statusText = $"Saved scene ({_slots.Count} actress(es)).";
            }
            if (GUILayout.Button("Reset Scene", _resetBtnStyle, GUILayout.Width(84), GUILayout.Height(22)))
                ResetSavedSceneToFresh();
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            DrawDebugLoggingSection();

            GUILayout.EndScrollView();
        }

        private void DrawPhotoTab()
        {
            _photoScroll = GUILayout.BeginScrollView(_photoScroll);

            // 1. Shutter (BattleSnapMode.SSExporter-style clean UI-free high-res PNG capture)
            GUILayout.Label("Photo Studio Shutter", _headerStyle);
            GetTargetScreenshotSize(out int shotW, out int shotH);
            GUILayout.BeginHorizontal();
            string[] shotLabels = { "1x", "2x", "4x", "4K", "8K" };
            for (int i = 0; i < shotLabels.Length; i++)
            {
                if (GUILayout.Button(shotLabels[i], _screenshotResMode == i ? _btnActiveStyle : _btnStyle, GUILayout.Height(21)))
                    _screenshotResMode = i;
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button($"Take Clean Photo ({shotW}×{shotH} PNG, No UI)", _btnActiveStyle, GUILayout.Height(28)))
                StartCoroutine(CaptureCleanScreenshotRoutine());
            GUILayout.EndHorizontal();

            // 1a. 3D Model Export (Current Actress -> Rigged .glb or Posed .obj + PNG textures)
            if (ActiveSlot?.Assembler?.CharacterRoot != null)
            {
                GUILayout.Space(8);
                GUILayout.BeginHorizontal();
                GUILayout.Label($"3D Model Export ({ActiveSlot.ShortLabel})", _headerStyle);
                if (GUILayout.Button("Open Folder", _resetBtnStyle, GUILayout.Width(84), GUILayout.Height(21)))
                {
                    string expDir = GetDefaultExportDir();
                    Directory.CreateDirectory(expDir);
                    WindowsFolderPicker.OpenFolderInExplorer(expDir);
                }
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Export Rigged .glb (Blender/Unity)", _btnActiveStyle, GUILayout.Height(25)))
                    StartExportCurrentActress(asGlb: true);
                if (GUILayout.Button("Export Posed .obj", _btnStyle, GUILayout.Width(138), GUILayout.Height(25)))
                    StartExportCurrentActress(asGlb: false);
                GUILayout.EndHorizontal();
            }

            // 1b. Live Viewer Render Resolution (SSAA up to 4x + MSAA + DLAA + Mirror Quality + Display Mode)
            if (_supersampler != null)
            {
                GUILayout.Space(8);
                GUILayout.BeginHorizontal();
                GUILayout.Label($"Viewer Render Quality ({_supersampler.ActiveRenderWidth}×{_supersampler.ActiveRenderHeight})", _headerStyle);
                if (GUILayout.Button("Reset", _resetBtnStyle, GUILayout.Width(52)))
                {
                    _supersampler.SetRenderScale(1.0f);
                    _supersampler.SetMsaaLevel(4);
                    _supersampler.DlaaEnabled = false;
                    _supersampler.DlaaSharpness = 0.35f;
                    PlanarMirrorRenderer.GlobalMirrorScale = 1.0f;
                    PlanarMirrorRenderer.GlobalMirrorGlassSheen = true;
                    _shadowResolution = _shadingStyleMode == 1 ? 2048 : 0;
                    _shadowSelfEnabled = false;
                    _shadowCastStrength = 0.55f;
                    _shadowDistance = 12f;
                    _shadowBias = 0.015f;
                    _shadowNormalBias = 0.35f;
                    _gakuShadowSoftness = 0.28f;
                    _gakuShadowOffset = 0.14f;
                    ApplyLighting();
                }
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.Label("SSAA:", _smallLabelStyle, GUILayout.Width(48));
                float[] scales = { 1.0f, 1.5f, 2.0f, 3.0f, 4.0f };
                string[] scaleNames = { "1.0x", "1.5x", "2.0x", "3.0x", "4.0x" };
                for (int i = 0; i < scales.Length; i++)
                {
                    bool active = Mathf.Abs(_supersampler.RenderScale - scales[i]) < 0.08f;
                    if (GUILayout.Button(scaleNames[i], active ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                    {
                        _supersampler.SetRenderScale(scales[i]);
                        AgaDebugLog.Info("Render", $"SSAA set to {scaleNames[i]} ({_supersampler.ActiveRenderWidth}x{_supersampler.ActiveRenderHeight}).");
                    }
                }
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.Label("MSAA:", _smallLabelStyle, GUILayout.Width(48));
                int[] msaaOpts = { 0, 2, 4, 8 };
                string[] msaaNames = { "Off", "2x", "4x", "8x" };
                for (int i = 0; i < msaaOpts.Length; i++)
                {
                    bool active = _supersampler.MsaaLevel == msaaOpts[i];
                    if (GUILayout.Button(msaaNames[i], active ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                        _supersampler.SetMsaaLevel(msaaOpts[i]);
                }
                GUILayout.EndHorizontal();

                // DLAA: Off | NVIDIA Native (RTX NGX Tensor) | Shader TAA + RCAS
                GUILayout.BeginHorizontal();
                GUILayout.Label("DLAA:", _smallLabelStyle, GUILayout.Width(48));
                DlaaMode curDlaa = _supersampler.CurrentDlaaMode;
                if (GUILayout.Button("Off", curDlaa == DlaaMode.Off ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                {
                    _supersampler.SetDlaaMode(DlaaMode.Off);
                    AgaDebugLog.Info("Render", "DLAA disabled.");
                }
                string nvLabel = _supersampler.IsNvidiaDlaaRunning
                    ? "NVIDIA RTX ✓"
                    : (_supersampler.IsNvidiaDlaaSupported ? "NVIDIA Native" : "NVIDIA (N/A)");
                if (GUILayout.Button(nvLabel, curDlaa == DlaaMode.NvidiaNative ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                {
                    _supersampler.SetDlaaMode(DlaaMode.NvidiaNative);
                    AgaDebugLog.Info("Render", $"DLAA set to NVIDIA Native ({_supersampler.NvidiaDlaaStatus}).");
                }
                if (GUILayout.Button("Shader TAA", curDlaa == DlaaMode.ShaderTaa ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                {
                    _supersampler.SetDlaaMode(DlaaMode.ShaderTaa);
                    AgaDebugLog.Info("Render", "DLAA set to Shader Temporal AA + RCAS.");
                }
                GUILayout.EndHorizontal();

                if (curDlaa == DlaaMode.NvidiaNative)
                {
                    GUILayout.Label($"  NGX Status: {_supersampler.NvidiaDlaaStatus}", _smallLabelStyle);
                }

                if (_supersampler.DlaaEnabled)
                {
                    float sharp = _supersampler.DlaaSharpness;
                    if (DrawSliderWithReset("DLAA Sharpen", ref sharp, 0f, 1f, 0.35f))
                        _supersampler.DlaaSharpness = sharp;
                }

                // Planar Mirror Resolution & Glass Sheen
                GUILayout.BeginHorizontal();
                GUILayout.Label("Mirror:", _smallLabelStyle, GUILayout.Width(48));
                float[] mScales = { 1.0f, 1.5f, 2.0f };
                string[] mLabels = { "1x Native", "1.5x", "2x Ultra" };
                for (int i = 0; i < mScales.Length; i++)
                {
                    bool active = Mathf.Abs(PlanarMirrorRenderer.GlobalMirrorScale - mScales[i]) < 0.08f;
                    if (GUILayout.Button(mLabels[i], active ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                        PlanarMirrorRenderer.GlobalMirrorScale = mScales[i];
                }
                PlanarMirrorRenderer.GlobalMirrorGlassSheen = GUILayout.Toggle(PlanarMirrorRenderer.GlobalMirrorGlassSheen, " Sheen", GUILayout.Width(64));
                GUILayout.EndHorizontal();

                // Real-Time Shadow Map Resolution & Smoothness Quick Controls
                bool photoShadowChg = false;
                GUILayout.BeginHorizontal();
                GUILayout.Label("Shadow:", _smallLabelStyle, GUILayout.Width(48));
                int[] pShOpts = { 0, 512, 1024, 2048, 4096, 8192 };
                string[] pShLbls = { "Off", "512", "1K", "2K", "4K", "8K" };
                for (int i = 0; i < pShOpts.Length; i++)
                {
                    bool active = _shadowResolution == pShOpts[i];
                    if (GUILayout.Button(pShLbls[i], active ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                    {
                        _shadowResolution = pShOpts[i];
                        photoShadowChg = true;
                        AgaDebugLog.Info("Shadow", $"Shadow map resolution set to {(_shadowResolution > 0 ? _shadowResolution + "px" : "Off")}.");
                    }
                }
                bool prevSelfP = _shadowSelfEnabled;
                _shadowSelfEnabled = GUILayout.Toggle(_shadowSelfEnabled, " Self", GUILayout.Width(50));
                if (_shadowSelfEnabled != prevSelfP) photoShadowChg = true;
                GUILayout.EndHorizontal();

                if (_shadingStyleMode == 1)
                {
                    photoShadowChg |= DrawSliderWithReset("Shadow Soft", ref _gakuShadowSoftness, 0.02f, 0.65f, 0.28f);
                    photoShadowChg |= DrawSliderWithReset("Shadow Offset", ref _gakuShadowOffset, -0.25f, 0.45f, 0.14f);
                }
                if (_shadowResolution > 0)
                {
                    photoShadowChg |= DrawSliderWithReset("Shadow Dist", ref _shadowDistance, 4f, 40f, 12f);
                    photoShadowChg |= DrawSliderWithReset("Normal Bias", ref _shadowNormalBias, 0f, 1.50f, 0.35f);
                }
                if (photoShadowChg)
                {
                    ApplyLighting();
                    MarkSceneDirty();
                }

                GUILayout.BeginHorizontal();
                GUILayout.Label("Display:", _smallLabelStyle, GUILayout.Width(54));
                bool isWin = Screen.fullScreenMode == FullScreenMode.Windowed;
                bool isBorderlessMode = Screen.fullScreenMode == FullScreenMode.FullScreenWindow;
                bool isExclusive = Screen.fullScreenMode == FullScreenMode.ExclusiveFullScreen;
                if (GUILayout.Button("Windowed", isWin ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                    SetDisplayMode(FullScreenMode.Windowed);
                if (GUILayout.Button("Borderless [F11]", isBorderlessMode ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                    SetDisplayMode(FullScreenMode.FullScreenWindow);
                if (GUILayout.Button("Exclusive", isExclusive ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                    SetDisplayMode(FullScreenMode.ExclusiveFullScreen);
                GUILayout.EndHorizontal();

                // Graphics Backend Switcher (Vulkan default / Direct3D 12 / Direct3D 11)
                var currApi = SystemInfo.graphicsDeviceType;
                GUILayout.BeginHorizontal();
                GUILayout.Label("GPU API:", _smallLabelStyle, GUILayout.Width(54));
                bool isVk = currApi == UnityEngine.Rendering.GraphicsDeviceType.Vulkan;
                bool isDx12 = currApi == UnityEngine.Rendering.GraphicsDeviceType.Direct3D12;
                bool isDx11 = currApi == UnityEngine.Rendering.GraphicsDeviceType.Direct3D11;
                if (GUILayout.Button(isVk ? "Vulkan ✓" : "Vulkan", isVk ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)) && !isVk)
                    SwitchGraphicsApiAndRelaunch("-force-vulkan", "Vulkan");
                if (GUILayout.Button(isDx12 ? "DX12 ✓" : "DX12", isDx12 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)) && !isDx12)
                    SwitchGraphicsApiAndRelaunch("-force-d3d12", "Direct3D 12");
                if (GUILayout.Button(isDx11 ? "DX11 ✓" : "DX11", isDx11 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)) && !isDx11)
                    SwitchGraphicsApiAndRelaunch("-force-d3d11", "Direct3D 11");
                GUILayout.EndHorizontal();

#if !UNITY_EDITOR
                GUILayout.BeginHorizontal();
                GUILayout.Label("Size:", _smallLabelStyle, GUILayout.Width(54));
                if (GUILayout.Button("720p", _resetBtnStyle, GUILayout.Height(20))) { _lastWindowedWidth = 1280; _lastWindowedHeight = 720; Screen.SetResolution(1280, 720, Screen.fullScreenMode); }
                if (GUILayout.Button("1080p", _resetBtnStyle, GUILayout.Height(20))) { _lastWindowedWidth = 1920; _lastWindowedHeight = 1080; Screen.SetResolution(1920, 1080, Screen.fullScreenMode); }
                if (GUILayout.Button("1440p", _resetBtnStyle, GUILayout.Height(20))) { _lastWindowedWidth = 2560; _lastWindowedHeight = 1440; Screen.SetResolution(2560, 1440, Screen.fullScreenMode); }
                if (GUILayout.Button("4K", _resetBtnStyle, GUILayout.Height(20))) { _lastWindowedWidth = 3840; _lastWindowedHeight = 2160; Screen.SetResolution(3840, 2160, Screen.fullScreenMode); }
                GUILayout.EndHorizontal();
#endif
            }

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

            // 4. Shading Style & Post-FX Color Grading (BattleSnapMode.PostFx + Gakuen Idolmaster)
            if (_photoFx != null)
            {
                GUILayout.Space(8);
                GUILayout.BeginHorizontal();
                GUILayout.Label("Shading Style:", _smallLabelStyle, GUILayout.Width(96));
                if (GUILayout.Button("Original AGA", _shadingStyleMode == 0 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                    ApplyShadingStylePreset(0);
                if (GUILayout.Button("学マス GakuMas", _shadingStyleMode == 1 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                    ApplyShadingStylePreset(1);
                GUILayout.EndHorizontal();

                GUILayout.Space(4);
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
                DrawSliderWithReset("Bloom Glow", ref _photoFx.Bloom, 0f, 1.0f, defFx.Bloom);
                DrawSliderWithReset("BG Bokeh (DOF)", ref _photoFx.BackgroundBokeh, 0f, 1.0f, defFx.Bokeh);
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

            GUILayout.Space(8);
            DrawDebugLoggingSection();

            GUILayout.EndScrollView();
        }

        private void DrawDebugLoggingSection()
        {
            GUILayout.Label("Debug Logging & Diagnostics", _headerStyle);
            GUILayout.BeginHorizontal();
            bool nextDebug = GUILayout.Toggle(AgaDebugLog.Enabled, " Debug Log File");
            if (nextDebug != AgaDebugLog.Enabled)
            {
                AgaDebugLog.Enabled = nextDebug;
                _statusText = nextDebug
                    ? $"Debug logging ON -> {Path.GetFileName(AgaDebugLog.LogFilePath)}"
                    : "Debug logging OFF";
            }

            string logBtnLabel = (AgaDebugLog.ErrorCount > 0 || AgaDebugLog.WarnCount > 0)
                ? $"Console ({AgaDebugLog.ErrorCount}E/{AgaDebugLog.WarnCount}W)"
                : "Console";
            if (GUILayout.Button(logBtnLabel, _debugLogOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(104), GUILayout.Height(22)))
            {
                _debugLogOpen = !_debugLogOpen;
                if (_debugLogOpen)
                {
                    _bgmPickerOpen = false;
                    _stagePickerOpen = false;
                }
            }
            if (GUILayout.Button("Open Log", _resetBtnStyle, GUILayout.Width(68), GUILayout.Height(22)))
            {
                string logDir = Path.GetDirectoryName(AgaDebugLog.LogFilePath);
                if (File.Exists(AgaDebugLog.LogFilePath))
                {
                    try { System.Diagnostics.Process.Start("notepad.exe", "\"" + AgaDebugLog.LogFilePath + "\""); }
                    catch { WindowsFolderPicker.OpenFolderInExplorer(logDir); }
                }
                else
                {
                    WindowsFolderPicker.OpenFolderInExplorer(logDir);
                }
            }
            GUILayout.EndHorizontal();
        }

        private void DrawDebugLogPanel()
        {
            GUILayout.BeginArea(_debugLogRect, _panelStyle);

            GUILayout.BeginHorizontal();
            GUILayout.Label($"Debug Console ({AgaDebugLog.EntryCount} entries | {AgaDebugLog.ErrorCount} err | {AgaDebugLog.WarnCount} warn)", _headerStyle, GUILayout.ExpandWidth(true));
            if (GUILayout.Button("✕", _resetBtnStyle, GUILayout.Width(26), GUILayout.Height(22)))
                _debugLogOpen = false;
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            bool nextDbg = GUILayout.Toggle(AgaDebugLog.Enabled, " Write File", GUILayout.Width(90));
            if (nextDbg != AgaDebugLog.Enabled)
                AgaDebugLog.Enabled = nextDbg;
            if (GUILayout.Button("All", !_debugLogErrorsOnly ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(44), GUILayout.Height(21)))
                _debugLogErrorsOnly = false;
            if (GUILayout.Button("Warn/Err", _debugLogErrorsOnly ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(70), GUILayout.Height(21)))
                _debugLogErrorsOnly = true;
            if (GUILayout.Button("Copy", _resetBtnStyle, GUILayout.Width(48), GUILayout.Height(21)))
            {
                GUIUtility.systemCopyBuffer = AgaDebugLog.BuildFullText();
                _statusText = "Copied debug log to clipboard.";
            }
            if (GUILayout.Button("Clear", _resetBtnStyle, GUILayout.Width(48), GUILayout.Height(21)))
                AgaDebugLog.Clear();
            GUILayout.EndHorizontal();

            GUILayout.Label($"File: {AgaDebugLog.LogFilePath}", _smallLabelStyle);

            var snap = AgaDebugLog.GetSnapshot();
            _debugLogScroll = GUILayout.BeginScrollView(_debugLogScroll);
            Color prevColor = GUI.contentColor;
            for (int i = snap.Length - 1; i >= 0; i--)
            {
                var e = snap[i];
                bool isErr = e.Type == LogType.Error || e.Type == LogType.Exception || e.Type == LogType.Assert;
                bool isWarn = e.Type == LogType.Warning;
                if (_debugLogErrorsOnly && !isErr && !isWarn)
                    continue;

                GUI.contentColor = isErr ? new Color(1f, 0.45f, 0.45f, 1f)
                                 : isWarn ? new Color(1f, 0.85f, 0.40f, 1f)
                                 : new Color(0.86f, 0.90f, 0.96f, 1f);
                GUILayout.Label($"[{e.Timestamp}] [{e.Category}] {e.Message}", _labelStyle);
            }
            GUI.contentColor = prevColor;
            GUILayout.EndScrollView();

            GUILayout.EndArea();
        }

        private void DrawTimelineBar()
        {
            var player = _animPlayer;
            if (player == null) return;

            GUILayout.BeginArea(_timelineRect, _panelStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(player.IsPlaying ? "Pause" : "Play", _btnActiveStyle, GUILayout.Width(62), GUILayout.Height(24)))
                player.SetPlaying(!player.IsPlaying);
            if (GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(28), GUILayout.Height(24)))
            {
                player.ReplayFromStart();
                ActiveSlot?.EffectPlayer?.ReplayActiveEffects();
            }

            GUILayout.Label($"[{ActiveSlot?.ShortLabel}] {player.ActiveStageLabel}  ({player.CurrentTime:F2}s / {player.Duration:F2}s)", _smallLabelStyle);
            if (GUILayout.Button(_specialGfxEnabled ? "FX: On" : "FX: Off", _specialGfxEnabled ? _btnActiveStyle : _resetBtnStyle, GUILayout.Width(60), GUILayout.Height(24)))
                SetSpecialGfxEnabled(!_specialGfxEnabled);
            if (_specialGfxEnabled && GUILayout.Button("FX ↻", _resetBtnStyle, GUILayout.Width(48), GUILayout.Height(24)))
                ActiveSlot?.EffectPlayer?.CycleEffectVariant();
            player.Loop = GUILayout.Toggle(player.Loop, " Loop", GUILayout.Width(62));
            GUILayout.Label($"{player.PlaybackSpeed:F2}x", _smallLabelStyle, GUILayout.Width(40));
            player.PlaybackSpeed = GUILayout.HorizontalSlider(player.PlaybackSpeed, 0.1f, 2.0f, GUILayout.Width(84));
            if (GUILayout.Button("1x", _resetBtnStyle, GUILayout.Width(30), GUILayout.Height(24)))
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
            GUILayout.Label(label, _smallLabelStyle, GUILayout.Width(116));
            float next = GUILayout.HorizontalSlider(value, min, max);
            GUILayout.Label($"{next:F2}", _smallLabelStyle, GUILayout.Width(42));
            if (GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(26), GUILayout.Height(20)))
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
                case PartCategory.Accessory: return _assembler.GetAccessorySlot(_activeAccessorySlot)?.partId;
                default: return null;
            }
        }

        private void GetTargetScreenshotSize(out int width, out int height)
        {
            int maxDim = Mathf.Min(SystemInfo.maxTextureSize, 8192);
            switch (_screenshotResMode)
            {
                case 0: // 1x Window
                    width = Screen.width;
                    height = Screen.height;
                    break;
                case 1: // 2x Window
                    width = Screen.width * 2;
                    height = Screen.height * 2;
                    break;
                case 2: // 4x Window
                    width = Screen.width * 4;
                    height = Screen.height * 4;
                    break;
                case 3: // 4K UHD
                    width = 3840;
                    height = 2160;
                    break;
                case 4: // 8K UHD
                    width = 7680;
                    height = 4320;
                    break;
                default:
                    width = Screen.width * 2;
                    height = Screen.height * 2;
                    break;
            }

            if (width > maxDim || height > maxDim)
            {
                float ratio = Mathf.Min((float)maxDim / width, (float)maxDim / height);
                width = Mathf.Max(64, Mathf.RoundToInt(width * ratio));
                height = Mathf.Max(64, Mathf.RoundToInt(height * ratio));
            }
        }

        private static string GetDefaultExportDir()
        {
            return Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Exports"));
        }

        private void StartExportCurrentActress(bool asGlb)
        {
            var slot = ActiveSlot;
            if (_isBusy || slot?.Assembler?.CharacterRoot == null)
            {
                _statusText = "Load an actress first before exporting 3D model.";
                return;
            }

            string expDir = GetDefaultExportDir();
            Directory.CreateDirectory(expDir);

            var body = slot.Assembler.CurrentBody;
            string rawName = body != null
                ? (!string.IsNullOrEmpty(body.actressName) ? $"{body.actressName}_{body.partId}" : body.partId)
                : $"actress_{slot.Id}";
            string safeBase = ActressModelExporter.SanitizeFileName(rawName);
            string ext = asGlb ? "glb" : "obj";
            string defFile = $"{safeBase}.{ext}";
            string filter = asGlb
                ? "Binary glTF 2.0 (*.glb)\0*.glb\0All Files (*.*)\0*.*\0\0"
                : "Wavefront OBJ (*.obj)\0*.obj\0All Files (*.*)\0*.*\0\0";

            string chosenPath = WindowsFolderPicker.PickSaveFile(
                asGlb ? "Export Current Actress as Rigged .glb (glTF 2.0)" : "Export Current Actress as Posed .obj",
                defFile,
                ext,
                filter,
                expDir);

            if (string.IsNullOrEmpty(chosenPath))
                return;

            StartCoroutine(ExportCurrentActressRoutine(slot.Assembler.CharacterRoot, chosenPath, asGlb));
        }

        private IEnumerator ExportCurrentActressRoutine(GameObject characterRoot, string outputPath, bool asGlb)
        {
            _isBusy = true;
            bool ok = false;
            string msg = string.Empty;

            if (asGlb)
            {
                yield return ActressModelExporter.ExportActressGlbAsync(
                    characterRoot,
                    outputPath,
                    st => _statusText = st,
                    (success, result) => { ok = success; msg = result; });
            }
            else
            {
                yield return ActressModelExporter.ExportActressObjAsync(
                    characterRoot,
                    outputPath,
                    st => _statusText = st,
                    (success, result) => { ok = success; msg = result; });
            }

            _statusText = ok
                ? $"Exported 3D model: {Path.GetFileName(msg)}"
                : msg;
            _isBusy = false;
        }

        private IEnumerator CaptureCleanScreenshotRoutine()
        {
            GetTargetScreenshotSize(out int targetW, out int targetH);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string dir = Path.Combine(Application.dataPath, "..", "Screenshots");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"aga_photo_{stamp}_{targetW}x{targetH}.png");

            yield return new WaitForEndOfFrame();

            string err = null;
            if (_supersampler != null && _supersampler.CaptureHighResPng(file, targetW, targetH, out int aw, out int ah, out err))
            {
                _statusText = $"Saved {aw}×{ah} clean photo: {file}";
            }
            else
            {
                // Fallback to Unity ScreenCapture if offscreen RT allocation fails on low-VRAM GPUs
                _hidingForScreenshot = true;
                yield return new WaitForEndOfFrame();
                ScreenCapture.CaptureScreenshot(file, _screenshotResMode == 0 ? 1 : 2);
                yield return null;
                _hidingForScreenshot = false;
                _statusText = string.IsNullOrEmpty(err)
                    ? $"Saved clean photo: {file}"
                    : $"Saved fallback photo ({err}): {file}";
            }
        }

        private void OnApplicationQuit()
        {
            if (_autoSaveScene)
                SaveSceneNow();
        }

        private void OnDestroy()
        {
            if (_autoSaveScene)
                SaveSceneNow();
            ClearAllSlots();
            _stageLoader?.UnloadAll();
            SyncCameraSkyboxMode();
            _bundles?.Dispose();
        }
    }
}
