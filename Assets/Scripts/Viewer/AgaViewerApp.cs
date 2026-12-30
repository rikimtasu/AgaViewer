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
    public sealed partial class AgaViewerApp : MonoBehaviour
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
                    // Truncating a partId (chr1_052_18_001 -> chr1_05) made it unidentifiable; only trim long actress names.
                    string nm;
                    if (!string.IsNullOrEmpty(body.actressName))
                        nm = body.actressName.Length > 10 ? body.actressName.Substring(0, 10) + "…" : body.actressName;
                    else
                        nm = body.partId ?? "?";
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
            public bool IsUnused;
        }

        private sealed class CachedClipPack
        {
            public string BundleFile;
            public string PackHeader;
            public bool IsSingle;
            public bool IsUnused;
            public List<CachedClipEntry> Clips = new List<CachedClipEntry>();
            public List<CachedClipEntry> VisibleClips = new List<CachedClipEntry>();
        }

        private struct VirtualPartRow
        {
            public bool IsIpHeader;
            public bool IsHeader;
            public string GroupKey;
            public string Label;
            public bool IsExpanded;
            public bool HasUnused;
            public IndexedPart Part;
        }

        private struct VirtualClipRow
        {
            public bool IsPackHeader;
            public int PackIndex;
            public string HeaderLabel;
            public bool IsExpanded;
            public bool IsUnused;
            public CachedClipEntry Entry;
        }

        private struct VirtualStageRow
        {
            public bool IsHeader;
            public string GroupKey;
            public string Label;
            public bool IsExpanded;
            public bool HasUnused;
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
            public float KeyYaw;
            public float KeyPitch;
            public float KeyIntensity;
            public float KeyTemp;
            public float SceneAmbient;
            public float StageExposure;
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
            new FaceExpressionPreset { Label = "Smile", CheekBlush = 0.15f, Shapes = new[] { ("brow_joy", 50f), ("mouth_smile", 100f) } },
            new FaceExpressionPreset { Label = "Happy", CheekBlush = 0.30f, Shapes = new[] { ("brow_joy", 100f), ("eyes_joy", 100f), ("mouth_joy", 100f) } },
            new FaceExpressionPreset { Label = "Shy / Blush", CheekBlush = 0.75f, Shapes = new[] { ("brow_sad", 45f), ("eyes_left", 40f), ("mouth_smile", 100f) } },
            new FaceExpressionPreset { Label = "Embarrassed", CheekBlush = 0.85f, Shapes = new[] { ("brow_sad", 70f), ("eyes_wobbly", 100f), ("mouth_paku1", 45f) } },
            new FaceExpressionPreset { Label = "Angry", CheekBlush = 0f, Shapes = new[] { ("brow_angry", 100f), ("mouth_sad", 100f) } },
            new FaceExpressionPreset { Label = "Battle Shout", CheekBlush = 0f, Shapes = new[] { ("brow_angry", 100f), ("mouth_paku2", 100f) } },
            new FaceExpressionPreset { Label = "Sad", CheekBlush = 0f, Shapes = new[] { ("brow_sad", 100f), ("eyes_down", 45f), ("mouth_sad", 100f) } },
            new FaceExpressionPreset { Label = "Surprised", CheekBlush = 0.10f, Shapes = new[] { ("brow_huh", 100f), ("eyes_surprised", 100f), ("mouth_surprised", 100f) } },
            new FaceExpressionPreset { Label = "Huh?", CheekBlush = 0f, Shapes = new[] { ("brow_huh", 100f), ("eyes_huh", 100f), ("mouth_paku1", 30f) } },
            new FaceExpressionPreset { Label = "Closed Eyes", CheekBlush = 0.10f, Shapes = new[] { ("brow_joy", 35f), ("eyes_pati", 100f), ("mouth_smile", 100f) } },
            new FaceExpressionPreset { Label = "Pout", CheekBlush = 0.35f, Shapes = new[] { ("brow_angry", 60f), ("eyes_right", 75f), ("mouth_sad", 100f) } }
        };

        // Official 9 AGA AvatarAmbientColor presets unified with full 3D scene lighting (calibrated for Gamma color space)
        private static readonly InGameLightPreset[] LightPresets =
        {
            new InGameLightPreset { Label = "Default",      AmbientColor = new Color(1.000f, 1.000f, 1.000f, 1f), RimScale = 1.0f, FillLight = 0.00f, KeyYaw = 155f, KeyPitch = 38f, KeyIntensity = 0.82f, KeyTemp =  0.00f, SceneAmbient = 0.45f, StageExposure = 1.00f },
            new InGameLightPreset { Label = "昼間 Day",      AmbientColor = new Color(1.000f, 0.980f, 1.000f, 1f), RimScale = 1.0f, FillLight = 0.00f, KeyYaw = 148f, KeyPitch = 46f, KeyIntensity = 0.92f, KeyTemp =  0.12f, SceneAmbient = 0.50f, StageExposure = 1.06f },
            new InGameLightPreset { Label = "室内 Indoor",   AmbientColor = new Color(0.988f, 0.988f, 1.000f, 1f), RimScale = 0.9f, FillLight = 0.00f, KeyYaw = 165f, KeyPitch = 52f, KeyIntensity = 0.76f, KeyTemp =  0.05f, SceneAmbient = 0.48f, StageExposure = 0.96f },
            new InGameLightPreset { Label = "夕焼け Sunset", AmbientColor = new Color(1.000f, 0.910f, 0.757f, 1f), RimScale = 1.2f, FillLight = 0.02f, KeyYaw = 115f, KeyPitch = 16f, KeyIntensity = 0.95f, KeyTemp =  0.80f, SceneAmbient = 0.36f, StageExposure = 0.92f },
            new InGameLightPreset { Label = "雪空 Snowy",    AmbientColor = new Color(0.886f, 0.925f, 1.000f, 1f), RimScale = 1.1f, FillLight = 0.02f, KeyYaw = 142f, KeyPitch = 36f, KeyIntensity = 0.80f, KeyTemp = -0.45f, SceneAmbient = 0.54f, StageExposure = 1.04f },
            new InGameLightPreset { Label = "曇り空 Cloudy", AmbientColor = new Color(0.784f, 0.824f, 0.776f, 1f), RimScale = 0.8f, FillLight = 0.00f, KeyYaw = 160f, KeyPitch = 58f, KeyIntensity = 0.62f, KeyTemp = -0.20f, SceneAmbient = 0.46f, StageExposure = 0.86f },
            new InGameLightPreset { Label = "夜 Night",      AmbientColor = new Color(0.745f, 0.745f, 0.729f, 1f), RimScale = 1.2f, FillLight = 0.00f, KeyYaw = 212f, KeyPitch = 28f, KeyIntensity = 0.65f, KeyTemp = -0.72f, SceneAmbient = 0.26f, StageExposure = 0.62f },
            new InGameLightPreset { Label = "闇 Dark",       AmbientColor = new Color(0.557f, 0.537f, 0.561f, 1f), RimScale = 1.4f, FillLight = 0.00f, KeyYaw = 238f, KeyPitch = 20f, KeyIntensity = 0.52f, KeyTemp = -0.55f, SceneAmbient = 0.16f, StageExposure = 0.42f },
            new InGameLightPreset { Label = "シルエット",    AmbientColor = new Color(0.000f, 0.000f, 0.000f, 1f), RimScale = 1.6f, FillLight = 0.00f, KeyYaw = 270f, KeyPitch = 14f, KeyIntensity = 0.18f, KeyTemp = -0.35f, SceneAmbient = 0.06f, StageExposure = 0.25f }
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
        private PhotoCameraPath _cameraPath;
        private NativeVrController _vrController;
        private PhotoPostFx _photoFx;
        private ViewportSupersampler _supersampler;
        private BgmPlayer _bgmPlayer;
        private static readonly int PropAgaActressCount       = Shader.PropertyToID("_AgaActressCount");
        private static readonly int PropAgaActressPos         = Shader.PropertyToID("_AgaActressPos");
        private static readonly int PropAgaAmbientColor       = Shader.PropertyToID("_AgaAmbientColor");
        private static readonly int PropAgaAmbientLight       = Shader.PropertyToID("_AgaAmbientLight");
        private static readonly int PropAgaRimTint            = Shader.PropertyToID("_AgaRimTint");
        private static readonly int PropAgaRimScale           = Shader.PropertyToID("_AgaRimScale");
        private static readonly int PropAgaGlobalLightBoost   = Shader.PropertyToID("_AgaGlobalLightBoost");
        private static readonly int PropAgaGlobalOutlineScale = Shader.PropertyToID("_AgaGlobalOutlineScale");
        private static readonly int PropAgaGlobalCheekBoost   = Shader.PropertyToID("_AgaGlobalCheekBoost");
        private static readonly int PropAgaForceOpaque        = Shader.PropertyToID("_AgaForceOpaque");
        private static readonly int PropAgaStyleMode          = Shader.PropertyToID("_AgaStyleMode");
        private static readonly int PropAgaLightDir           = Shader.PropertyToID("_AgaLightDir");
        private static readonly int PropAgaGakuShadowStrength = Shader.PropertyToID("_AgaGakuShadowStrength");
        private static readonly int PropAgaGakuRimStrength    = Shader.PropertyToID("_AgaGakuRimStrength");
        private static readonly int PropAgaGakuSssWarmth      = Shader.PropertyToID("_AgaGakuSssWarmth");
        private static readonly int PropAgaGakuShadowSoftness = Shader.PropertyToID("_AgaGakuShadowSoftness");
        private static readonly int PropAgaGakuShadowOffset   = Shader.PropertyToID("_AgaGakuShadowOffset");
        private static readonly int PropAgaCastShadowStrength = Shader.PropertyToID("_AgaCastShadowStrength");
        private static readonly int PropAgaSelfShadowEnabled  = Shader.PropertyToID("_AgaSelfShadowEnabled");
        private static readonly int PropAgaStageLightTint     = Shader.PropertyToID("_AgaStageLightTint");
        private static readonly int PropAgaStageExposure      = Shader.PropertyToID("_AgaStageExposure");

        private static readonly int[] ShadowResOptions        = { 0, 512, 1024, 2048, 4096, 8192 };
        private static readonly string[] ShadowResLabels      = { "Off", "512", "1K", "2K", "4K", "8K" };
        private static readonly string[] ShotResLabels        = { "1x", "2x", "4x", "4K", "8K" };
        private static readonly string[] BgPresetLabels       = { "Dark", "Gray", "Light", "Green" };
        private static readonly string[] GearChannelTabNames  = { "A Main", "B Sub", "C Frame", "D Glow" };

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
        private bool _transparentShot;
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
        private bool _autoStageSpotPose = true;
        private int _stageSpotPoseCycle;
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
        private readonly HashSet<string> _expandedIpGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Alice Gear Aegis" };
        private readonly HashSet<string> _expandedDlIpGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Alice Gear Aegis" };
        private bool _showSensitiveInfo = false;
        private bool _groupPartsByActress = true;
        private bool _onlyActiveActressParts;

        private enum PartSortMode
        {
            Default = 0,
            ActressName = 1
        }

        private enum UsageFilterMode
        {
            All = 0,
            InGameOnly = 1,
            UnusedOnly = 2
        }

        private static readonly Color UnusedContentColor = new Color(1.00f, 0.80f, 0.34f, 1f);
        private static readonly Color DummyContentColor  = new Color(0.96f, 0.48f, 0.46f, 1f);
        private static readonly Color UnusedHeaderColor  = new Color(0.96f, 0.88f, 0.62f, 1f);

        private PartSortMode _partSortMode = PartSortMode.Default;
        private UsageFilterMode _partUsageFilter = UsageFilterMode.All;
        private int _totalCategoryUnused;
        private int _totalCategoryDummy;
        private bool _stageOnlyUnused;
        private int _totalUnusedStages;
        private bool _clipOnlyUnused;
        private int _totalUnusedClipPacks;
        private bool _bgmOnlyUnused;
        private int _totalUnusedBgm;
        private bool _partSortDescending = false;
        private string _partIpFilter = string.Empty;
        private string _partSubFilter = string.Empty;
        private bool _partIpPickerOpen;
        private readonly List<string> _availablePartIps = new List<string>();
        private int _activeAccessorySlot;
        private bool _accAdjustOpen;
        private bool _gearPaintOpen;
        private bool _gearGfxOpen;
        private int _gearPaintTarget = 0; // 0=All (全体), 1=Shot, 2=Melee, 3=Top, 4=Btm

        // Photo Mode: Hotsampling, Composition Overlay, Timestop & Frame-Step
        private static readonly string[] HotsampleAspectLabels = { "Window", "16:9", "21:9", "4:3", "1:1", "4:5", "9:16", "Custom" };
        private static readonly float[] HotsampleAspectRatios  = { 0f, 16f / 9f, 21f / 9f, 4f / 3f, 1f, 4f / 5f, 9f / 16f, 0f };
        private static readonly string[] CompGridLabels        = { "Off", "Thirds", "Golden", "Cross" };
        private int _hotsampleAspectIdx = 0;
        private int _customShotWidth = 3840;
        private int _customShotHeight = 2160;
        private string _customShotWText = "3840";
        private string _customShotHText = "2160";
        private int _compositionGridMode = 0;
        private bool _showHotsampleFrame = true;
        private bool _globalTimestop;
        private float _globalTimeScale = 1.0f;
        private bool _hideAllActresses;
        private Texture2D _overlayPixelTex;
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
        private readonly Dictionary<string, CachedClipPack> _clipPackByBundle = new Dictionary<string, CachedClipPack>(StringComparer.OrdinalIgnoreCase);
        private readonly List<VirtualClipRow> _virtualClipRows = new List<VirtualClipRow>();
        private bool _clipsDirty = true;

        private string _stageSearch = string.Empty;
        private int _stageFilterMode = 1; // 1=Home, 2=Sky BG, 3=Battle, 4=Hangar, 5=Gacha, 6=Cut-ins, 7=Maps/Etc, 0=All
        private bool _groupStages = true;
        private struct QuickScenePreset
        {
            public string Label;
            public string Code;
        }

        private static readonly QuickScenePreset[] NamedQuickScenes =
        {
            new QuickScenePreset { Label = "Gym",                    Code = "3001" },
            new QuickScenePreset { Label = "Anniversary",            Code = "1036" },
            new QuickScenePreset { Label = "Kotatsu",                Code = "1028" },
            new QuickScenePreset { Label = "Outdoor Valentine",      Code = "3103" },
            new QuickScenePreset { Label = "Outdoor Cat Day",        Code = "3104" },
            new QuickScenePreset { Label = "Steampunk",              Code = "1081" },
            new QuickScenePreset { Label = "Swimming Track",         Code = "3201" },
            new QuickScenePreset { Label = "Strike Witches Outdoor", Code = "3108" },
            new QuickScenePreset { Label = "Nodoka Reverse",         Code = "1089" },
            new QuickScenePreset { Label = "Podium",                 Code = "3301" },
            new QuickScenePreset { Label = "Miku Podium",            Code = "3302" },
            new QuickScenePreset { Label = "Church",                 Code = "3401" },
            new QuickScenePreset { Label = "Pool",                   Code = "3501" },
            new QuickScenePreset { Label = "BGHS Classroom 1",       Code = "3601" },
            new QuickScenePreset { Label = "BGHS Classroom 2",       Code = "3602" },
            new QuickScenePreset { Label = "Boat Race Track",        Code = "3801" },
            new QuickScenePreset { Label = "Gear Mounting Chair",    Code = "1141" },
            new QuickScenePreset { Label = "PTD Podium",             Code = "3304" },
            new QuickScenePreset { Label = "Gaming Arcade Chair",    Code = "1143" },
            new QuickScenePreset { Label = "Gaianotes",              Code = "1148" },
            new QuickScenePreset { Label = "Horse",                  Code = "1146" }
        };

        private static readonly Dictionary<string, string> NamedSceneByCode = BuildNamedSceneLookup();

        private static Dictionary<string, string> BuildNamedSceneLookup()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < NamedQuickScenes.Length; i++)
                map[NamedQuickScenes[i].Code] = NamedQuickScenes[i].Label;
            return map;
        }

        private static bool TryGetNamedSceneLabel(string stageId, out string label)
        {
            label = null;
            if (string.IsNullOrEmpty(stageId)) return false;
            string[] segs = stageId.Split('_');
            if (segs.Length < 2) return false;
            string prefix = segs[0].ToLowerInvariant();
            if (!prefix.StartsWith("hstg") && !prefix.StartsWith("dstg") && !prefix.StartsWith("pstg"))
                return false;
            return NamedSceneByCode.TryGetValue(segs[1], out label);
        }

        private bool _onlyActiveActressStages;
        private bool _stagePickerOpen;
        private bool _quickSceneDropdownOpen;
        private Vector2 _quickSceneScroll;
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
        private string _customResWText = string.Empty;
        private string _customResHText = string.Empty;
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
        private float _lightTemperature = 0.0f; // -1 Cool Blue .. +1 Warm Gold
        private float _stageExposure = 1.0f;
        private bool _syncStageLighting = true;
        private int _sceneSubTab = 0; // 0 = Stage, 1 = Shading, 2 = Lighting
        private int _photoSubTab = 0; // 0 = Shoot, 1 = Camera, 2 = Grade, 3 = Quality & Export
        private bool _placementOpen = false;
        private bool _stageTransformOpen = false;
        private bool _shadowTuneOpen = false;
        private bool _detailedLightOpen = false;
        private bool _sceneSystemOpen = false;
        private bool _photoTintOpen = false;
        private bool _dofAutoFocus = true;
        private bool _dofFollowFace;
        private float _dofFocusOffset;
        private float _dofManualFocusDist = 2.6f;
        private bool _dofAdvancedOpen = false;
        private string _gearHexInput = "#FFFFFF";
        private int _gearHexLastChannel = -1;
        private Color _gearHexLastColor = new Color(-1f, -1f, -1f, -1f);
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
        private bool _consistentOutlines;
        private float _cheekBlush;
        private bool _forceOpaqueGear = true;
        private float _lightYaw = 155f;
        private float _lightPitch = 38f;
        private float _lightIntensity = 0.82f;
        private float _sceneAmbient = 0.45f;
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
        private GUIStyle _smallWrapLabelStyle;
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
        private Rect _downloaderRect;
        private bool _downloaderOpen;
        private AgaAssetDownloader _assetDownloader;
        private AgaAssetDownloader.MissingScanSummary _missingScan;
        private volatile bool _missingScanRunning;
        private AgaAssetDownloader.MissingScanSummary _pendingMissingScan;
        private readonly Dictionary<string, (int order, List<ActressColorPreset> list)> _cachedDlIps =
            new Dictionary<string, (int, List<ActressColorPreset>)>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _cachedDlIpOrder = new List<string>();
        private string _cachedDlSearchKey;
        private int _cachedDlActressCount = -1;
        private string _downloaderSourceInput = string.Empty;
        private string _downloaderTestResult = string.Empty;
        private AgaAssetDownloader.ManifestCheckResult _manifestCheckResult;
        private string _manifestCheckStatus = string.Empty;
        private bool _dlUiSnapshotReady;
        private AgaAssetDownloader.MissingScanSummary _dlUiMissingScan;
        private bool _dlUiMissingScanRunning;
        private bool _dlUiShowSensitive;
        private bool _dlUiManifestUpdateReady;
        private int _dlUiManifestNextRev;
        private string _dlUiManifestStatus = string.Empty;
        private string _dlUiTestResult = string.Empty;
        private bool _dlUiIsRunning;
        private string _dlUiStatusMessage = string.Empty;
        private float _dlUiProgress;
        private string _downloaderActressSearch = string.Empty;
        private Vector2 _downloaderActressScroll;
        private volatile bool _downloaderPendingRefresh;
        private volatile bool _downloaderPendingStatus;
        private volatile string _downloaderFinishedMsg;
        private string _pendingAutoLoadSceneCode;
        private bool _sceneDownloadScanWaiting;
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
            PartCategory.SpGear,
            PartCategory.Vernier,
            PartCategory.Accessory
        };

        private static readonly string[] CategoryLabels =
        {
            "Body", "Face", "Hair", "Top Gear", "Btm Gear", "Shot Wep", "Melee", "SP Gear", "Vernier", "Acc"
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

            // Optional CLI flag: launch directly into native OpenXR VR (-vr or --vr)
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "-vr", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(args[i], "--vr", StringComparison.OrdinalIgnoreCase))
                {
                    _vrController?.EnterVr();
                    break;
                }
            }
        }

        private void Update()
        {
            if (_sequenceActive)
            {
                if (Input.GetKeyDown(KeyCode.Escape)) _cancelSequence = true;
                return;
            }
            if (_soloRoots != null && (!SoloStillValid() || Input.GetKeyDown(KeyCode.Escape))) ExitSolo();
            if (_previewPlayer != null && (_previewPlayer != _animPlayer || _activeTab != DrawerTab.Face || _previewFace != _assembler?.FaceRenderer))
                FinishExpression(false);
            if (Input.GetKeyDown(KeyCode.Tab))
                _showUI = !_showUI;

            bool altHeld = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            if (Input.GetKeyDown(KeyCode.F11) || (altHeld && Input.GetKeyDown(KeyCode.Return)))
                ToggleBorderlessFullscreen();

            if (Input.GetKeyDown(KeyCode.F9))
                _vrController?.ToggleVr();

            bool typingInField = GUIUtility.keyboardControl != 0;
            if (!typingInField && Input.GetKeyDown(KeyCode.L))
                ToggleMouseLookMode();
            if (!typingInField && Input.GetKeyDown(KeyCode.M))
            {
                _actressMoveMode = !_actressMoveMode;
                if (_actressMoveMode && _orbitCam != null && _orbitCam.MouseLookMode)
                    _orbitCam.SetMouseLookMode(false);
            }
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                if (_orbitCam != null && _orbitCam.MouseLookMode)
                {
                    _orbitCam.SetMouseLookMode(false);
                    _statusText = "Mouse Look: OFF (cursor unlocked)";
                }
                else if (_actressMoveMode)
                {
                    _actressMoveMode = false;
                }
            }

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
            Shader.SetGlobalFloat(PropAgaActressCount, count);
            Shader.SetGlobalVectorArray(PropAgaActressPos, _actressPosBuffer);

            // Sync Photo Mode DoF focus distance with live camera distance when Auto-Focus is ON
            if (_photoFx != null && _orbitCam != null)
            {
                _photoFx.FocusDistance = _dofAutoFocus ? _orbitCam.Distance : _dofManualFocusDist;
                _photoFx.FocusTarget = _dofAutoFocus && _dofFollowFace && ActiveSlot?.LookAt != null ? ActiveSlot.LookAt.Head : null;
                _photoFx.FocusOffset = _dofFocusOffset;
            }

            if (_vrController != null && _orbitCam != null)
                _vrController.CharacterAnchor = _orbitCam.CharacterAnchor;
        }

        private void MarkSceneDirty()
        {
            if (_isReady && !_isRestoringScene)
                _sceneSaveDirty = true;
        }

        private void HandleActressViewportReposition()
        {
            bool shiftHeld = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            bool shiftForMove = shiftHeld && !(_orbitCam != null && (_orbitCam.FreeCamMode || _orbitCam.MouseLookMode));
            bool moveActive = _actressMoveMode || shiftForMove;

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

            _cameraPath = _mainCamera.GetComponent<PhotoCameraPath>();
            if (_cameraPath == null)
                _cameraPath = _mainCamera.gameObject.AddComponent<PhotoCameraPath>();
            _cameraPath.Initialize(_mainCamera, _orbitCam);

            _vrController = gameObject.GetComponent<NativeVrController>();
            if (_vrController == null)
                _vrController = gameObject.AddComponent<NativeVrController>();
            _vrController.Init(_mainCamera, _orbitCam);
            _vrController.OnStatusChanged = msg => _statusText = msg;
            _vrController.OnVrExited = () =>
            {
                if (_mainCamera != null)
                {
                    _mainCamera.fieldOfView = _cameraFov;
                    _mainCamera.ResetAspect();
                    _mainCamera.ResetProjectionMatrix();
                }
                _supersampler?.ForceRefreshRenderTarget();
            };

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
                TryAutoLoadPendingScene();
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
            TryAutoLoadPendingScene();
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
                ExitSolo();
                if (slot.AnimPlayer == _previewPlayer) FinishExpression(false);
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
            ExitSolo();
            FinishExpression(false);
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
            ExitSolo();
            FinishExpression(false);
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

        private string GetPartGroupTitle(IndexedPart p)
        {
            if (p == null) return "Shared / Generic";

            // "[052] Agatsuma Kaede (吾妻 楓)": actress number + official romaji name
            // (actress.json "roma" column via actress_message.json) + Japanese name.
            // Falls back to whichever pieces a part actually carries.
            string roma = p.actressRoma;
            if (string.IsNullOrEmpty(roma) && _catalog != null)
                _catalog.TryGetActressRoma(p.actressId, p.actressName, out roma);

            string jp = p.actressName;
            if (!string.IsNullOrEmpty(roma) && string.Equals(roma, jp, StringComparison.Ordinal))
                jp = null;

            string title = !string.IsNullOrEmpty(roma) ? roma : jp;
            if (string.IsNullOrEmpty(title))
                return !string.IsNullOrEmpty(p.actressId) ? $"Actress #{p.actressId}" : "Shared / Generic";
            if (!string.IsNullOrEmpty(jp) && !string.IsNullOrEmpty(roma))
                title = $"{roma} ({jp})";
            return !string.IsNullOrEmpty(p.actressId) ? $"[{p.actressId}] {title}" : title;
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
            slot.Assembler.OnClipPlayed(clipPath);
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
                if (!b.isOptionalPart && !b.isUnimplemented && !b.isUnusedInGame &&
                    !string.IsNullOrEmpty(b.actressId) && !usedActresses.Contains(b.actressId))
                    return b;
            }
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
            _clipPackByBundle.Clear();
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
                    PackHeader = packHeader,
                    IsSingle = cb.clipPaths.Length == 1,
                    IsUnused = cb.isUnusedInGame
                };

                for (int i = 0; i < cb.clipPaths.Length; i++)
                {
                    string cp = cb.clipPaths[i];
                    ClipLabelInfo info = AnimationLabeler.Describe(cp);
                    string searchExtra = cb.isUnusedInGame ? " [UNUSED] unused" : string.Empty;
                    pack.Clips.Add(new CachedClipEntry
                    {
                        BundleFile = cb.bundleFile,
                        AssetPath = cp,
                        Info = info,
                        IsUnused = cb.isUnusedInGame,
                        SearchKey = info.DisplayLabel + " " + packHeader + " " + cb.groupName + searchExtra
                    });
                }

                _allClipPacks.Add(pack);
                if (!string.IsNullOrEmpty(cb.bundleFile) && !_clipPackByBundle.ContainsKey(cb.bundleFile))
                    _clipPackByBundle.Add(cb.bundleFile, pack);
            }
        }

        /// <summary>
        /// Catalog-resolved pack name (weapon type / actress / pack id) for the bundle the current clip was loaded from.
        /// </summary>
        private string DescribeCurrentClipPack(AvatarAnimationPlayer player)
        {
            if (player == null || string.IsNullOrEmpty(player.CurrentClipBundleFile)) return string.Empty;
            if (!_clipPackByBundle.TryGetValue(player.CurrentClipBundleFile, out var pack) || pack == null) return string.Empty;
            string header = pack.PackHeader ?? string.Empty;
            bool headerHasUnused = header.IndexOf("[UNUSED]", StringComparison.OrdinalIgnoreCase) >= 0;
            string unused = pack.IsUnused && !headerHasUnused ? " [UNUSED]" : string.Empty;
            // Single-clip packs: header is just the clip label again, so only surface the unused status.
            if (pack.IsSingle || string.IsNullOrEmpty(header)) return unused;
            return $"  — {header}{unused}";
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

        private static string GetActressSortKey(IndexedPart p)
        {
            if (p == null) return string.Empty;
            if (!string.IsNullOrEmpty(p.actressReading)) return p.actressReading;
            if (!string.IsNullOrEmpty(p.actressName)) return p.actressName;
            return p.actressId ?? string.Empty;
        }

        private int ComparePartsForCurrentSort(IndexedPart a, IndexedPart b)
        {
            if (_partSortMode == PartSortMode.ActressName)
            {
                bool aHas = !string.IsNullOrEmpty(a.actressId) || !string.IsNullOrEmpty(a.actressName);
                bool bHas = !string.IsNullOrEmpty(b.actressId) || !string.IsNullOrEmpty(b.actressName);
                if (aHas != bHas) return aHas ? -1 : 1;

                int cmpName = string.Compare(GetActressSortKey(a), GetActressSortKey(b), StringComparison.OrdinalIgnoreCase);
                if (cmpName != 0) return _partSortDescending ? -cmpName : cmpName;

                int cmpDisp = string.Compare(a.displayName, b.displayName, StringComparison.OrdinalIgnoreCase);
                if (cmpDisp != 0) return cmpDisp;
                return string.Compare(a.partId, b.partId, StringComparison.OrdinalIgnoreCase);
            }

            // Default order
            if (!_groupPartsByActress && _selectedCategory == PartCategory.Accessory)
            {
                string curAct = ActiveSlot?.Assembler?.CurrentBody?.actressId ?? string.Empty;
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
            }
            return string.Compare(a.partId, b.partId, StringComparison.OrdinalIgnoreCase);
        }

        private bool MatchesPartFilters(IndexedPart p)
        {
            if (p == null) return false;

            // Usage filter (All / In-Game Only / Unused & Dummy Only)
            bool isNotUsedInGame = p.isUnimplemented || p.isUnusedInGame;
            if (_partUsageFilter == UsageFilterMode.InGameOnly && isNotUsedInGame)
                return false;
            if (_partUsageFilter == UsageFilterMode.UnusedOnly && !isNotUsedInGame)
                return false;

            // IP / Franchise filter
            if (!string.IsNullOrEmpty(_partIpFilter))
            {
                string ipName = AgaCatalog.GetActressIpGroup(p.actressId, out _);
                if (_partIpFilter == "__collab__")
                {
                    if (string.IsNullOrEmpty(p.actressId) ||
                        string.Equals(ipName, "Alice Gear Aegis", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ipName, "Shared / Generic", StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                else if (!string.Equals(ipName, _partIpFilter, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            // Contextual sub-filter
            if (!string.IsNullOrEmpty(_partSubFilter))
            {
                if (_selectedCategory == PartCategory.Accessory)
                {
                    if (_partSubFilter == "eyeglasses" && !IsEyeglassesAccessory(p)) return false;
                    if (_partSubFilter == "actress" && string.IsNullOrEmpty(p.actressId)) return false;
                    if (_partSubFilter == "shared" && !string.IsNullOrEmpty(p.actressId)) return false;
                }
                else if (_selectedCategory == PartCategory.ShotWeapon || _selectedCategory == PartCategory.MeleeWeapon)
                {
                    bool tagMatch = !string.IsNullOrEmpty(p.subTag)
                        ? string.Equals(p.subTag, _partSubFilter, StringComparison.OrdinalIgnoreCase)
                        : (!string.IsNullOrEmpty(p.displayName) && p.displayName.IndexOf($"[{_partSubFilter}]", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!tagMatch) return false;
                }
                else
                {
                    string ipName = AgaCatalog.GetActressIpGroup(p.actressId, out _);
                    if (_partSubFilter == "original" && !string.Equals(ipName, "Alice Gear Aegis", StringComparison.OrdinalIgnoreCase)) return false;
                    if (_partSubFilter == "collab" && (string.IsNullOrEmpty(p.actressId) || string.Equals(ipName, "Alice Gear Aegis", StringComparison.OrdinalIgnoreCase))) return false;
                    if (_partSubFilter == "shared" && !string.IsNullOrEmpty(p.actressId)) return false;
                }
            }

            return true;
        }

        private void RebuildFilteredParts()
        {
            _filteredParts.Clear();
            _virtualPartRows.Clear();
            _availablePartIps.Clear();
            _totalCategoryParts = 0;
            _totalCategoryUnused = 0;
            _totalCategoryDummy = 0;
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

            var ipSet = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p.isOptionalPart) continue;
                _totalCategoryParts++;
                if (p.isUnimplemented) _totalCategoryDummy++;
                else if (p.isUnusedInGame) _totalCategoryUnused++;

                string ipNameForList = AgaCatalog.GetActressIpGroup(p.actressId, out int ipOrdForList);
                if (!ipSet.ContainsKey(ipNameForList))
                    ipSet[ipNameForList] = ipOrdForList;

                if (activeActressKey != null)
                {
                    string gk = GetPartGroupKey(p);
                    if (!string.Equals(gk, activeActressKey, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                if (!MatchesPartFilters(p))
                    continue;

                if (!hasSearch ||
                    p.displayName.IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    p.partId.IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (!string.IsNullOrEmpty(p.actressName) && p.actressName.IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (!string.IsNullOrEmpty(p.actressReading) && p.actressReading.IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (!string.IsNullOrEmpty(p.actressRoma) && p.actressRoma.IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (!string.IsNullOrEmpty(p.releaseDate) && p.releaseDate.IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (!string.IsNullOrEmpty(p.subTag) && p.subTag.IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (!string.IsNullOrEmpty(p.unusedReason) && p.unusedReason.IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    ((p.isUnusedInGame || p.isUnimplemented) && "unused".IndexOf(_partSearch, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    _filteredParts.Add(p);
                }
            }

            foreach (var kv in ipSet)
                _availablePartIps.Add(kv.Key);
            _availablePartIps.Sort((a, b) =>
            {
                int cmp = ipSet[a].CompareTo(ipSet[b]);
                return cmp != 0 ? cmp : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            });

            if (!_groupPartsByActress)
            {
                _filteredParts.Sort(ComparePartsForCurrentSort);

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

            // Group parts in 2 levels: IP / Franchise -> Actress -> Parts (with Eyeglasses pinned at top under Acc)
            var groups = new Dictionary<string, (string title, string sortName, string ipGroup, int ipOrder, List<IndexedPart> items, int unusedCount)>(StringComparer.OrdinalIgnoreCase);
            var orderedKeys = new List<string>();
            for (int i = 0; i < _filteredParts.Count; i++)
            {
                var p = _filteredParts[i];
                bool isGlasses = _selectedCategory == PartCategory.Accessory && IsEyeglassesAccessory(p);
                string gk = isGlasses ? "_eyeglasses" : GetPartGroupKey(p);
                if (!groups.TryGetValue(gk, out var bucket))
                {
                    string title = isGlasses ? "★ Eyeglasses / 眼鏡" : GetPartGroupTitle(p);
                    string sortName = isGlasses ? string.Empty : GetActressSortKey(p);
                    int ipOrd;
                    string ipName = isGlasses
                        ? "★ Eyeglasses / 眼鏡"
                        : (gk == "_shared" ? "Shared / Generic" : AgaCatalog.GetActressIpGroup(p.actressId, out ipOrd));
                    ipOrd = isGlasses ? -1 : (gk == "_shared" ? 99 : 0);
                    if (!isGlasses && gk != "_shared")
                        ipName = AgaCatalog.GetActressIpGroup(p.actressId, out ipOrd);
                    bucket = (title, sortName, ipName, ipOrd, new List<IndexedPart>(), 0);
                    groups[gk] = bucket;
                    orderedKeys.Add(gk);
                }
                bucket.items.Add(p);
                if (p.isUnusedInGame || p.isUnimplemented)
                {
                    bucket.unusedCount++;
                    groups[gk] = bucket;
                }
            }

            // Sort items within each actress group
            for (int g = 0; g < orderedKeys.Count; g++)
            {
                string gk = orderedKeys[g];
                groups[gk].items.Sort(ComparePartsForCurrentSort);
            }

            // Organize actress groups under their IP buckets
            var ipBuckets = new Dictionary<string, (int order, List<string> actressKeys, int partCount, int unusedCount)>(StringComparer.OrdinalIgnoreCase);
            var ipOrderList = new List<string>();
            for (int g = 0; g < orderedKeys.Count; g++)
            {
                string gk = orderedKeys[g];
                var b = groups[gk];
                if (!ipBuckets.TryGetValue(b.ipGroup, out var ipb))
                {
                    ipb = (b.ipOrder, new List<string>(), 0, 0);
                    ipBuckets[b.ipGroup] = ipb;
                    ipOrderList.Add(b.ipGroup);
                }
                ipb.actressKeys.Add(gk);
                ipb.partCount += b.items.Count;
                ipb.unusedCount += b.unusedCount;
                ipBuckets[b.ipGroup] = ipb;
            }

            ipOrderList.Sort((a, b) =>
            {
                int cmp = ipBuckets[a].order.CompareTo(ipBuckets[b].order);
                return cmp != 0 ? cmp : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            });

            string curActGroup = (_selectedCategory == PartCategory.Accessory && ActiveSlot?.Assembler?.CurrentBody != null)
                ? GetPartGroupKey(ActiveSlot.Assembler.CurrentBody)
                : null;

            _visibleActressGroupCount = orderedKeys.Count;
            bool hasFilter = !string.IsNullOrEmpty(_partIpFilter) || !string.IsNullOrEmpty(_partSubFilter) || _partUsageFilter != UsageFilterMode.All;
            bool autoExpandAll = hasSearch || activeActressKey != null || orderedKeys.Count == 1 ||
                                 (_partUsageFilter == UsageFilterMode.UnusedOnly && orderedKeys.Count <= 12) ||
                                 (hasFilter && orderedKeys.Count <= 3);

            for (int ipIdx = 0; ipIdx < ipOrderList.Count; ipIdx++)
            {
                string ipName = ipOrderList[ipIdx];
                var ipb = ipBuckets[ipName];
                ipb.actressKeys.Sort((a, b) =>
                {
                    if (_partSortMode == PartSortMode.Default && curActGroup != null)
                    {
                        bool aCur = string.Equals(a, curActGroup, StringComparison.OrdinalIgnoreCase);
                        bool bCur = string.Equals(b, curActGroup, StringComparison.OrdinalIgnoreCase);
                        if (aCur != bCur) return aCur ? -1 : 1;
                    }
                    if (_partSortMode == PartSortMode.ActressName)
                    {
                        int cmpN = string.Compare(groups[a].sortName, groups[b].sortName, StringComparison.OrdinalIgnoreCase);
                        if (cmpN != 0) return _partSortDescending ? -cmpN : cmpN;
                    }
                    return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
                });

                // Special single-bucket groups (Eyeglasses / Shared) don't need a redundant IP wrapper
                bool skipIpHeader = ipName == "★ Eyeglasses / 眼鏡" || ipName == "Shared / Generic" ||
                                    (!string.IsNullOrEmpty(_partIpFilter) && _partIpFilter != "__collab__");
                bool ipExpanded = skipIpHeader || autoExpandAll || _expandedIpGroups.Contains(ipName);

                if (!skipIpHeader)
                {
                    string ipUnusedTag = ipb.unusedCount > 0 ? $" · {ipb.unusedCount} unused" : string.Empty;
                    _virtualPartRows.Add(new VirtualPartRow
                    {
                        IsIpHeader = true,
                        IsHeader = true,
                        GroupKey = ipName,
                        IsExpanded = ipExpanded,
                        HasUnused = ipb.unusedCount > 0,
                        Label = $"{(ipExpanded ? "▼ " : "▶ ")}[{ipName}]  ({ipb.actressKeys.Count} · {ipb.partCount}{ipUnusedTag})"
                    });
                }

                if (!ipExpanded) continue;

                for (int g = 0; g < ipb.actressKeys.Count; g++)
                {
                    string gk = ipb.actressKeys[g];
                    var bucket = groups[gk];
                    bool expanded = autoExpandAll || _expandedActressGroups.Contains(gk);
                    string indent = skipIpHeader ? "" : "  ";
                    string actUnusedTag = bucket.unusedCount > 0 ? $" · {bucket.unusedCount} unused" : string.Empty;

                    _virtualPartRows.Add(new VirtualPartRow
                    {
                        IsIpHeader = false,
                        IsHeader = true,
                        GroupKey = gk,
                        IsExpanded = expanded,
                        HasUnused = bucket.unusedCount > 0,
                        Label = $"{indent}{(expanded ? "▼ " : "▶ ")}{bucket.title} ({bucket.items.Count}{actUnusedTag})"
                    });

                    if (expanded)
                    {
                        for (int k = 0; k < bucket.items.Count; k++)
                        {
                            var p = bucket.items[k];
                            _virtualPartRows.Add(new VirtualPartRow
                            {
                                IsIpHeader = false,
                                IsHeader = false,
                                GroupKey = gk,
                                Label = $"{indent}   • " + TrimActressPrefix(p),
                                Part = p
                            });
                        }
                    }
                }
            }

            _partsDirty = false;
        }

        private void RebuildFilteredClips()
        {
            _filteredClipPacks.Clear();
            _virtualClipRows.Clear();
            _totalUnusedClipPacks = 0;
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
                if (pack.IsUnused) _totalUnusedClipPacks++;
                if (_clipOnlyUnused && !pack.IsUnused) continue;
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
                        IsUnused = pack.IsUnused,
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
                        IsUnused = pack.IsUnused,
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
                                IsUnused = pack.IsUnused,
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
            _totalUnusedBgm = 0;
            if (_catalog != null && _catalog.BgmTracks != null)
            {
                bool hasSearch = !string.IsNullOrEmpty(_bgmSearch);
                for (int i = 0; i < _catalog.BgmTracks.Count; i++)
                {
                    var tr = _catalog.BgmTracks[i];
                    if (tr.isUnusedInGame) _totalUnusedBgm++;
                    if (_bgmOnlyUnused && !tr.isUnusedInGame) continue;
                    if (!hasSearch ||
                        tr.displayName.IndexOf(_bgmSearch, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        tr.fileName.IndexOf(_bgmSearch, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        (tr.isUnusedInGame && "unused".IndexOf(_bgmSearch, StringComparison.OrdinalIgnoreCase) >= 0))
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
            _totalUnusedStages = 0;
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

                if (stg.isUnusedInGame) _totalUnusedStages++;
                if (_stageOnlyUnused && !stg.isUnusedInGame)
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
                    stg.stageId.IndexOf(_stageSearch, StringComparison.OrdinalIgnoreCase) < 0 &&
                    !(stg.isUnusedInGame && "unused".IndexOf(_stageSearch, StringComparison.OrdinalIgnoreCase) >= 0) &&
                    !(TryGetNamedSceneLabel(stg.stageId, out string sceneAlias) &&
                      sceneAlias.IndexOf(_stageSearch, StringComparison.OrdinalIgnoreCase) >= 0))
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
                        HasUnused = s.isUnusedInGame,
                        Label = FormatCleanStageItemLabel(s, grouped: false),
                        Stage = s
                    });
                }
                _stagesDirty = false;
                return;
            }

            var groups = new Dictionary<string, (string title, List<IndexedStage> items, int unusedCount)>(StringComparer.OrdinalIgnoreCase);
            var orderedKeys = new List<string>();
            for (int i = 0; i < _filteredStages.Count; i++)
            {
                var s = _filteredStages[i];
                GetStageGroupInfo(s, out string gKey, out string gTitle);
                if (!groups.TryGetValue(gKey, out var bucket))
                {
                    bucket = (gTitle, new List<IndexedStage>(), 0);
                    groups[gKey] = bucket;
                    orderedKeys.Add(gKey);
                }
                bucket.items.Add(s);
                if (s.isUnusedInGame)
                {
                    bucket.unusedCount++;
                    groups[gKey] = bucket;
                }
            }

            bool autoExpand = hasSearch || _onlyActiveActressStages || _stageOnlyUnused || orderedKeys.Count <= 3;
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
                        HasUnused = only.isUnusedInGame,
                        Label = FormatCleanStageItemLabel(only, grouped: false),
                        Stage = only
                    });
                    continue;
                }

                bool expanded = autoExpand || _expandedStageGroups.Contains(gk);
                string stgUnusedTag = bucket.unusedCount > 0 ? $" · {bucket.unusedCount} unused" : string.Empty;
                _virtualStageRows.Add(new VirtualStageRow
                {
                    IsHeader = true,
                    GroupKey = gk,
                    IsExpanded = expanded,
                    HasUnused = bucket.unusedCount > 0,
                    Label = $"{(expanded ? "▼ " : "▶ ")}{bucket.title} ({bucket.items.Count}{stgUnusedTag})"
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
                            HasUnused = item.isUnusedInGame,
                            Label = "   • " + FormatCleanStageItemLabel(item, grouped: true),
                            Stage = item
                        });
                    }
                }
            }

            _stagesDirty = false;
        }

        private static bool IsPureEffectPrefab(string lowerId)
        {
            if (string.IsNullOrEmpty(lowerId)) return false;
            if (lowerId == "eff" || lowerId.StartsWith("eff_") || lowerId.StartsWith("fx_")) return true;
            if (lowerId.StartsWith("eff") && lowerId.Length <= 5 && char.IsDigit(lowerId[3])) return true;
            return false;
        }

        private static bool MatchesStageTab(IndexedStage stg, int mode)
        {
            if (stg == null) return false;
            string id = (stg.stageId ?? string.Empty).ToLowerInvariant();
            if (IsPureEffectPrefab(id)) return false;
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
                if (TryGetNamedSceneLabel(id, out string namedLabel))
                {
                    title = isMirrorRoom ? $"Mirror {namedLabel} #{segs[1]}" : $"{namedLabel} #{segs[1]}";
                    return;
                }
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

            if (lower.StartsWith("qmap"))
            {
                key = "etc_qmap";
                title = "3D Tactical Quest Maps";
                return;
            }
            if (lower.StartsWith("hgim"))
            {
                key = "etc_hgim";
                title = "Home Props & Furniture";
                return;
            }
            if (lower.StartsWith("lgb_"))
            {
                key = "etc_lgb";
                title = "Login Bonus Stages";
                return;
            }
            if (lower.StartsWith("sgm_"))
            {
                key = "etc_sgm";
                title = "Subgame Stages";
                return;
            }
            if (s.category == StageCategory.HangarOrUi)
            {
                key = "cat_hangar";
                title = "Hangar & Fitting Rooms";
                return;
            }

            key = "cat_" + s.category;
            title = s.category == StageCategory.GachaStage ? "Other / Event Stages" : s.category.ToString();
        }

        private static string StripStageTag(string displayName)
        {
            if (string.IsNullOrEmpty(displayName)) return string.Empty;
            string s = displayName.Trim();
            while (s.StartsWith("[", StringComparison.Ordinal))
            {
                int close = s.IndexOf(']');
                if (close <= 0 || close + 1 >= s.Length) break;
                s = s.Substring(close + 1).Trim();
            }
            return s;
        }

        private static string FormatCleanStageItemLabel(IndexedStage s, bool grouped)
        {
            string clean = StripStageTag(s.displayName);
            string unusedPrefix = s.isUnusedInGame ? "[UNUSED] " : string.Empty;
            string[] segs = (s.stageId ?? string.Empty).Split('_');

            string lower = (s.stageId ?? string.Empty).ToLowerInvariant();
            if (lower.StartsWith("hgim") && segs.Length >= 2)
            {
                string varPart = segs.Length >= 3 ? $" #{segs[2]}" : string.Empty;
                return grouped
                    ? $"{unusedPrefix}Prop {segs[1]}{varPart} ({s.stageId})"
                    : $"{unusedPrefix}Home Prop {segs[1]}{varPart} ({s.stageId})";
            }
            if (s.category == StageCategory.HomeRoom && segs.Length >= 3)
            {
                string timeLabel = segs[2] == "01" ? "Day"
                                 : segs[2] == "02" ? "Evening / Sunset"
                                 : segs[2] == "03" ? "Night"
                                 : $"Variant {segs[2]}";
                bool isMirrorRoom = (s.stageId ?? string.Empty).StartsWith("dstg", StringComparison.OrdinalIgnoreCase);
                string roomPrefix;
                if (TryGetNamedSceneLabel(s.stageId, out string namedLabel))
                    roomPrefix = isMirrorRoom ? $"Mirror {namedLabel} #{segs[1]}" : $"{namedLabel} #{segs[1]}";
                else
                    roomPrefix = isMirrorRoom ? $"Mirror Room #{segs[1]}" : $"Room #{segs[1]}";
                return grouped
                    ? $"{unusedPrefix}{timeLabel} ({s.stageId})"
                    : $"{unusedPrefix}{roomPrefix} — {timeLabel} ({s.stageId})";
            }
            if (grouped && s.category == StageCategory.BattleStage && segs.Length >= 3)
            {
                string areaNum = segs[2].TrimStart('0');
                if (string.IsNullOrEmpty(areaNum)) areaNum = "0";
                return $"{unusedPrefix}Area {areaNum} ({s.stageId})";
            }
            if (grouped && (s.stageId ?? string.Empty).StartsWith("cut_gacha_chr_", StringComparison.OrdinalIgnoreCase) && segs.Length >= 5)
            {
                return $"{unusedPrefix}Scout Cut-in #{segs[4]} ({s.stageId})";
            }
            return unusedPrefix + clean;
        }

        private IndexedStage FindStageByCode(string code)
        {
            if (_catalog == null || _catalog.Stages == null || string.IsNullOrEmpty(code))
                return null;

            IndexedStage best = null;
            int bestScore = int.MinValue;
            string token = "_" + code;

            for (int i = 0; i < _catalog.Stages.Count; i++)
            {
                var s = _catalog.Stages[i];
                if (s == null || string.IsNullOrEmpty(s.stageId)) continue;
                string id = s.stageId;
                if (id.IndexOf(code, StringComparison.OrdinalIgnoreCase) < 0) continue;

                string[] segs = id.Split('_');
                bool exactSeg = segs.Length >= 2 && string.Equals(segs[1], code, StringComparison.OrdinalIgnoreCase);
                bool tokenHit = id.IndexOf(token + "_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                id.EndsWith(token, StringComparison.OrdinalIgnoreCase);
                if (!exactSeg && !tokenHit) continue;

                string lower = id.ToLowerInvariant();
                if (lower.StartsWith("hgim") || lower.StartsWith("bg1_"))
                    continue;

                int score = 0;
                if (exactSeg) score += 100;
                if (s.category == StageCategory.HomeRoom) score += 80;
                if (lower.StartsWith("hstg1_")) score += 45;
                else if (lower.StartsWith("dstg1_")) score += 40;
                else if (lower.StartsWith("hstg") || lower.StartsWith("dstg")) score += 30;
                else if (lower.StartsWith("pstg")) score += 20;

                if (segs.Length >= 3)
                {
                    if (segs[2] == "01") score += 20;
                    else if (segs[2] == "02") score += 10;
                    else if (segs[2] == "03") score += 5;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    best = s;
                }
            }

            return best;
        }

        private void TryAutoLoadPendingScene()
        {
            if (string.IsNullOrEmpty(_pendingAutoLoadSceneCode)) return;
            string code = _pendingAutoLoadSceneCode;
            _pendingAutoLoadSceneCode = null;
            var hit = FindStageByCode(code);
            if (hit != null)
                StartCoroutine(LoadStageTask(hit));
        }

        private void StartSingleSceneDownload(string label, string code)
        {
            if (_sceneDownloadScanWaiting || (_assetDownloader != null && _assetDownloader.IsRunning))
            {
                _statusText = "A download is already in progress. Wait or cancel it first.";
                return;
            }
            StartCoroutine(StartSingleSceneDownloadRoutine(label, code));
        }

        private IEnumerator StartSingleSceneDownloadRoutine(string label, string code)
        {
            EnsureDownloaderReady();

            if (_missingScan == null)
            {
                _sceneDownloadScanWaiting = true;
                _statusText = $"Scanning manifest for {label} ({code})...";
                float waitStart = Time.realtimeSinceStartup;
                while (_missingScan == null && Time.realtimeSinceStartup - waitStart < 30f)
                {
                    var ready = System.Threading.Interlocked.Exchange(ref _pendingMissingScan, null);
                    if (ready != null)
                    {
                        _missingScan = ready;
                        break;
                    }
                    if (!_missingScanRunning)
                        break;
                    yield return null;
                }
                _sceneDownloadScanWaiting = false;
            }

            if (_missingScan == null)
            {
                _statusText = $"Cannot download {label} ({code}): manifest scan unavailable in current asset folder.";
                yield break;
            }

            if (string.IsNullOrWhiteSpace(_downloaderSourceInput))
                _downloaderSourceInput = AgaAssetDownloader.DefaultCdnBaseUrl;

            _missingScan.ByCategory.TryGetValue(MissingAssetCategory.Stages, out var missingStages);
            if (missingStages == null || missingStages.Count == 0)
            {
                _statusText = $"No missing stage bundles in manifest for {label} ({code}).";
                yield break;
            }

            string targetDir = !string.IsNullOrEmpty(_customAssetPathInput) && Directory.Exists(_customAssetPathInput)
                ? _customAssetPathInput
                : AliceGearLocator.FindAssetPath();
            if (string.IsNullOrEmpty(targetDir))
            {
                _statusText = $"Cannot download {label} ({code}): asset folder not found.";
                yield break;
            }

            AgaAssetDownloader.SaveSourceUrl(_downloaderSourceInput);
            _statusText = $"Downloading scene {label} ({code})...";
            _ = _assetDownloader.StartSingleSceneDownloadAsync(
                _downloaderSourceInput,
                targetDir,
                _missingScan.Revision,
                code,
                label,
                missingStages,
                (ok, msg) =>
                {
                    _downloaderFinishedMsg = msg;
                    if (ok)
                    {
                        _pendingAutoLoadSceneCode = code;
                        _downloaderPendingRefresh = true;
                    }
                    else
                    {
                        _downloaderPendingStatus = true;
                    }
                });
        }

        private void LoadQuickStageByCode(string label, string code)
        {
            var hit = FindStageByCode(code);
            if (hit != null)
            {
                StartCoroutine(LoadStageTask(hit));
                return;
            }
            _statusText = $"Scene '{label}' ({code}) not found in current asset folder.";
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

        private void ToggleMouseLookMode()
        {
            if (_orbitCam == null) return;
            bool next = !_orbitCam.MouseLookMode;
            if (next)
            {
                _actressMoveMode = false;
                GUIUtility.keyboardControl = 0;
            }
            _orbitCam.SetMouseLookMode(next);
            string camType = _orbitCam.FreeCamMode ? "Free Cam" : "Orbit";
            _statusText = next
                ? $"Mouse Look ({camType}): ON — press [L] or [Esc] to unlock cursor"
                : "Mouse Look: OFF (cursor unlocked)";
        }

        private void ApplyDisplayResolution(int width, int height)
        {
            int w = Mathf.Clamp(width, 320, 7680);
            int h = Mathf.Clamp(height, 240, 4320);
            _lastWindowedWidth = w;
            _lastWindowedHeight = h;
            _customResWText = w.ToString();
            _customResHText = h.ToString();
            Screen.SetResolution(w, h, Screen.fullScreenMode);
            AgaDebugLog.Info("Display", $"Display resolution set to {w}x{h} ({Screen.fullScreenMode}).");
#if UNITY_EDITOR
            _statusText = $"Display Resolution: {w}×{h} (applies in standalone build)";
#else
            _statusText = $"Display Resolution: {w}×{h} ({Screen.fullScreenMode})";
#endif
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
                _customResWText = w.ToString();
                _customResHText = h.ToString();
                Screen.SetResolution(w, h, targetMode);
                _statusText = targetMode == FullScreenMode.FullScreenWindow
                    ? $"Display: Borderless Fullscreen ({w}×{h}) — press F11 to exit"
                    : $"Display: Exclusive Fullscreen ({w}×{h}) — press F11 to exit";
            }
            else
            {
                int w = Mathf.Clamp(_lastWindowedWidth, 320, 7680);
                int h = Mathf.Clamp(_lastWindowedHeight, 240, 4320);
                _customResWText = w.ToString();
                _customResHText = h.ToString();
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
            if (!_isReady || _slots.Count == 0 || _sequenceActive) return;

            var savedView = _soloRoots != null ? _beforeSolo : ReadView();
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

                camTarget = savedView.Target,
                camDistance = savedView.Distance,
                camYaw = savedView.Yaw,
                camPitch = savedView.Pitch,
                camRoll = savedView.Roll,
                camFov = _soloRoots != null ? savedView.Fov : _cameraFov,

                lightPresetIdx = _lightPresetIdx,
                ambientColor = _agaAmbientColor,
                fillLight = _agaFillLight,
                rimScale = _agaRimScale,
                toonBrightness = _toonBrightness,
                outlineScale = _outlineScale,
                consistentOutlines = _consistentOutlines,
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
                lightTemperature = _lightTemperature,
                stageExposure = _stageExposure,
                syncStageLighting = _syncStageLighting,
                dofAutoFocus = _dofAutoFocus,
                dofFollowFace = _dofFollowFace,
                dofFocusOffset = _dofFocusOffset,
                dofFocusDistance = _dofManualFocusDist,
                dofFocusRange = _photoFx != null ? _photoFx.FocusRange : 1.1f,
                dofFalloff = _photoFx != null ? _photoFx.DofFalloff : 4.5f,
                dofNearBlur = _photoFx != null ? _photoFx.NearBlur : 0.0f,
                dofHighlight = _photoFx != null ? _photoFx.BokehHighlight : 0.65f,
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
                photoExposure = _photoFx != null ? _photoFx.Exposure : 0f,
                photoTemperature = _photoFx != null ? _photoFx.Temperature : 0f,
                photoChromatic = _photoFx != null ? _photoFx.ChromaticAberration : 0f,
                photoGrain = _photoFx != null ? _photoFx.FilmGrain : 0f,
                photoSharpness = _photoFx != null ? _photoFx.Sharpness : 0f,
                photoLetterbox = _photoFx != null ? _photoFx.Letterbox : 0f,

                physicsEnabled = PhysBone.Body.GlobalPhysicsEnabled,
                specialGfxEnabled = _specialGfxEnabled,
                specialGfxScale = _specialGfxScale,

                bgmTrackId = _bgmPlayer?.CurrentTrack?.fileName ?? string.Empty,
                bgmVolume = _bgmPlayer != null ? _bgmPlayer.Volume : 0.35f,
                bgmMuted = _bgmPlayer != null && _bgmPlayer.Muted,

                hasRenderQuality = _supersampler != null,
                renderScale = _supersampler != null ? _supersampler.RenderScale : 1f,
                msaaLevel = _supersampler != null ? _supersampler.MsaaLevel : 0,
                dlaaMode = _supersampler != null ? (int)_supersampler.CurrentDlaaMode : 0,
                dlssPreset = _supersampler != null ? (int)_supersampler.CurrentDlssPreset : (int)DlssRenderPreset.PresetK,
                dlaaSharpness = _supersampler != null ? _supersampler.DlaaSharpness : 0.35f,
                mirrorScale = PlanarMirrorRenderer.GlobalMirrorScale,
                mirrorGlassSheen = PlanarMirrorRenderer.GlobalMirrorGlassSheen,
                autoPlayDefaultHomePose = _autoPlayDefaultHomePose,
                autoPairFaceHair = _autoPairFaceHair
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
            _consistentOutlines = state.consistentOutlines;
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
            _lightTemperature = Mathf.Clamp(state.lightTemperature, -1f, 1f);
            _stageExposure = state.stageExposure > 0.01f ? Mathf.Clamp(state.stageExposure, 0.15f, 1.8f) : 1.0f;
            _syncStageLighting = state.syncStageLighting;
            _dofAutoFocus = state.dofAutoFocus;
            _dofFollowFace = state.dofFollowFace;
            _dofFocusOffset = Mathf.Clamp(state.dofFocusOffset, -0.3f, 0.3f);
            _dofManualFocusDist = state.dofFocusDistance > 0.25f ? Mathf.Clamp(state.dofFocusDistance, 0.3f, 15f) : 2.6f;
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
                // Guard against zeroed/corrupt values (0 brightness/contrast = black or grey screen on launch)
                _photoFx.Brightness = SafeRange(state.photoBrightness, 1f, 0.05f, 3f);
                _photoFx.Contrast = SafeRange(state.photoContrast, 1f, 0.05f, 3f);
                _photoFx.Saturation = SafeRange(state.photoSaturation, 1f, 0f, 3f, allowZero: true);
                _photoFx.Vignette = SafeRange(state.photoVignette, 0f, 0f, 1f, allowZero: true);
                _photoFx.Bloom = SafeRange(state.photoBloom, 0f, 0f, 4f, allowZero: true);
                _photoFx.Exposure = SafeRange(state.photoExposure, 0f, -2.5f, 2.5f, allowZero: true);
                _photoFx.Temperature = SafeRange(state.photoTemperature, 0f, -1f, 1f, allowZero: true);
                _photoFx.ChromaticAberration = SafeRange(state.photoChromatic, 0f, 0f, 1f, allowZero: true);
                _photoFx.FilmGrain = SafeRange(state.photoGrain, 0f, 0f, 1f, allowZero: true);
                _photoFx.Sharpness = SafeRange(state.photoSharpness, 0f, 0f, 2f, allowZero: true);
                _photoFx.Letterbox = SafeRange(state.photoLetterbox, 0f, 0f, 0.5f, allowZero: true);
                _photoFx.FocusDistance = _dofManualFocusDist;
                _photoFx.BackgroundBokeh = Mathf.Clamp01(state.photoBokeh);
                _photoFx.FocusRange = state.dofFocusRange > 0.1f ? Mathf.Clamp(state.dofFocusRange, 0.2f, 8f) : 1.1f;
                _photoFx.DofFalloff = state.dofFalloff > 0.2f ? Mathf.Clamp(state.dofFalloff, 0.4f, 12f) : 4.5f;
                _photoFx.NearBlur = Mathf.Clamp01(state.dofNearBlur);
                _photoFx.BokehHighlight = state.dofHighlight > 0.01f ? Mathf.Clamp(state.dofHighlight, 0f, 2.5f) : 0.65f;
                Color t = state.photoTint;
                // A zero-alpha / black tint means a missing or corrupt field: fall back to neutral.
                _photoFx.Tint = (t.r + t.g + t.b) < 0.01f ? Color.white : t;
            }

            PhysBone.Body.GlobalPhysicsEnabled = state.physicsEnabled;
            _specialGfxEnabled = state.specialGfxEnabled;
            _specialGfxScale = Mathf.Clamp(state.specialGfxScale > 0.05f ? state.specialGfxScale : 1f, 0.1f, 3f);

            _autoPlayDefaultHomePose = state.autoPlayDefaultHomePose;
            _autoPairFaceHair = state.autoPairFaceHair;

            // Restore viewer render quality (SSAA / MSAA / DLAA / DLSS preset / mirror).
            // SetMsaaLevel runs first so SetDlaaMode can restore QualitySettings.antiAliasing from it.
            if (state.hasRenderQuality)
            {
                if (_supersampler != null)
                {
                    _supersampler.SetMsaaLevel(state.msaaLevel);
                    _supersampler.SetRenderScale(state.renderScale > 0.05f ? Mathf.Clamp(state.renderScale, 1f, 4f) : 1f);
                    if (state.dlssPreset >= 0 && Enum.IsDefined(typeof(DlssRenderPreset), (uint)state.dlssPreset))
                        _supersampler.SetDlssPreset((DlssRenderPreset)(uint)state.dlssPreset);
                    _supersampler.DlaaSharpness = Mathf.Clamp01(state.dlaaSharpness);
                    _supersampler.SetDlaaMode(state.dlaaMode == (int)DlaaMode.NvidiaNative ? DlaaMode.NvidiaNative
                        : state.dlaaMode == (int)DlaaMode.ShaderTaa ? DlaaMode.ShaderTaa
                        : DlaaMode.Off);
                }
                PlanarMirrorRenderer.GlobalMirrorScale = state.mirrorScale > 0.05f ? Mathf.Clamp(state.mirrorScale, 0.5f, 2f) : 1f;
                PlanarMirrorRenderer.GlobalMirrorGlassSheen = state.mirrorGlassSheen;
            }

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
                    slot.Assembler.OnClipPlayed(ss.clipAssetPath);
                    slot.AnimPlayer.Loop = ss.clipLoop;
                    slot.AnimPlayer.PlaybackSpeed = Mathf.Clamp(ss.clipSpeed > 0.01f ? ss.clipSpeed : 1f, 0.1f, 2f);
                    slot.AnimPlayer.SetPlaying(ss.clipPlaying);
                    slot.Assembler.ResetPhysics();
                    slot.EffectPlayer?.OnClipPlayed(ss.clipAssetPath);
                }

                // Clip playback can auto-switch Home -> Battle (battle clip rig), which would
                // clobber a saved Home mode. Re-apply the saved mode last so the user's
                // explicit Home/Battle choice is what survives the restore.
                slot.Assembler.SetDisplayMode((AvatarDisplayMode)Mathf.Clamp(ss.displayMode, 0, 1));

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
            slot.Assembler.ResetPhysics();
            if (slot.Assembler.CharacterRoot != null)
                _orbitCam.CharacterAnchor = slot.Assembler.CharacterRoot.transform;
            EnsureActiveActressExpanded();
            if (_onlyActiveActressParts)
                _partsDirty = true;
            if (_onlyActiveActressClips)
                _clipsDirty = true;
            if (_autoPlayDefaultHomePose)
                yield return PlayDefaultHomePoseInternal(slot);
            if (body != null && (body.isUnimplemented || body.isUnusedInGame) && !string.IsNullOrEmpty(body.unusedReason))
                _statusText = $"{(body.isUnimplemented ? "[DUMMY]" : "[UNUSED]")} {body.partId}: {body.unusedReason}";
            _isBusy = false;
            MarkSceneDirty();
        }

        private IEnumerator AttachPartTask(IndexedPart part)
        {
            var slot = ActiveSlot;
            if (_isBusy || slot == null) yield break;
            _isBusy = true;
            bool removedAcc = false;
            if (part != null && part.category == PartCategory.Accessory)
            {
                var curInSlot = slot.Assembler.GetAccessorySlot(_activeAccessorySlot);
                if (curInSlot != null && string.Equals(curInSlot.partId, part.partId, StringComparison.OrdinalIgnoreCase))
                {
                    slot.Assembler.RemoveAccessorySlot(_activeAccessorySlot);
                    _statusText = $"Removed Acc #{_activeAccessorySlot + 1}";
                    removedAcc = true;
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
            if (!removedAcc && part != null && (part.isUnimplemented || part.isUnusedInGame) && !string.IsNullOrEmpty(part.unusedReason))
                _statusText = $"{(part.isUnimplemented ? "[DUMMY]" : "[UNUSED]")} {part.partId}: {part.unusedReason}";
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
            slot.Assembler?.OnClipPlayed(clipPath);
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
            slot.Assembler?.ResetPhysics();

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

            if (_autoStageSpotPose && _stageLoader.CurrentStage != null)
            {
                _stageSpotPoseCycle = 0;
                StartCoroutine(PlayStageSpotSpecialPoseRoutine(slot, spotIndex, spot.Name, variantOffset: 0, notifyIfMissing: slot == ActiveSlot));
            }
        }

        private static string[] GetSpecialStageSpotStates(string stageId, int spotIndex, string spotName)
        {
            if (string.IsNullOrEmpty(stageId)) return null;
            string[] segs = stageId.Split('_');
            if (segs.Length < 2) return null;
            string code = segs[1];

            // Parse explicit spot number from name (e.g. "Spot 2" -> 2) so spot matching is exact even if spot order varies
            int spotNum = spotIndex;
            if (!string.IsNullOrEmpty(spotName))
            {
                string trimmed = spotName.Trim();
                int sp = trimmed.LastIndexOf(' ');
                if (sp >= 0 && int.TryParse(trimmed.Substring(sp + 1), out int parsed))
                    spotNum = parsed;
            }

            switch (code)
            {
                case "3001": // Gym
                    if (spotNum == 2) return new[] { "n0496", "n0498", "n0501" }; // Treadmill idle / running
                    if (spotNum == 1) return new[] { "n0780", "n0498", "n0496" }; // Stretch / exercise
                    return new[] { "n0228", "n0232", "n0021", "n0496" };
                case "3103": // Outdoor Valentine (two-hand heart gesture between Spots 1 & 2)
                    if (spotNum == 1) return new[] { "n0747", "n0749", "n0751" }; // Left half of heart
                    if (spotNum == 2) return new[] { "n0746", "n0748", "n0750" }; // Right half of heart
                    return new[] { "n0747", "n0746" };
                case "3104": // Outdoor Cat Day
                    if (spotNum == 1) return new[] { "n0747", "n0749", "n0751" };
                    if (spotNum == 2) return new[] { "n0746", "n0748", "n0750" };
                    return new[] { "n0780", "n16", "n19", "n23" };
                case "1028": // Kotatsu
                    return new[] { "n0477", "n0478", "n0479", "n0480", "n0481" };
                case "1081": // Steampunk
                    return new[] { "n0486", "n0488", "n0491", "n0397", "p03", "p04", "p11" };
                case "3108": // Strike Witches Outdoor
                    return new[] { "p06", "p04", "p10" };
                case "3301": // Podium
                case "3302": // Miku Podium
                case "3304": // PTD Podium
                    if (spotNum == 1) return new[] { "n0747", "n0749", "n0751", "n0166" };
                    if (spotNum == 2) return new[] { "n0746", "n0748", "n0750", "n0176" };
                    return new[] { "n0165", "n0166", "n0176", "n0181", "n65", "n66" };
                case "3401": // Church
                    return new[] { "n0825" };
                case "3501": // Pool
                    return new[] { "n0117", "n0118" };
                case "3602": // BGHS Classroom 2
                    return new[] { "n0953", "n0370" };
                case "1141": // Gear Mounting Chair
                    return new[] { "n0118", "n0033", "n0018" };
                case "1143": // Gaming Arcade Chair
                    return new[] { "n0986", "n0033", "n0018" };
                case "1146": // Horse
                    return new[] { "n0993", "n0477", "n0478" };
                case "1148": // Gaianotes
                    return new[] { "n0661", "n0033", "n0018" };
                default:
                    return null;
            }
        }

        private IEnumerator PlayStageSpotSpecialPoseRoutine(ActressSlot slot, int spotIndex, string spotName, int variantOffset, bool notifyIfMissing)
        {
            if (slot == null || _catalog == null || _stageLoader?.CurrentStage == null || slot.Assembler == null || slot.AnimPlayer == null)
                yield break;

            string[] states = GetSpecialStageSpotStates(_stageLoader.CurrentStage.stageId, spotIndex, spotName);
            if (states == null || states.Length == 0)
                yield break;

            string actressId = slot.Assembler.CurrentBody?.actressId;
            string foundBundle = null;
            string foundClip = null;
            string foundState = null;

            for (int k = 0; k < states.Length; k++)
            {
                int idx = (k + variantOffset) % states.Length;
                if (_catalog.TryFindHomeAnimByState(states[idx], actressId, out string bf, out string cp))
                {
                    foundBundle = bf;
                    foundClip = cp;
                    foundState = states[idx];
                    break;
                }
            }

            if (string.IsNullOrEmpty(foundBundle) || string.IsNullOrEmpty(foundClip))
            {
                if (notifyIfMissing)
                    _statusText = $"Stage pose ({states[0]}) not cached — download 'Clips' via DL to enable.";
                yield break;
            }

            slot.EffectPlayer?.StopEffects();
            if (slot.AnimPlayer.AutoPairedFaceExpression)
                slot.ActiveFacePresetIdx = 0;

            yield return slot.AnimPlayer.LoadAndPlayClipAsync(_bundles, _catalog, slot.Assembler, foundBundle, foundClip, null);
            slot.Assembler.ResetPhysics();
            slot.Assembler.OnClipPlayed(foundClip);
            slot.EffectPlayer?.OnClipPlayed(foundClip);
            if (slot == ActiveSlot)
                _statusText = $"Stage pose ({foundState}): {Path.GetFileNameWithoutExtension(foundClip)}";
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
            _lightYaw = p.KeyYaw;
            _lightPitch = p.KeyPitch;
            _lightIntensity = p.KeyIntensity;
            _lightTemperature = p.KeyTemp;
            _sceneAmbient = p.SceneAmbient;
            _stageExposure = p.StageExposure;
            ApplyLighting();
            MarkSceneDirty();
            _statusText = $"Scene Lighting: {p.Label}";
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
            _lightTemperature = 0.0f;
            _stageExposure = 1.0f;
            _syncStageLighting = true;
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
            _lightIntensity = 0.82f;
            _sceneAmbient = 0.45f;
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
                float temp = Mathf.Clamp(_lightTemperature, -1f, 1f);
                Color keyCol = temp >= 0f
                    ? Color.Lerp(Color.white, new Color(1.00f, 0.80f, 0.58f, 1f), temp)
                    : Color.Lerp(Color.white, new Color(0.68f, 0.84f, 1.00f, 1f), -temp);
                _mainLight.intensity = _lightIntensity;
                _mainLight.color = keyCol;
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

            float keyT = Mathf.Clamp(_lightTemperature, -1f, 1f);
            Color keyTint = keyT >= 0f
                ? Color.Lerp(Color.white, new Color(1.00f, 0.80f, 0.58f, 1f), keyT)
                : Color.Lerp(Color.white, new Color(0.68f, 0.84f, 1.00f, 1f), -keyT);

            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(_sceneAmbient, _sceneAmbient, _sceneAmbient, 1f);

            // Whole-scene 3D stage tint & exposure
            Color stageTint = _syncStageLighting
                ? Color.Lerp(Color.white, new Color(
                    Mathf.Clamp(_agaAmbientColor.r, 0.18f, 1.15f),
                    Mathf.Clamp(_agaAmbientColor.g, 0.18f, 1.15f),
                    Mathf.Clamp(_agaAmbientColor.b, 0.18f, 1.15f), 1f), 0.80f)
                : Color.white;
            Shader.SetGlobalColor(PropAgaStageLightTint, stageTint);
            Shader.SetGlobalFloat(PropAgaStageExposure, _syncStageLighting ? Mathf.Clamp(_stageExposure, 0.15f, 1.8f) : 1.0f);

            Shader.SetGlobalColor(PropAgaAmbientColor, new Color(_agaAmbientColor.r, _agaAmbientColor.g, _agaAmbientColor.b, 1f));
            Shader.SetGlobalColor(PropAgaAmbientLight, new Color(_agaFillLight, _agaFillLight, _agaFillLight, 1f));
            Shader.SetGlobalColor(PropAgaRimTint, keyTint);
            Shader.SetGlobalFloat(PropAgaRimScale, _agaRimScale);
            Shader.SetGlobalFloat(PropAgaGlobalLightBoost, _toonBrightness);
            Shader.SetGlobalFloat(PropAgaGlobalOutlineScale, _outlineScale);
            Shader.SetGlobalFloat("_AgaConsistentOutlines", _consistentOutlines ? 1f : 0f);
            Shader.SetGlobalFloat(PropAgaGlobalCheekBoost, _cheekBlush);
            Shader.SetGlobalFloat(PropAgaForceOpaque, _forceOpaqueGear ? 1f : 0f);

            Shader.SetGlobalFloat(PropAgaStyleMode, _shadingStyleMode == 1 ? 1f : 0f);
            Shader.SetGlobalVector(PropAgaLightDir, new Vector4(lightDirToLight.x, lightDirToLight.y, lightDirToLight.z, 0f));
            Shader.SetGlobalFloat(PropAgaGakuShadowStrength, _gakuShadowStrength);
            Shader.SetGlobalFloat(PropAgaGakuRimStrength, _gakuRimStrength);
            Shader.SetGlobalFloat(PropAgaGakuSssWarmth, _gakuSssWarmth);
            Shader.SetGlobalFloat(PropAgaGakuShadowSoftness, Mathf.Clamp(_gakuShadowSoftness, 0.02f, 0.65f));
            Shader.SetGlobalFloat(PropAgaGakuShadowOffset, Mathf.Clamp(_gakuShadowOffset, -0.25f, 0.45f));
            Shader.SetGlobalFloat(PropAgaCastShadowStrength, clampedShadowRes > 0 ? Mathf.Clamp01(_shadowCastStrength) : 0f);
            Shader.SetGlobalFloat(PropAgaSelfShadowEnabled, _shadowSelfEnabled ? 1f : 0f);
        }

        private static float SafeRange(float v, float fallback, float min, float max, bool allowZero = false)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
            if (!allowZero && Mathf.Abs(v) < 0.0001f) return fallback;
            return Mathf.Clamp(v, min, max);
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
            // Presets define the full colour grade: clear grade extras left over from manual tweaks so
            // e.g. "Neutral" is actually neutral. Letterbox (framing) and DoF tuning are kept.
            _photoFx.Exposure = 0f;
            _photoFx.Temperature = 0f;
            _photoFx.ChromaticAberration = 0f;
            _photoFx.FilmGrain = 0f;
            _photoFx.Sharpness = 0f;
        }

        private void ApplyDofPreset(string label, float blur, float range, float falloff, float nearBlur, float highlight)
        {
            if (_photoFx == null) return;
            _photoFx.BackgroundBokeh = blur;
            _photoFx.FocusRange = range;
            _photoFx.DofFalloff = falloff;
            _photoFx.NearBlur = nearBlur;
            _photoFx.BokehHighlight = highlight;
            MarkSceneDirty();
            _statusText = $"Photo DoF: {label}";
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
            if (!_showUI) return false;
            if (_drawerRect.Contains(guiPos)) return true;
            if (_actressMoveMode && _moveBarRect.Contains(guiPos)) return true;
            if (_bgmPickerOpen && _bgmPickerRect.Contains(guiPos)) return true;
            if (_stagePickerOpen && _stagePickerRect.Contains(guiPos)) return true;
            if (_debugLogOpen && _debugLogRect.Contains(guiPos)) return true;
            if (_downloaderOpen && _downloaderRect.Contains(guiPos)) return true;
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

            _smallWrapLabelStyle = new GUIStyle(_smallLabelStyle)
            {
                wordWrap = true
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
            EnsureStyles();
            if (_sequenceActive)
            {
                GUI.Box(new Rect(12, 12, 340, 66), _statusText, _panelStyle);
                if (GUI.Button(new Rect(22, 45, 310, 24), _cancelSequence ? "Finishing current file…" : "Cancel sequence [Esc]", _btnStyle))
                    _cancelSequence = true;
                return;
            }
            DrawPhotoViewportOverlay();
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
                if (_orbitCam != null && _orbitCam.MouseLookMode)
                    DrawMouseLookBanner();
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
            if (_vrController != null)
            {
                bool vrOn = _vrController.IsVrActive;
                string vrLbl = _vrController.IsInitializing ? "VR..." : (vrOn ? "VR: ON" : "VR");
                if (GUILayout.Button(vrLbl, vrOn ? _btnActiveStyle : _resetBtnStyle, GUILayout.Width(54), GUILayout.Height(24)))
                    _vrController.ToggleVr();
            }
            if (GUILayout.Button(_showSensitiveInfo ? "Paths: ON" : "Safe", _showSensitiveInfo ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(64), GUILayout.Height(24)))
                _showSensitiveInfo = !_showSensitiveInfo;
            bool isBorderless = Screen.fullScreenMode == FullScreenMode.FullScreenWindow;
            if (GUILayout.Button(isBorderless ? "Window" : "Borderless", isBorderless ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(72), GUILayout.Height(24)))
                ToggleBorderlessFullscreen();
            if (GUILayout.Button(_wideDrawer ? "Narrow" : "Wide", _resetBtnStyle, GUILayout.Width(52), GUILayout.Height(24)))
                _wideDrawer = !_wideDrawer;
            if (GUILayout.Button("Hide [Tab]", _resetBtnStyle, GUILayout.Width(72), GUILayout.Height(24)))
                _showUI = false;
            GUILayout.EndHorizontal();

            GUILayout.Label(SanitizeSensitiveText(_statusText), _smallLabelStyle, GUILayout.MaxWidth(innerW));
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

            bool actressMoveModeForPass = _actressMoveMode;
            bool bgmPickerOpenForPass = _bgmPickerOpen;
            bool stagePickerOpenForPass = _stagePickerOpen;
            bool debugLogOpenForPass = _debugLogOpen;
            bool downloaderOpenForPass = _downloaderOpen;
            DrawerTab activeTabForPass = _activeTab;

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

            switch (activeTabForPass)
            {
                case DrawerTab.Parts: DrawPartsTab(); break;
                case DrawerTab.Animations: DrawAnimationsTab(); break;
                case DrawerTab.Face: DrawFaceTab(); break;
                case DrawerTab.Scene: DrawSceneTab(); break;
                case DrawerTab.Photo: DrawPhotoTab(); break;
            }

            GUILayout.EndArea();

            if (_orbitCam != null && _orbitCam.MouseLookMode)
                DrawMouseLookBanner();

            if (actressMoveModeForPass && ActiveSlot != null)
            {
                float barX = _drawerRect.xMax + 14f;
                float barW = Mathf.Clamp(Screen.width - barX - 14f, 520f, 780f);
                _moveBarRect = new Rect(barX, 10f, barW, 68f);
                DrawActressMoveBar();
            }

            float bottomMargin = (_animPlayer != null && _animPlayer.CurrentClip != null) ? 124f : 20f;
            if (bgmPickerOpenForPass && _bgmPlayer != null && _catalog != null && _catalog.BgmTracks != null && _catalog.BgmTracks.Count > 0)
            {
                float popX = _drawerRect.xMax + 14f;
                float popY = actressMoveModeForPass ? 88f : 10f;
                float popW = Mathf.Clamp(Screen.width - popX - 14f, 340f, 440f);
                float popH = Mathf.Clamp(Screen.height - popY - bottomMargin, 260f, 520f);
                _bgmPickerRect = new Rect(popX, popY, popW, popH);
                DrawBgmPickerPanel();
            }

            if (stagePickerOpenForPass && _catalog != null && _catalog.Stages != null && _catalog.Stages.Count > 0)
            {
                float popX = _drawerRect.xMax + 14f;
                float popY = actressMoveModeForPass ? 88f : 10f;
                float popW = Mathf.Clamp(Screen.width - popX - 14f, 380f, 520f);
                float popH = Mathf.Clamp(Screen.height - popY - bottomMargin, 300f, 620f);
                _stagePickerRect = new Rect(popX, popY, popW, popH);
                DrawStagePickerPanel();
            }

            if (debugLogOpenForPass)
            {
                float popX = _drawerRect.xMax + 14f;
                float popY = actressMoveModeForPass ? 88f : 10f;
                float popW = Mathf.Clamp(Screen.width - popX - 14f, 420f, 680f);
                float popH = Mathf.Clamp(Screen.height - popY - bottomMargin, 280f, 560f);
                _debugLogRect = new Rect(popX, popY, popW, popH);
                DrawDebugLogPanel();
            }

            if (downloaderOpenForPass)
            {
                float popX = _drawerRect.xMax + 14f;
                float popY = actressMoveModeForPass ? 88f : 10f;
                float popW = Mathf.Clamp(Screen.width - popX - 14f, 440f, 680f);
                float popH = Mathf.Clamp(Screen.height - popY - bottomMargin, 340f, 640f);
                _downloaderRect = new Rect(popX, popY, popW, popH);
                try
                {
                    DrawAssetDownloaderPanel();
                }
                catch (Exception ex)
                {
                    _downloaderOpen = false;
                    _statusText = $"Downloader UI error: {ex.Message}";
                    AgaDebugLog.Error("Downloader", ex.ToString());
                }
            }

            if (_downloaderPendingRefresh)
            {
                _downloaderPendingRefresh = false;
                _downloaderPendingStatus = false;
                if (!string.IsNullOrEmpty(_downloaderFinishedMsg))
                    _statusText = _downloaderFinishedMsg;
                RefreshMissingScan();
                if (!_isBusy)
                    StartCoroutine(InitializeRoutine(forceReindex: true, tryRestoreSavedScene: true));
            }
            else if (_downloaderPendingStatus)
            {
                _downloaderPendingStatus = false;
                if (!string.IsNullOrEmpty(_downloaderFinishedMsg))
                    _statusText = _downloaderFinishedMsg;
            }

            if (_animPlayer != null && _animPlayer.CurrentClip != null)
            {
                float barX = _drawerRect.xMax + 14f;
                float barW = Mathf.Max(360f, Screen.width - barX - 14f);
                _timelineRect = new Rect(barX, Screen.height - 112f, barW, 102f);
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
            if (_bgmListDirty && Event.current.type == EventType.Layout)
                RebuildFilteredBgmList();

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
            bool hadBgmSearch = !string.IsNullOrEmpty(_bgmSearch);
            string nextSearch = GUILayout.TextField(_bgmSearch, _textFieldStyle, GUILayout.ExpandWidth(true), GUILayout.MinWidth(80));
            if (nextSearch != _bgmSearch)
            {
                _bgmSearch = nextSearch;
                _bgmPopupScroll = Vector2.zero;
                _bgmListDirty = true;
            }
            if (hadBgmSearch && GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(26), GUILayout.Height(21)))
            {
                _bgmSearch = string.Empty;
                _bgmPopupScroll = Vector2.zero;
                _bgmListDirty = true;
            }
            if (_totalUnusedBgm > 0 || _bgmOnlyUnused)
            {
                Color prevBgmBtn = GUI.contentColor;
                if (!_bgmOnlyUnused) GUI.contentColor = UnusedContentColor;
                if (GUILayout.Button($"Unused ({_totalUnusedBgm})", _bgmOnlyUnused ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(86), GUILayout.Height(21)))
                {
                    _bgmOnlyUnused = !_bgmOnlyUnused;
                    _bgmPopupScroll = Vector2.zero;
                    _bgmListDirty = true;
                }
                GUI.contentColor = prevBgmBtn;
            }
            GUILayout.EndHorizontal();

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
                    Color prevBgmCol = GUI.contentColor;
                    if (tr.isUnusedInGame && !isCurr)
                        GUI.contentColor = UnusedContentColor;
                    bool clickedBgm = GUILayout.Button(prefix + tr.displayName, st, GUILayout.Height(rowH));
                    GUI.contentColor = prevBgmCol;
                    if (clickedBgm)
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
            if (_stagesDirty && Event.current.type == EventType.Layout)
                RebuildFilteredStages();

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
                _slots[i].Assembler?.ResetPhysics();
            }
            FocusCameraOnGroup();
            MarkSceneDirty();
            Resources.UnloadUnusedAssets();
        }

        private void DrawStageCategoryAndFilterControls()
        {
            if (_stagesDirty && Event.current.type == EventType.Layout)
                RebuildFilteredStages();

            int stageFilterModeForPass = _stageFilterMode;
            bool groupStagesForPass = _groupStages;
            bool hadStageSearch = !string.IsNullOrEmpty(_stageSearch);
            bool quickDropdownForPass = _quickSceneDropdownOpen;

            // Quick-Pick popular 3D scenes (including Mirror Dressing Room!)
            GUILayout.BeginHorizontal();
            GUILayout.Label("Quick:", _smallLabelStyle, GUILayout.Width(42));
            if (GUILayout.Button("Mirror", _resetBtnStyle, GUILayout.Height(21))) LoadQuickStage("dstg1_", "gch_stage_0927");
            if (GUILayout.Button("Office", _resetBtnStyle, GUILayout.Height(21))) LoadQuickStage("hstg1_001_01", "hstg1_");
            if (GUILayout.Button("Hangar", _resetBtnStyle, GUILayout.Height(21))) LoadQuickStage("hanger_stage", "gpup");
            if (GUILayout.Button("Fitting", _resetBtnStyle, GUILayout.Height(21))) LoadQuickStage("bg_accessory");
            if (GUILayout.Button("Space", _resetBtnStyle, GUILayout.Height(21))) LoadQuickStage("stg1_002_01", "stg1_");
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
            if (stageFilterModeForPass == 6 || stageFilterModeForPass == 0)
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
            if (groupStagesForPass && GUILayout.Button("Expand", _resetBtnStyle, GUILayout.Width(58), GUILayout.Height(20)))
            {
                foreach (var s in _filteredStages)
                {
                    GetStageGroupInfo(s, out string gk, out _);
                    _expandedStageGroups.Add(gk);
                }
                _stagesDirty = true;
            }
            if (groupStagesForPass && GUILayout.Button("Collapse", _resetBtnStyle, GUILayout.Width(64), GUILayout.Height(20)))
            {
                _expandedStageGroups.Clear();
                _stageListScroll = Vector2.zero;
                _stagePopupScroll = Vector2.zero;
                _stagesDirty = true;
            }
            if (_totalUnusedStages > 0 || _stageOnlyUnused)
            {
                Color prevStgBtn = GUI.contentColor;
                if (!_stageOnlyUnused) GUI.contentColor = UnusedContentColor;
                if (GUILayout.Button($"Unused ({_totalUnusedStages})", _stageOnlyUnused ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(82), GUILayout.Height(20)))
                {
                    _stageOnlyUnused = !_stageOnlyUnused;
                    _stageListScroll = Vector2.zero;
                    _stagePopupScroll = Vector2.zero;
                    _stagesDirty = true;
                }
                GUI.contentColor = prevStgBtn;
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
                _quickSceneScroll = Vector2.zero;
                _stagesDirty = true;
            }
            if (hadStageSearch && GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(24), GUILayout.Height(21)))
            {
                _stageSearch = string.Empty;
                _stageListScroll = Vector2.zero;
                _stagePopupScroll = Vector2.zero;
                _quickSceneScroll = Vector2.zero;
                _stagesDirty = true;
            }
            string ddLabel = _quickSceneDropdownOpen ? "Scenes ▴" : "Scenes ▾";
            if (GUILayout.Button(ddLabel, _quickSceneDropdownOpen ? _btnActiveStyle : _resetBtnStyle, GUILayout.Width(76), GUILayout.Height(21)))
                _quickSceneDropdownOpen = !_quickSceneDropdownOpen;
            GUILayout.EndHorizontal();

            if (quickDropdownForPass)
            {
                string filter = (_stageSearch ?? string.Empty).Trim();
                string activeId = _stageLoader?.CurrentStage?.stageId ?? string.Empty;
                bool dlBusy = _sceneDownloadScanWaiting || (_assetDownloader != null && _assetDownloader.IsRunning);
                int shown = 0;

                GUILayout.BeginVertical(_panelStyle);
                if (dlBusy)
                {
                    GUILayout.BeginHorizontal();
                    string dlMsg = _sceneDownloadScanWaiting
                        ? "Scanning manifest..."
                        : (_assetDownloader != null ? _assetDownloader.StatusMessage : "Downloading...");
                    GUILayout.Label(SanitizeSensitiveText(dlMsg), _smallLabelStyle, GUILayout.ExpandWidth(true));
                    if (_assetDownloader != null && _assetDownloader.IsRunning &&
                        GUILayout.Button("Cancel", _resetBtnStyle, GUILayout.Width(52), GUILayout.Height(19)))
                        _assetDownloader.Cancel();
                    GUILayout.EndHorizontal();
                }

                _quickSceneScroll = GUILayout.BeginScrollView(_quickSceneScroll, GUILayout.Height(176));
                for (int i = 0; i < NamedQuickScenes.Length; i++)
                {
                    var preset = NamedQuickScenes[i];
                    if (!string.IsNullOrEmpty(filter) &&
                        preset.Label.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                        preset.Code.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    shown++;
                    var matched = FindStageByCode(preset.Code);
                    bool isCurrent = matched != null &&
                                     string.Equals(activeId, matched.stageId, StringComparison.OrdinalIgnoreCase);

                    GUILayout.BeginHorizontal();
                    var rowStyle = isCurrent ? _btnActiveStyle : _btnStyle;
                    rowStyle.alignment = TextAnchor.MiddleLeft;
                    string itemText = matched != null
                        ? $"{preset.Label} ({preset.Code})"
                        : $"{preset.Label} ({preset.Code}) [not cached]";
                    if (GUILayout.Button(itemText, rowStyle, GUILayout.Height(22)))
                    {
                        if (matched != null)
                        {
                            _quickSceneDropdownOpen = false;
                            LoadQuickStageByCode(preset.Label, preset.Code);
                        }
                        else if (!dlBusy)
                        {
                            StartSingleSceneDownload(preset.Label, preset.Code);
                        }
                    }

                    if (matched != null)
                    {
                        if (GUILayout.Button("All", _resetBtnStyle, GUILayout.Width(36), GUILayout.Height(22)))
                        {
                            _stageFilterMode = 0;
                            _stageSearch = preset.Code;
                            _stageListScroll = Vector2.zero;
                            _stagePopupScroll = Vector2.zero;
                            _stagesDirty = true;
                            _quickSceneDropdownOpen = false;
                        }
                    }
                    else
                    {
                        GUI.enabled = !dlBusy;
                        if (GUILayout.Button("DL", _resetBtnActiveStyle, GUILayout.Width(36), GUILayout.Height(22)))
                            StartSingleSceneDownload(preset.Label, preset.Code);
                        GUI.enabled = true;
                    }
                    GUILayout.EndHorizontal();
                }

                if (shown == 0)
                    GUILayout.Label($"No quick scenes matching '{filter}'.", _smallLabelStyle);

                GUILayout.EndScrollView();
                GUILayout.EndVertical();
            }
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
                        Color prevHCol = GUI.contentColor;
                        if (row.HasUnused && !row.IsExpanded)
                            GUI.contentColor = UnusedHeaderColor;
                        bool clickedH = GUILayout.Button(row.Label, hst, GUILayout.Height(stgRowH));
                        GUI.contentColor = prevHCol;
                        if (clickedH)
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
                        Color prevSCol = GUI.contentColor;
                        if (stg.isUnusedInGame && !isSelected)
                            GUI.contentColor = UnusedContentColor;
                        bool clickedS = GUILayout.Button(row.Label, st, GUILayout.Height(stgRowH));
                        GUI.contentColor = prevSCol;
                        if (clickedS)
                            StartCoroutine(LoadStageTask(stg));
                    }
                }

                if (sLast < totalRows - 1)
                    GUILayout.Space((totalRows - 1 - sLast) * stgRowStride);
            }
            GUILayout.EndScrollView();
        }

        private static readonly System.Text.RegularExpressions.Regex SanitizeUrlRegex =
            new System.Text.RegularExpressions.Regex(@"(?:https?|file)://[^\s""]+",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
        private static readonly System.Text.RegularExpressions.Regex SanitizeUncRegex =
            new System.Text.RegularExpressions.Regex(@"\\\\[^\s""]*(?:\s+[^\s""]*[\\/][^\s""]*)*",
                System.Text.RegularExpressions.RegexOptions.Compiled);
        private static readonly System.Text.RegularExpressions.Regex SanitizeDriveRegex =
            new System.Text.RegularExpressions.Regex(@"[A-Za-z]:[\\/][^\s""]*(?:\s+[^\s""]*[\\/][^\s""]*)*",
                System.Text.RegularExpressions.RegexOptions.Compiled);
        private static readonly System.Text.RegularExpressions.Regex SanitizeUnixHomeRegex =
            new System.Text.RegularExpressions.Regex(@"/(?:Users|home)/[^\s""/]+/[^\s""]*",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        private readonly Dictionary<string, string> _sanitizeCache = new Dictionary<string, string>(512, StringComparer.Ordinal);

        private static bool MayContainSensitivePathOrUrl(string text)
        {
            int len = text.Length;
            for (int i = 0; i < len; i++)
            {
                char c = text[i];
                if (c == '\\')
                {
                    if (i + 1 < len && text[i + 1] == '\\') return true; // UNC
                }
                else if (c == ':')
                {
                    if (i + 2 < len && text[i + 1] == '/' && text[i + 2] == '/') return true; // ://
                    if (i > 0 && i + 1 < len && (text[i + 1] == '\\' || text[i + 1] == '/'))
                    {
                        char prev = text[i - 1];
                        if ((prev >= 'A' && prev <= 'Z') || (prev >= 'a' && prev <= 'z')) return true; // C:\ or C:/
                    }
                }
                else if (c == '/' && i + 5 < len)
                {
                    char n1 = text[i + 1];
                    if (n1 == 'U' || n1 == 'u' || n1 == 'H' || n1 == 'h') return true; // /Users/ or /home/
                }
            }
            return false;
        }

        private string SanitizeSensitiveText(string text)
        {
            if (_showSensitiveInfo || string.IsNullOrEmpty(text))
                return text ?? string.Empty;

            if (_sanitizeCache.TryGetValue(text, out string cached))
                return cached;

            // Zero-allocation fast path: 90%+ of UI/log strings have no URL or local path trigger!
            if (!MayContainSensitivePathOrUrl(text))
                return text;

            // URL first (http/file mirrors may embed local paths or usernames), then any
            // hard/local path: UNC shares, drive-absolute paths on ANY drive/folder (not just
            // under \Users\<name>), and Unix-style home paths. Game-internal relative asset
            // paths (hd/..., jp/assets/...) intentionally pass through untouched.
            string s = SanitizeUrlRegex.Replace(text, @"<URL (Hidden)>");
            s = SanitizeUncRegex.Replace(s, @"<Path (Hidden)>");
            s = SanitizeDriveRegex.Replace(s, @"<Path (Hidden)>");
            s = SanitizeUnixHomeRegex.Replace(s, @"<Path (Hidden)>");

            if (_sanitizeCache.Count >= 512)
                _sanitizeCache.Clear();
            _sanitizeCache[text] = s;
            return s;
        }

        private void DrawPersistentAssetFolderBar(float innerW)
        {
            float fixedButtonsW = 46f + 56f + 42f + 42f + (_isReady ? 28f : 0f) + 36f + 28f;
            float fieldW = Mathf.Max(70f, innerW - fixedButtonsW);

            GUILayout.BeginHorizontal(GUILayout.MaxWidth(innerW));
            GUILayout.Label("Assets:", _smallLabelStyle, GUILayout.Width(46));
            if (_showSensitiveInfo)
            {
                GUI.SetNextControlName("AssetFolderField");
                _customAssetPathInput = GUILayout.TextField(_customAssetPathInput ?? string.Empty, _textFieldStyle, GUILayout.Width(fieldW), GUILayout.Height(22));
            }
            else
            {
                GUILayout.Box("<Hidden Path · Click 'Safe' to view>", _textFieldStyle, GUILayout.Width(fieldW), GUILayout.Height(22));
            }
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
            if (GUILayout.Button("DL", _downloaderOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(32), GUILayout.Height(22)))
            {
                _downloaderOpen = !_downloaderOpen;
                if (_downloaderOpen)
                {
                    _bgmPickerOpen = false;
                    _stagePickerOpen = false;
                    _debugLogOpen = false;
                    EnsureDownloaderReady();
                }
            }
            GUILayout.EndHorizontal();
        }

        private void DrawMouseLookBanner()
        {
            string modeLabel = _orbitCam != null && _orbitCam.FreeCamMode
                ? "Mouse Look ON (Free Cam) — Move mouse to look | WASD: Move | [L] or [Esc] to unlock"
                : "Mouse Look ON (Orbit) — Move mouse to rotate | R-Hold: Pan | Scroll: Zoom | [L] or [Esc] to unlock";
            float bw = Mathf.Min(Screen.width - 20f, 590f);
            float bx = _showUI
                ? Mathf.Clamp(_drawerRect.xMax + 14f, 10f, Mathf.Max(10f, Screen.width - bw - 10f))
                : (Screen.width - bw) * 0.5f;
            Rect bannerRect = new Rect(bx, 10f, bw, 30f);
            GUI.Box(bannerRect, modeLabel, _panelStyle);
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
            string[] chNames = GearChannelTabNames;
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

            // Hex Color Shortcut (#RRGGBB) for quick exact color picking / pasting
            Color activeChCol = GetChannelColor(paint, _gearPaintChannel);
            if (_gearHexLastChannel != _gearPaintChannel ||
                Mathf.Abs(activeChCol.r - _gearHexLastColor.r) > 0.004f ||
                Mathf.Abs(activeChCol.g - _gearHexLastColor.g) > 0.004f ||
                Mathf.Abs(activeChCol.b - _gearHexLastColor.b) > 0.004f)
            {
                _gearHexLastChannel = _gearPaintChannel;
                _gearHexLastColor = activeChCol;
                _gearHexInput = "#" + ColorUtility.ToHtmlStringRGB(activeChCol);
            }
            GUILayout.BeginHorizontal();
            GUILayout.Label("Hex:", _smallLabelStyle, GUILayout.Width(30));
            Rect hexSw = GUILayoutUtility.GetRect(18f, 20f, GUILayout.Width(18f));
            GUI.color = new Color(activeChCol.r, activeChCol.g, activeChCol.b, 1f);
            GUI.DrawTexture(hexSw, _whiteTex);
            GUI.color = prevGuiCol;
            GUI.SetNextControlName("GearHexField");
            _gearHexInput = GUILayout.TextField(_gearHexInput ?? "#FFFFFF", 9, _textFieldStyle, GUILayout.Width(76), GUILayout.Height(20));
            bool applyHex = GUILayout.Button("Apply", _resetBtnStyle, GUILayout.Width(46), GUILayout.Height(20));
            if (Event.current.type == EventType.KeyDown &&
                (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter) &&
                GUI.GetNameOfFocusedControl() == "GearHexField")
            {
                applyHex = true;
                Event.current.Use();
            }
            if (GUILayout.Button("Paste", _resetBtnStyle, GUILayout.Width(46), GUILayout.Height(20)))
            {
                string clip = (GUIUtility.systemCopyBuffer ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(clip))
                {
                    _gearHexInput = clip.StartsWith("#") ? clip : "#" + clip;
                    applyHex = true;
                }
            }
            if (GUILayout.Button("Copy", _resetBtnStyle, GUILayout.Width(42), GUILayout.Height(20)))
            {
                string hexOut = "#" + ColorUtility.ToHtmlStringRGB(activeChCol);
                GUIUtility.systemCopyBuffer = hexOut;
                _statusText = $"Copied {chNames[_gearPaintChannel]} color {hexOut}";
            }
            GUILayout.EndHorizontal();

            if (applyHex)
            {
                string raw = (_gearHexInput ?? string.Empty).Trim();
                if (!raw.StartsWith("#")) raw = "#" + raw;
                if (ColorUtility.TryParseHtmlString(raw, out Color parsedCol))
                {
                    float str = activeChCol.a > 0.05f ? activeChCol.a : (_gearPaintChannel == 0 ? 0.85f : 0.75f);
                    Color applied = new Color(parsedCol.r, parsedCol.g, parsedCol.b, str);
                    SetChannelColor(paint, _gearPaintChannel, applied);
                    _gearHexLastColor = applied;
                    _gearHexInput = "#" + ColorUtility.ToHtmlStringRGB(applied);
                    paint.Enabled = true;
                    changed = true;
                    _statusText = $"Applied {_gearHexInput} to {chNames[_gearPaintChannel]}";
                }
                else
                {
                    _statusText = $"Invalid hex color '{_gearHexInput}' (use #RRGGBB)";
                }
            }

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
            if (_slots.Count > 1) DrawComparison();

            if (_partsDirty && Event.current.type == EventType.Layout)
                RebuildFilteredParts();

            bool gearGfxOpenForPass = _gearGfxOpen;
            bool gearPaintOpenForPass = _gearPaintOpen;
            PartCategory selectedCatForPass = _selectedCategory;
            bool hadPartSearch = !string.IsNullOrEmpty(_partSearch);
            bool accAdjustOpenForPass = _accAdjustOpen;
            PartSortMode partSortModeForPass = _partSortMode;
            bool groupPartsForPass = _groupPartsByActress;

            GUILayout.BeginHorizontal();
            bool isHome = _assembler.DisplayMode == AvatarDisplayMode.Home;
            if (GUILayout.Button("Home Mode", isHome ? _btnActiveStyle : _btnStyle, GUILayout.Height(23)))
            {
                _assembler.SetDisplayMode(AvatarDisplayMode.Home);
                MarkSceneDirty();
            }
            if (GUILayout.Button("Battle Mode", !isHome ? _btnActiveStyle : _btnStyle, GUILayout.Height(23)))
            {
                _assembler.SetDisplayMode(AvatarDisplayMode.Battle);
                MarkSceneDirty();
            }
            if (GUILayout.Button("Reset Gear", _resetBtnStyle, GUILayout.Width(72), GUILayout.Height(23)))
            {
                _assembler.RemoveCategory(PartCategory.TopGear);
                _assembler.RemoveCategory(PartCategory.BottomGear);
                _assembler.RemoveCategory(PartCategory.ShotWeapon);
                _assembler.RemoveCategory(PartCategory.MeleeWeapon);
                _assembler.RemoveCategory(PartCategory.SpGear);
                _assembler.RemoveCategory(PartCategory.Vernier);
                _assembler.RemoveCategory(PartCategory.Accessory);
                ActiveSlot?.EffectPlayer?.StopGearSocketFx();
            }
            if (GUILayout.Button("Export .glb", _resetBtnActiveStyle, GUILayout.Width(74), GUILayout.Height(23)))
                StartExportCurrentActress(asGlb: true);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            bool nextAutoPairFaceHair = GUILayout.Toggle(_autoPairFaceHair, " Auto Face/Hair");
            if (nextAutoPairFaceHair != _autoPairFaceHair)
            {
                _autoPairFaceHair = nextAutoPairFaceHair;
                MarkSceneDirty();
            }
            bool nextAutoHomePose = GUILayout.Toggle(_autoPlayDefaultHomePose, " Auto Home Pose");
            if (nextAutoHomePose != _autoPlayDefaultHomePose)
            {
                _autoPlayDefaultHomePose = nextAutoHomePose;
                MarkSceneDirty();
            }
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

            // Top / Bottom Gear Open & Close Switch + AGA CS Gear/Weapon Paint + Gear GFX (Verniers & Socket VFX)
            if (_assembler.CurrentTopGear != null || _assembler.CurrentBottomGear != null ||
                _assembler.CurrentShotWeapon != null || _assembler.CurrentMeleeWeapon != null ||
                _assembler.CurrentSpGear != null || _assembler.CurrentVernier != null)
            {
                GUILayout.BeginHorizontal();
                if (_assembler.CurrentTopGear != null)
                {
                    GUILayout.Label("Top:", _smallLabelStyle, GUILayout.Width(32));
                    bool topOpen = _assembler.TopGearOpen;
                    bool hasTopAnim = _assembler.HasTopGearToggle;
                    if (GUILayout.Button("Close", !topOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
                    {
                        _assembler.SetTopGearOpen(false);
                        _statusText = hasTopAnim ? "Top Gear: Closed" : "Top Gear has no open/close animation";
                        MarkSceneDirty();
                    }
                    if (GUILayout.Button(hasTopAnim ? "Open" : "Open*", topOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
                    {
                        _assembler.SetTopGearOpen(true);
                        _statusText = hasTopAnim ? "Top Gear: Opened / Deployed" : "Top Gear has no open/close animation";
                        MarkSceneDirty();
                    }
                }
                if (_assembler.CurrentBottomGear != null)
                {
                    GUILayout.Label("Btm:", _smallLabelStyle, GUILayout.Width(32));
                    bool btmOpen = _assembler.BottomGearOpen;
                    bool hasBtmAnim = _assembler.HasBottomGearToggle;
                    if (GUILayout.Button("Close", !btmOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
                    {
                        _assembler.SetBottomGearOpen(false);
                        _statusText = hasBtmAnim ? "Bottom Gear: Closed" : "Bottom Gear has no open/close animation";
                        MarkSceneDirty();
                    }
                    if (GUILayout.Button(hasBtmAnim ? "Open" : "Open*", btmOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
                    {
                        _assembler.SetBottomGearOpen(true);
                        _statusText = hasBtmAnim ? "Bottom Gear: Opened / Deployed" : "Bottom Gear has no open/close animation";
                        MarkSceneDirty();
                    }
                }
                if (GUILayout.Button(_gearGfxOpen ? "GFX ▲" : "GFX ▼", _gearGfxOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(54), GUILayout.Height(21)))
                    _gearGfxOpen = !_gearGfxOpen;
                if (GUILayout.Button(_gearPaintOpen ? "Paint ▲" : "Paint ▼", _gearPaintOpen ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(60), GUILayout.Height(21)))
                    _gearPaintOpen = !_gearPaintOpen;
                GUILayout.EndHorizontal();

                if (gearGfxOpenForPass)
                    DrawGearGfxPanel();
                if (gearPaintOpenForPass)
                    DrawGearPaintPanel();
            }

            for (int row = 0; row < 2; row++)
            {
                GUILayout.BeginHorizontal();
                for (int col = 0; col < 5; col++)
                {
                    int idx = row * 5 + col;
                    if (idx >= BrowsableCategories.Length) break;
                    PartCategory cat = BrowsableCategories[idx];
                    var style = _selectedCategory == cat ? _btnActiveStyle : _btnStyle;
                    if (GUILayout.Button(CategoryLabels[idx], style, GUILayout.Height(24)))
                    {
                        if (_selectedCategory != cat)
                        {
                            _selectedCategory = cat;
                            _partSubFilter = string.Empty;
                            _partIpPickerOpen = false;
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
            if (hadPartSearch && GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(22)))
            {
                _partSearch = string.Empty;
                _partsDirty = true;
            }
            if (selectedCatForPass != PartCategory.Body && GUILayout.Button("Clear", _resetBtnStyle, GUILayout.Width(44)))
            {
                if (selectedCatForPass == PartCategory.Accessory)
                    _assembler.RemoveAccessorySlot(_activeAccessorySlot);
                else
                    _assembler.RemoveCategory(selectedCatForPass);
                MarkSceneDirty();
            }
            GUILayout.EndHorizontal();

            // Multi-Slot Accessory Selector (4 slots matching original Alice Gear Aegis Dressing Room)
            if (selectedCatForPass == PartCategory.Accessory)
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

                        if (accAdjustOpenForPass)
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

            // Sort By bar (Default / Actress Name) + Usage filter (All / In-Game / Unused)
            DrawInspectionControls(selectedCatForPass);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Sort:", _smallLabelStyle, GUILayout.Width(36));
            DrawPartSortButton("Default", PartSortMode.Default, defaultDesc: false);
            DrawPartSortButton("Actress", PartSortMode.ActressName, defaultDesc: false);
            if (partSortModeForPass != PartSortMode.Default)
            {
                string dirLabel = _partSortDescending ? "▼ Z-A" : "▲ A-Z";
                if (GUILayout.Button(dirLabel, _resetBtnActiveStyle, GUILayout.Width(54), GUILayout.Height(21)))
                {
                    _partSortDescending = !_partSortDescending;
                    _partsScroll = Vector2.zero;
                    _partsDirty = true;
                }
            }
            GUILayout.EndHorizontal();

            int totalNotInGame = _totalCategoryUnused + _totalCategoryDummy;
            if (totalNotInGame > 0 || _partUsageFilter != UsageFilterMode.All)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("Usage:", _smallLabelStyle, GUILayout.Width(42));
                if (GUILayout.Button("All", _partUsageFilter == UsageFilterMode.All ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                {
                    _partUsageFilter = UsageFilterMode.All;
                    _partsScroll = Vector2.zero;
                    _partsDirty = true;
                }
                if (GUILayout.Button("In-Game", _partUsageFilter == UsageFilterMode.InGameOnly ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                {
                    _partUsageFilter = UsageFilterMode.InGameOnly;
                    _partsScroll = Vector2.zero;
                    _partsDirty = true;
                }
                Color prevUsageCol = GUI.contentColor;
                if (_partUsageFilter != UsageFilterMode.UnusedOnly)
                    GUI.contentColor = UnusedContentColor;
                string unusedBtnText = _totalCategoryDummy > 0 && _totalCategoryUnused > 0
                    ? $"Unused ({_totalCategoryUnused}+{_totalCategoryDummy}d)"
                    : $"Unused ({totalNotInGame})";
                if (GUILayout.Button(unusedBtnText, _partUsageFilter == UsageFilterMode.UnusedOnly ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                {
                    _partUsageFilter = _partUsageFilter == UsageFilterMode.UnusedOnly ? UsageFilterMode.All : UsageFilterMode.UnusedOnly;
                    _partsScroll = Vector2.zero;
                    _partsDirty = true;
                }
                GUI.contentColor = prevUsageCol;
                GUILayout.EndHorizontal();
            }

            // Model Filter bar (Contextual sub-filters + IP / Franchise picker)
            DrawPartFilterBar();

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
            if (groupPartsForPass && GUILayout.Button("Expand", _resetBtnStyle, GUILayout.Width(52)))
            {
                foreach (var p in _filteredParts)
                    _expandedActressGroups.Add(GetPartGroupKey(p));
                _partsDirty = true;
            }
            if (groupPartsForPass && GUILayout.Button("Collapse", _resetBtnStyle, GUILayout.Width(58)))
            {
                _expandedActressGroups.Clear();
                _partsScroll = Vector2.zero;
                _partsDirty = true;
            }
            GUILayout.EndHorizontal();

            string unusedSummary = string.Empty;
            if (_totalCategoryDummy > 0 && _totalCategoryUnused > 0)
                unusedSummary = $" ({_totalCategoryUnused} unused · {_totalCategoryDummy} dummy)";
            else if (_totalCategoryUnused > 0)
                unusedSummary = $" ({_totalCategoryUnused} unused)";
            else if (_totalCategoryDummy > 0)
                unusedSummary = $" ({_totalCategoryDummy} dummy)";

            string partSummary = _groupPartsByActress
                ? $"Showing {_filteredParts.Count} / {_totalCategoryParts}{unusedSummary} across {_visibleActressGroupCount} actresses — {ActiveSlot?.ShortLabel}"
                : $"Showing {_filteredParts.Count} / {_totalCategoryParts}{unusedSummary} cached — {ActiveSlot?.ShortLabel}";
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
                        Color prevHCol = GUI.contentColor;
                        if (row.HasUnused && !row.IsExpanded)
                            GUI.contentColor = UnusedHeaderColor;
                        bool clickedH = GUILayout.Button(row.Label, hst, GUILayout.Height(rowHeight));
                        GUI.contentColor = prevHCol;
                        if (clickedH)
                        {
                            if (row.IsIpHeader)
                            {
                                if (!_expandedIpGroups.Remove(row.GroupKey))
                                    _expandedIpGroups.Add(row.GroupKey);
                            }
                            else
                            {
                                if (!_expandedActressGroups.Remove(row.GroupKey))
                                    _expandedActressGroups.Add(row.GroupKey);
                            }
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
                        Color prevContentCol = GUI.contentColor;
                        if (!isSelected)
                        {
                            if (p.isUnimplemented)
                                GUI.contentColor = DummyContentColor;
                            else if (p.isUnusedInGame)
                                GUI.contentColor = UnusedContentColor;
                        }
                        bool clicked = GUILayout.Button(rowText, st, GUILayout.Height(rowHeight));
                        GUI.contentColor = prevContentCol;
                        if (clicked)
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

        private void DrawPartSortButton(string label, PartSortMode mode, bool defaultDesc)
        {
            bool active = _partSortMode == mode;
            if (GUILayout.Button(label, active ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
            {
                if (active && mode != PartSortMode.Default)
                {
                    _partSortDescending = !_partSortDescending;
                }
                else
                {
                    _partSortMode = mode;
                    _partSortDescending = defaultDesc;
                }
                _partsScroll = Vector2.zero;
                _partsDirty = true;
            }
        }

        private void DrawPartSubFilterChip(string label, string filterValue)
        {
            bool active = string.Equals(_partSubFilter, filterValue, StringComparison.OrdinalIgnoreCase);
            if (GUILayout.Button(label, active ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
            {
                _partSubFilter = active ? string.Empty : filterValue;
                _partsScroll = Vector2.zero;
                _partsDirty = true;
            }
        }

        private void DrawPartFilterBar()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Filter:", _smallLabelStyle, GUILayout.Width(38));

            if (_selectedCategory == PartCategory.ShotWeapon)
            {
                DrawPartSubFilterChip("All", string.Empty);
                DrawPartSubFilterChip("Rifle", "Rifle");
                DrawPartSubFilterChip("Bazooka", "Bazooka");
                DrawPartSubFilterChip("Dual", "Dual");
                DrawPartSubFilterChip("Sniper", "Sniper");
            }
            else if (_selectedCategory == PartCategory.MeleeWeapon)
            {
                DrawPartSubFilterChip("All", string.Empty);
                DrawPartSubFilterChip("2H", "2H Sword");
                DrawPartSubFilterChip("Hammer", "Hammer");
                DrawPartSubFilterChip("Lance", "Lance");
                DrawPartSubFilterChip("1H", "1H Blade");
                DrawPartSubFilterChip("CQC", "CQC");
            }
            else if (_selectedCategory == PartCategory.Accessory)
            {
                DrawPartSubFilterChip("All", string.Empty);
                DrawPartSubFilterChip("Glasses", "eyeglasses");
                DrawPartSubFilterChip("Actress", "actress");
                DrawPartSubFilterChip("Shared", "shared");
            }
            else
            {
                DrawPartSubFilterChip("All", string.Empty);
                DrawPartSubFilterChip("AGA", "original");
                DrawPartSubFilterChip("Collab", "collab");
            }

            string ipBtnLabel;
            if (string.IsNullOrEmpty(_partIpFilter))
                ipBtnLabel = _partIpPickerOpen ? "IP ▲" : "IP ▼";
            else if (_partIpFilter == "__collab__")
                ipBtnLabel = _partIpPickerOpen ? "IP:Collab ▲" : "IP:Collab ▼";
            else
            {
                string shortIp = _partIpFilter.Length > 10 ? _partIpFilter.Substring(0, 10) + "…" : _partIpFilter;
                ipBtnLabel = _partIpPickerOpen ? $"{shortIp} ▲" : $"{shortIp} ▼";
            }

            bool hasIp = !string.IsNullOrEmpty(_partIpFilter);
            if (GUILayout.Button(ipBtnLabel, (hasIp || _partIpPickerOpen) ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20), GUILayout.MinWidth(48)))
                _partIpPickerOpen = !_partIpPickerOpen;

            bool anyFilterOrSort = hasIp || !string.IsNullOrEmpty(_partSubFilter) || _partSortMode != PartSortMode.Default || _onlyActiveActressParts || _partUsageFilter != UsageFilterMode.All;
            if (anyFilterOrSort && GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(22), GUILayout.Height(20)))
            {
                _partIpFilter = string.Empty;
                _partSubFilter = string.Empty;
                _partSortMode = PartSortMode.Default;
                _partUsageFilter = UsageFilterMode.All;
                _partSortDescending = true;
                _onlyActiveActressParts = false;
                _partIpPickerOpen = false;
                _partsScroll = Vector2.zero;
                _partsDirty = true;
            }
            GUILayout.EndHorizontal();

            if (_partIpPickerOpen)
            {
                GUILayout.BeginVertical(GUI.skin.box);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("All IPs", string.IsNullOrEmpty(_partIpFilter) ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                {
                    _partIpFilter = string.Empty;
                    _partIpPickerOpen = false;
                    _partsScroll = Vector2.zero;
                    _partsDirty = true;
                }
                if (GUILayout.Button("All Collaborations", _partIpFilter == "__collab__" ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                {
                    _partIpFilter = "__collab__";
                    _partIpPickerOpen = false;
                    _partsScroll = Vector2.zero;
                    _partsDirty = true;
                }
                GUILayout.EndHorizontal();

                // 2-column grid of available IP franchises in this category
                for (int i = 0; i < _availablePartIps.Count; i += 2)
                {
                    GUILayout.BeginHorizontal();
                    for (int col = 0; col < 2 && i + col < _availablePartIps.Count; col++)
                    {
                        string ip = _availablePartIps[i + col];
                        bool sel = string.Equals(_partIpFilter, ip, StringComparison.OrdinalIgnoreCase);
                        if (GUILayout.Button(ip, sel ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                        {
                            _partIpFilter = ip;
                            _partIpPickerOpen = false;
                            _partsScroll = Vector2.zero;
                            _partsDirty = true;
                        }
                    }
                    GUILayout.EndHorizontal();
                }
                GUILayout.EndVertical();
            }
        }

        private void DrawAnimationsTab()
        {
            if (_animPlayer == null) return;

            if (_clipsDirty && Event.current.type == EventType.Layout)
                RebuildFilteredClips();

            int clipFilterModeForPass = _clipFilterMode;
            bool specialGfxForPass = _specialGfxEnabled;
            bool hadClipSearch = !string.IsNullOrEmpty(_clipSearch);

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
            DrawAnimSubFilterBar(clipFilterModeForPass);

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
                    if (!_demoCam.PlayStageCutsceneCamera(_stageLoader.StageRoot))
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

            if (specialGfxForPass)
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
            if (hadClipSearch && GUILayout.Button("↺", _resetBtnStyle, GUILayout.Width(22)))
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
            if (_totalUnusedClipPacks > 0 || _clipOnlyUnused)
            {
                Color prevClipBtn = GUI.contentColor;
                if (!_clipOnlyUnused) GUI.contentColor = UnusedContentColor;
                if (GUILayout.Button($"Unused ({_totalUnusedClipPacks})", _clipOnlyUnused ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(80)))
                {
                    _clipOnlyUnused = !_clipOnlyUnused;
                    _clipsScroll = Vector2.zero;
                    _clipsDirty = true;
                }
                GUI.contentColor = prevClipBtn;
            }
            GUILayout.EndHorizontal();

            var fxPlayer = ActiveSlot?.EffectPlayer;
            string fxTag = string.Empty;
            if (_specialGfxEnabled && fxPlayer != null && !string.IsNullOrEmpty(fxPlayer.ActiveEffectLabel))
                fxTag += $" | FX: {fxPlayer.ActiveEffectLabel}";
            if (fxPlayer != null && !string.IsNullOrEmpty(fxPlayer.ActiveGearSocketFxLabel))
                fxTag += $" | Gear FX: {fxPlayer.ActiveGearSocketFxLabel}";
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
                        Color prevCCol = GUI.contentColor;
                        if (row.IsUnused && !row.IsExpanded)
                            GUI.contentColor = UnusedContentColor;
                        bool clickedPack = GUILayout.Button(row.HeaderLabel, st, GUILayout.Height(clipRowH));
                        GUI.contentColor = prevCCol;
                        if (clickedPack)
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
                        Color prevECol = GUI.contentColor;
                        if ((row.IsUnused || entry.IsUnused) && !active)
                            GUI.contentColor = UnusedContentColor;
                        bool clickedClip = GUILayout.Button(btnText, cst, GUILayout.Height(clipRowH));
                        GUI.contentColor = prevECol;
                        if (clickedClip)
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

        private void DrawAnimSubFilterBar(int clipFilterMode)
        {
            GUILayout.BeginHorizontal();
            switch (clipFilterMode)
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

            if (clipFilterMode == 3 || clipFilterMode == 4 || clipFilterMode == 5 || clipFilterMode == 0)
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
            if (_previewPlayer != null)
            {
                DrawExpressionPreview();
                return;
            }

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
            DrawExpressionLibrary(face);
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
            bool hasStage = _stageLoader != null && _stageLoader.HasStage;
            bool hasSky = _stageLoader != null && _stageLoader.HasSkyBg;
            bool hasFloor = _floorObj != null && _floorObj.activeSelf;
            int sceneSubTabForPass = _sceneSubTab;

            // Compact 3-way sub-tab bar so Stage, Shading, and Lighting never require endless scrolling
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Stage", _sceneSubTab == 0 ? _btnActiveStyle : _btnStyle, GUILayout.Height(23))) _sceneSubTab = 0;
            if (GUILayout.Button("Shading", _sceneSubTab == 1 ? _btnActiveStyle : _btnStyle, GUILayout.Height(23))) _sceneSubTab = 1;
            if (GUILayout.Button("Lighting", _sceneSubTab == 2 ? _btnActiveStyle : _btnStyle, GUILayout.Height(23))) _sceneSubTab = 2;
            GUILayout.EndHorizontal();

            _sceneScroll = GUILayout.BeginScrollView(_sceneScroll);

            if (sceneSubTabForPass == 0)
            {
                if (_stagesDirty && Event.current.type == EventType.Layout)
                    RebuildFilteredStages();

                // 1. 3D Stage Background Browser
                GUILayout.BeginHorizontal();
                GUILayout.Label($"3D Scenes ({_filteredStages.Count}/{_catalog?.Stages.Count ?? 0})", _headerStyle);
                if (GUILayout.Button(_stagePickerOpen ? "List ▴" : "Pop Out ▾", _stagePickerOpen ? _btnActiveStyle : _resetBtnStyle, GUILayout.Width(82), GUILayout.Height(22)))
                {
                    _stagePickerOpen = !_stagePickerOpen;
                    if (_stagePickerOpen) _bgmPickerOpen = false;
                }
                if (hasStage && _stageLoader.HasStageDesks)
                {
                    bool deskOn = _stageLoader.ShowStageDesks;
                    if (GUILayout.Button(deskOn ? "Desk: ON" : "Desk: OFF", deskOn ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(74), GUILayout.Height(22)))
                        _stageLoader.SetStageDesksVisible(!deskOn);
                }
                if (hasStage || hasSky)
                {
                    if (GUILayout.Button("Clear", _resetBtnStyle, GUILayout.Width(54), GUILayout.Height(22)))
                        ClearLoadedStage();
                }
                GUILayout.EndHorizontal();

                DrawStageCategoryAndFilterControls();
                DrawStageVirtualList(ref _stageListScroll, ref _stagesVisFirst, ref _stagesVisLast, 220f, useFixedHeight: true);

                // Stage Spawn Spots & In-Game Camera (only when stage provides them and an actress is loaded)
                if (hasStage && (_stageLoader.SpawnSpots.Count > 0 || _stageLoader.HasInGameCamera) && slot != null)
                {
                    GUILayout.Space(4);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(_stageLoader.SpawnSpots.Count > 0
                        ? $"Move {slot.ShortLabel} to Spot:"
                        : "Stage Camera:", _smallLabelStyle);
                    _autoStageSpotPose = GUILayout.Toggle(_autoStageSpotPose, " Auto Pose", GUILayout.Width(82));
                    if (_stageLoader.CurrentStage != null && _stageLoader.SpawnSpots.Count > 0)
                    {
                        int curSpotIdx = Mathf.Clamp(slot.AssignedSpotIndex, 0, _stageLoader.SpawnSpots.Count - 1);
                        string curSpotName = _stageLoader.SpawnSpots[curSpotIdx].Name;
                        if (GetSpecialStageSpotStates(_stageLoader.CurrentStage.stageId, curSpotIdx, curSpotName) != null &&
                            GUILayout.Button("Stage Pose", _resetBtnStyle, GUILayout.Width(76)))
                        {
                            _stageSpotPoseCycle++;
                            StartCoroutine(PlayStageSpotSpecialPoseRoutine(slot, curSpotIdx, curSpotName, _stageSpotPoseCycle, notifyIfMissing: true));
                        }
                    }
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

                // 2. Active Actress Placement (collapsible, only shown when an actress is loaded)
                if (slot != null)
                {
                    GUILayout.Space(6);
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(_placementOpen || _actressMoveMode
                        ? $"Placement ({slot.ShortLabel}) ▲"
                        : $"Placement ({slot.ShortLabel}) ▼", _resetBtnStyle, GUILayout.Height(22)))
                    {
                        _placementOpen = !_placementOpen;
                    }
                    if (GUILayout.Button(_actressMoveMode ? "Move: ON" : "Move [M]", _actressMoveMode ? _btnActiveStyle : _resetBtnStyle, GUILayout.Width(68), GUILayout.Height(22)))
                        _actressMoveMode = !_actressMoveMode;
                    slot.Visible = GUILayout.Toggle(slot.Visible, " Show", GUILayout.Width(54));
                    GUILayout.EndHorizontal();

                    if (_placementOpen || _actressMoveMode)
                    {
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

                        if (GUILayout.Button("Reset Actress Position", _resetBtnStyle, GUILayout.Height(20)))
                        {
                            slot.Position = slot.DefaultPosition;
                            slot.Yaw = slot.DefaultYaw;
                            slot.ApplyTransform();
                            _orbitCam.FocusFullBody();
                        }
                    }
                }

                // 3. Stage Transform (only when a 3D stage is loaded, collapsible)
                if (hasStage)
                {
                    GUILayout.Space(4);
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(_stageTransformOpen ? "Stage Transform ▲" : "Stage Transform ▼", _resetBtnStyle, GUILayout.Height(22)))
                        _stageTransformOpen = !_stageTransformOpen;
                    if (_stageTransformOpen && GUILayout.Button("Reset", _resetBtnStyle, GUILayout.Width(54), GUILayout.Height(22)))
                        _stageLoader.ResetStageTransform();
                    GUILayout.EndHorizontal();

                    if (_stageTransformOpen)
                    {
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
                }

                // 4. Studio Backdrop & Floor (only show backdrop color swatches when no 3D stage/sky is covering the background)
                if (!hasStage && !hasSky)
                {
                    GUILayout.Space(6);
                    GUILayout.Label("Studio Backdrop", _headerStyle);
                    GUILayout.BeginHorizontal();
                    string[] bgNames = BgPresetLabels;
                    for (int i = 0; i < bgNames.Length; i++)
                    {
                        if (GUILayout.Button(bgNames[i], _bgPreset == i ? _btnActiveStyle : _btnStyle, GUILayout.Height(21)))
                        {
                            _bgPreset = i;
                            _mainCamera.backgroundColor = BgPresets[i];
                        }
                    }
                    GUILayout.EndHorizontal();
                }

                if (_floorObj != null && !hasStage)
                {
                    bool floorActive = GUILayout.Toggle(_floorObj.activeSelf, " Show Studio Floor");
                    if (floorActive != _floorObj.activeSelf)
                        _floorObj.SetActive(floorActive);
                }

                // 5. Physics & Scene Persistence (compact collapsible footer)
                GUILayout.Space(6);
                if (GUILayout.Button(_sceneSystemOpen ? "Physics & Scene Save ▲" : "Physics & Scene Save ▼", _resetBtnStyle, GUILayout.Height(22)))
                    _sceneSystemOpen = !_sceneSystemOpen;

                if (_sceneSystemOpen)
                {
                    GUILayout.BeginHorizontal();
                    PhysBone.Body.GlobalPhysicsEnabled = GUILayout.Toggle(PhysBone.Body.GlobalPhysicsEnabled, " Hair/Skirt Physics");
                    if (GUILayout.Button("Reset Physics", _resetBtnStyle, GUILayout.Width(96), GUILayout.Height(20)))
                    {
                        foreach (var s in _slots)
                        {
                            if (s.Assembler?.CharacterRoot == null) continue;
                            foreach (var pb in s.Assembler.CharacterRoot.GetComponentsInChildren<PhysBone.Body>(true))
                                pb.ResetPhysics();
                        }
                    }
                    GUILayout.EndHorizontal();

                    GUILayout.BeginHorizontal();
                    _autoSaveScene = GUILayout.Toggle(_autoSaveScene, " Auto-Save on Exit");
                    if (GUILayout.Button("Save Now", _resetBtnStyle, GUILayout.Width(70), GUILayout.Height(21)))
                    {
                        SaveSceneNow();
                        _statusText = $"Saved scene ({_slots.Count} actress(es)).";
                    }
                    if (GUILayout.Button("Reset", _resetBtnStyle, GUILayout.Width(54), GUILayout.Height(21)))
                        ResetSavedSceneToFresh();
                    GUILayout.EndHorizontal();
                }
            }
            else if (sceneSubTabForPass == 1)
            {
                // SHADING SUB-TAB: Only show controls relevant to the active Shading Style
                GUILayout.Label("Shading Style Preset", _headerStyle);
                bool consistent = GUILayout.Toggle(_consistentOutlines, " Consistent outlines across camera lenses (viewer shaders)");
                if (consistent != _consistentOutlines)
                {
                    _consistentOutlines = consistent;
                    ApplyLighting();
                    MarkSceneDirty();
                }
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Original AGA", _shadingStyleMode == 0 ? _btnActiveStyle : _btnStyle, GUILayout.Height(25)))
                    ApplyShadingStylePreset(0);
                if (GUILayout.Button("学マス Gakuen Idolmaster", _shadingStyleMode == 1 ? _btnActiveStyle : _btnStyle, GUILayout.Height(25)))
                    ApplyShadingStylePreset(1);
                GUILayout.EndHorizontal();

                GUILayout.Space(4);
                if (_shadingStyleMode == 0)
                {
                    var defPreset = LightPresets[_lightPresetIdx];
                    bool agaChanged = false;
                    agaChanged |= DrawSliderWithReset("Outline Scale", ref _outlineScale, 0f, 2.5f, 1.0f);
                    agaChanged |= DrawSliderWithReset("Brightness", ref _toonBrightness, 0.5f, 1.5f, 1.0f);
                    agaChanged |= DrawSliderWithReset("Rim Strength", ref _agaRimScale, 0f, 2.5f, defPreset.RimScale);
                    agaChanged |= DrawSliderWithReset("Fill Light", ref _agaFillLight, 0f, 0.5f, defPreset.FillLight);
                    if (agaChanged)
                    {
                        ApplyLighting();
                        MarkSceneDirty();
                    }
                }
                else if (_shadingStyleMode == 1)
                {
                    bool gakuChanged = false;
                    gakuChanged |= DrawSliderWithReset("Cel Shadow", ref _gakuShadowStrength, 0f, 1f, 0.72f);
                    gakuChanged |= DrawSliderWithReset("Shadow Softness", ref _gakuShadowSoftness, 0.02f, 0.65f, 0.28f);
                    gakuChanged |= DrawSliderWithReset("Shadow Offset", ref _gakuShadowOffset, -0.25f, 0.45f, 0.14f);
                    gakuChanged |= DrawSliderWithReset("SSS Warmth", ref _gakuSssWarmth, 0f, 1.5f, 0.65f);
                    gakuChanged |= DrawSliderWithReset("Idol Rim", ref _gakuRimStrength, 0f, 1.5f, 0.65f);
                    gakuChanged |= DrawSliderWithReset("Outline Scale", ref _outlineScale, 0f, 2.5f, 0.90f);
                    gakuChanged |= DrawSliderWithReset("Brightness", ref _toonBrightness, 0.5f, 1.5f, 0.98f);
                    if (gakuChanged)
                    {
                        ApplyLighting();
                        MarkSceneDirty();
                    }
                }


                // Shadow Quality (only show fine-tune sliders when shadows are enabled and expanded)
                GUILayout.Space(8);
                GUILayout.Label($"Shadow Quality ({(_shadowResolution > 0 ? _shadowResolution + "px" : "Off")})", _headerStyle);
                bool shadowChanged = false;
                GUILayout.BeginHorizontal();
                int[] shResOpts = ShadowResOptions;
                string[] shResLabels = ShadowResLabels;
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
                    if (_shadingStyleMode == 1)
                    {
                        bool prevSelf = _shadowSelfEnabled;
                        _shadowSelfEnabled = GUILayout.Toggle(_shadowSelfEnabled, " Character Self-Shadowing (GakuMas)");
                        if (_shadowSelfEnabled != prevSelf) shadowChanged = true;
                    }

                    if (GUILayout.Button(_shadowTuneOpen ? "Shadow Tuning ▲" : "Shadow Tuning ▼", _resetBtnStyle, GUILayout.Height(20)))
                        _shadowTuneOpen = !_shadowTuneOpen;

                    if (_shadowTuneOpen)
                    {
                        shadowChanged |= DrawSliderWithReset("Cast Strength", ref _shadowCastStrength, 0f, 1f, 0.55f);
                        shadowChanged |= DrawSliderWithReset("Shadow Dist", ref _shadowDistance, 4f, 40f, 12f);
                        shadowChanged |= DrawSliderWithReset("Depth Bias", ref _shadowBias, 0f, 0.10f, 0.015f);
                        shadowChanged |= DrawSliderWithReset("Normal Bias", ref _shadowNormalBias, 0f, 1.50f, 0.35f);
                    }
                }
                if (shadowChanged)
                {
                    ApplyLighting();
                    MarkSceneDirty();
                }
            }
            else
            {
                // LIGHTING SUB-TAB: Unified Whole-Scene Presets + strictly context-relevant fine-tuning
                GUILayout.BeginHorizontal();
                GUILayout.Label("Scene Lighting Presets", _headerStyle);
                if (GUILayout.Button("Reset All", _resetBtnStyle, GUILayout.Width(68), GUILayout.Height(21))) ResetAllLighting();
                GUILayout.EndHorizontal();

                for (int r = 0; r < 3; r++)
                {
                    GUILayout.BeginHorizontal();
                    for (int c = 0; c < 3; c++)
                    {
                        int idx = r * 3 + c;
                        if (idx >= LightPresets.Length) break;
                        if (GUILayout.Button(LightPresets[idx].Label, _lightPresetIdx == idx ? _btnActiveStyle : _btnStyle, GUILayout.Height(22)))
                            ApplyLightPreset(idx);
                    }
                    GUILayout.EndHorizontal();
                }

                var defPreset = LightPresets[_lightPresetIdx];
                bool lightChanged = false;

                if (hasStage || hasFloor)
                {
                    GUILayout.Space(4);
                    bool prevSyncStage = _syncStageLighting;
                    _syncStageLighting = GUILayout.Toggle(_syncStageLighting, " Sync 3D Stage & Floor Tint");
                    if (_syncStageLighting != prevSyncStage) lightChanged = true;
                    if (_syncStageLighting)
                        lightChanged |= DrawSliderWithReset("Stage Exposure", ref _stageExposure, 0.15f, 1.8f, defPreset.StageExposure);
                }

                GUILayout.Space(4);
                if (GUILayout.Button(_detailedLightOpen ? "Fine-Tune Lighting ▲" : "Fine-Tune Lighting ▼", _resetBtnStyle, GUILayout.Height(22)))
                    _detailedLightOpen = !_detailedLightOpen;

                if (_detailedLightOpen)
                {
                    if (_shadingStyleMode == 1)
                    {
                        // GakuMas uses Key direction + ambient tint
                        GUILayout.Label("Key Direction & Tint (GakuMas)", _smallLabelStyle);
                        lightChanged |= DrawSliderWithReset("Key Yaw", ref _lightYaw, 0f, 360f, defPreset.KeyYaw);
                        lightChanged |= DrawSliderWithReset("Key Pitch", ref _lightPitch, -20f, 90f, defPreset.KeyPitch);
                        lightChanged |= DrawSliderWithReset("Key Temp", ref _lightTemperature, -1f, 1f, defPreset.KeyTemp);
                        float ambR = _agaAmbientColor.r, ambG = _agaAmbientColor.g, ambB = _agaAmbientColor.b;
                        bool ambChg = false;
                        ambChg |= DrawSliderWithReset("Ambient R", ref ambR, 0f, 1.3f, defPreset.AmbientColor.r);
                        ambChg |= DrawSliderWithReset("Ambient G", ref ambG, 0f, 1.3f, defPreset.AmbientColor.g);
                        ambChg |= DrawSliderWithReset("Ambient B", ref ambB, 0f, 1.3f, defPreset.AmbientColor.b);
                        if (ambChg) { _agaAmbientColor = new Color(ambR, ambG, ambB, 1f); lightChanged = true; }
                    }
                    else
                    {
                        // Original AGA uses AvatarAmbientColor RGB + rim tint (+ shadow direction only when shadows are enabled)
                        GUILayout.Label("Character Tint (Original AGA)", _smallLabelStyle);
                        float ambR = _agaAmbientColor.r, ambG = _agaAmbientColor.g, ambB = _agaAmbientColor.b;
                        bool ambChg = false;
                        ambChg |= DrawSliderWithReset("Ambient R", ref ambR, 0f, 1.3f, defPreset.AmbientColor.r);
                        ambChg |= DrawSliderWithReset("Ambient G", ref ambG, 0f, 1.3f, defPreset.AmbientColor.g);
                        ambChg |= DrawSliderWithReset("Ambient B", ref ambB, 0f, 1.3f, defPreset.AmbientColor.b);
                        if (ambChg) { _agaAmbientColor = new Color(ambR, ambG, ambB, 1f); lightChanged = true; }
                        lightChanged |= DrawSliderWithReset("Rim Temp", ref _lightTemperature, -1f, 1f, defPreset.KeyTemp);
                        if (_shadowResolution > 0)
                        {
                            lightChanged |= DrawSliderWithReset("Shadow Yaw", ref _lightYaw, 0f, 360f, defPreset.KeyYaw);
                            lightChanged |= DrawSliderWithReset("Shadow Pitch", ref _lightPitch, -20f, 90f, defPreset.KeyPitch);
                        }
                    }
                }

                if (lightChanged)
                {
                    ApplyLighting();
                    MarkSceneDirty();
                }
            }

            GUILayout.EndScrollView();
        }

        private void DrawGearGfxPanel()
        {
            if (_assembler == null) return;
            GUILayout.BeginVertical(_panelStyle);

            string verLabel = _assembler.CurrentVernier != null ? _assembler.CurrentVernier.partId : "None";
            string verState = _assembler.IsVernierActiveNow ? "ACTIVE" : "Standby";
            GUILayout.Label($"Gear GFX // Vernier ({verLabel} · {verState})", _headerStyle);

            GUILayout.BeginHorizontal();
            GUILayout.Label("Vernier:", _smallLabelStyle, GUILayout.Width(50));
            var vMode = _assembler.VernierMode;
            if (GUILayout.Button("Auto (Anim)", vMode == VernierDisplayMode.Auto ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
            {
                _assembler.SetVernierMode(VernierDisplayMode.Auto);
                EnsureVernierAttachedIfNeeded();
            }
            if (GUILayout.Button("Manual ON", vMode == VernierDisplayMode.ManualOn ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
            {
                _assembler.SetVernierMode(VernierDisplayMode.ManualOn);
                EnsureVernierAttachedIfNeeded();
            }
            if (GUILayout.Button("OFF", vMode == VernierDisplayMode.Off ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(42), GUILayout.Height(21)))
                _assembler.SetVernierMode(VernierDisplayMode.Off);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            bool nextTrails = GUILayout.Toggle(_assembler.VernierTrailsEnabled, " Jet Trails");
            if (nextTrails != _assembler.VernierTrailsEnabled)
                _assembler.SetVernierTrailsEnabled(nextTrails);
            _assembler.AutoAttachVernier = GUILayout.Toggle(_assembler.AutoAttachVernier, " Auto-Equip");
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Cycle Vernier Style", _btnStyle, GUILayout.Height(21)))
                CycleActiveVernier();
            if (ActiveSlot?.EffectPlayer != null)
            {
                bool sockOn = ActiveSlot.EffectPlayer.GearSocketFxEnabled;
                if (GUILayout.Button(sockOn ? "Socket FX: ON" : "Socket FX: OFF", sockOn ? _btnActiveStyle : _btnStyle, GUILayout.Height(21)))
                    ActiveSlot.EffectPlayer.SetGearSocketFxEnabled(!sockOn);
                if (GUILayout.Button("FX ↻", _resetBtnStyle, GUILayout.Width(44), GUILayout.Height(21)))
                    ActiveSlot.EffectPlayer.CycleGearSocketFx();
            }
            GUILayout.EndHorizontal();

            float verScale = _assembler.VernierScale;
            if (DrawSliderWithReset("Vernier Scale", ref verScale, 0.25f, 2.5f, 1.0f))
                _assembler.SetVernierScale(verScale);

            if (DrawSliderWithReset("Gear FX Scale", ref _specialGfxScale, 0.1f, 3.0f, 1.0f))
            {
                foreach (var s in _slots)
                    s.EffectPlayer?.SetEffectScale(_specialGfxScale);
            }

            GUILayout.EndVertical();
        }

        private void EnsureVernierAttachedIfNeeded()
        {
            if (_assembler == null || _assembler.CurrentVernier != null || !_assembler.HasVernierSockets) return;
            var autoVer = _assembler.FindBestVernierForCurrentGear();
            if (autoVer != null) StartCoroutine(_assembler.AttachPartAsync(autoVer, msg => _statusText = msg));
        }

        private void EnsureDownloaderReady()
        {
            if (_assetDownloader == null)
                _assetDownloader = new AgaAssetDownloader();
            if (string.IsNullOrEmpty(_downloaderSourceInput))
                _downloaderSourceInput = AgaAssetDownloader.LoadSavedSourceUrl();

            var ready = System.Threading.Interlocked.Exchange(ref _pendingMissingScan, null);
            if (ready != null)
                _missingScan = ready;

            if (_missingScan == null && !_missingScanRunning)
                RefreshMissingScan();
        }

        private void RefreshMissingScan()
        {
            if (_missingScanRunning) return;
            string dir = !string.IsNullOrEmpty(_customAssetPathInput) && Directory.Exists(_customAssetPathInput)
                ? _customAssetPathInput
                : AliceGearLocator.FindAssetPath();
            _missingScanRunning = true;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var result = AgaAssetDownloader.ScanMissingAssets(dir);
                    System.Threading.Interlocked.Exchange(ref _pendingMissingScan, result);
                }
                finally
                {
                    _missingScanRunning = false;
                }
            });
        }

        private HashSet<string> CollectActressKnownPrefixes(string actressId)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_catalog == null || string.IsNullOrEmpty(actressId)) return set;
            for (int i = 0; i < _catalog.AllParts.Count; i++)
            {
                var p = _catalog.AllParts[i];
                if (p == null || !string.Equals(p.actressId, actressId, StringComparison.OrdinalIgnoreCase)) continue;
                string[] segs = p.partId.Split('_');
                // Only chr1/fce1/hir1/spa1/ver1 use seg[1] as actressId.
                // For gear/weapons/accessories (arm1/leg1/shw1/fiw1/acs1), seg[1] is a shared series ID,
                // so match seg[0]_seg[1]_seg[2]_ to keep _001/_002/_opt variants without pulling unrelated items.
                if (p.category == PartCategory.Body || p.category == PartCategory.Face ||
                    p.category == PartCategory.Hair || p.category == PartCategory.SpGear ||
                    p.category == PartCategory.Vernier)
                {
                    if (segs.Length >= 2)
                        set.Add(segs[0] + "_" + segs[1] + "_");
                }
                else
                {
                    if (segs.Length >= 3)
                        set.Add(segs[0] + "_" + segs[1] + "_" + segs[2] + "_");
                    else if (!string.IsNullOrEmpty(p.partId))
                        set.Add(p.partId);
                }
            }
            return set;
        }

        private void DrawAssetDownloaderPanel()
        {
            EnsureDownloaderReady();
            string targetDir = !string.IsNullOrEmpty(_customAssetPathInput) && Directory.Exists(_customAssetPathInput)
                ? _customAssetPathInput
                : (AliceGearLocator.FindAssetPath() ?? AliceGearLocator.GetDefaultAssetPath());

            if (!_dlUiSnapshotReady || Event.current == null || Event.current.type == EventType.Layout)
            {
                _dlUiSnapshotReady = true;
                _dlUiMissingScan = _missingScan;
                _dlUiMissingScanRunning = _missingScanRunning;
                _dlUiShowSensitive = _showSensitiveInfo;
                int snapLocalRev = 0;
                if (_dlUiMissingScan != null)
                    int.TryParse(_dlUiMissingScan.Revision, out snapLocalRev);
                var snapCheckRes = _manifestCheckResult;
                _dlUiManifestUpdateReady = snapCheckRes != null && snapCheckRes.Ok &&
                                           snapCheckRes.HasUpdate && snapCheckRes.LatestRevision > snapLocalRev;
                _dlUiManifestNextRev = _dlUiManifestUpdateReady ? snapCheckRes.LatestRevision : 0;
                _dlUiManifestStatus = _manifestCheckStatus ?? string.Empty;
                _dlUiTestResult = _downloaderTestResult ?? string.Empty;
                _dlUiIsRunning = _assetDownloader.IsRunning;
                _dlUiStatusMessage = _assetDownloader.StatusMessage ?? string.Empty;
                _dlUiProgress = _assetDownloader.Progress;
            }

            var scan = _dlUiMissingScan;
            bool scanRunning = _dlUiMissingScanRunning;
            bool showSensitive = _dlUiShowSensitive;
            bool manifestUpdateReady = _dlUiManifestUpdateReady;
            int manifestNextRev = _dlUiManifestNextRev;
            string manifestStatus = _dlUiManifestStatus;
            string testResult = _dlUiTestResult;
            bool dlRunning = _dlUiIsRunning;
            string dlStatusMsg = _dlUiStatusMessage;
            float dlProgress = _dlUiProgress;

            GUILayout.BeginArea(_downloaderRect, _panelStyle);
            try
            {

            GUILayout.BeginHorizontal();
            GUILayout.Label("DMM AGA Missing Asset Downloader", _headerStyle, GUILayout.ExpandWidth(true));
            GUI.enabled = !scanRunning;
            if (GUILayout.Button(scanRunning ? "Scan..." : "Rescan", _resetBtnStyle, GUILayout.Width(60), GUILayout.Height(22)))
                RefreshMissingScan();
            GUI.enabled = true;
            if (GUILayout.Button("✕", _resetBtnStyle, GUILayout.Width(26), GUILayout.Height(22)))
                _downloaderOpen = false;
            GUILayout.EndHorizontal();

            string targetDisplay = showSensitive ? targetDir : "<DMM AGA Cache (Hidden)>";
            string manInfo = scan != null && !string.IsNullOrEmpty(scan.CommonManifestName)
                ? $"Manifest: {scan.CommonManifestName} (rev {scan.Revision}) -> Target: {targetDisplay}"
                : (scanRunning
                    ? $"Scanning manifest & local cache in background... ({targetDisplay})"
                    : $"No common.<rev> manifest found in {targetDisplay}");
            GUILayout.Label(manInfo, _smallWrapLabelStyle);

            // Manifest version check & update controls
            int localManifestRev = 0;
            if (scan != null)
                int.TryParse(scan.Revision, out localManifestRev);

            GUILayout.BeginHorizontal();
            GUI.enabled = !dlRunning && !string.IsNullOrWhiteSpace(_downloaderSourceInput);
            if (GUILayout.Button("Check Manifest", _resetBtnStyle, GUILayout.Width(108), GUILayout.Height(21)))
            {
                AgaAssetDownloader.SaveSourceUrl(_downloaderSourceInput);
                _manifestCheckStatus = "Checking for latest DMM AGA manifest...";
                _ = _assetDownloader.CheckLatestManifestAsync(
                    _downloaderSourceInput,
                    targetDir,
                    localManifestRev,
                    res =>
                    {
                        _manifestCheckResult = res;
                        _manifestCheckStatus = res != null ? res.Message : string.Empty;
                        _downloaderFinishedMsg = _manifestCheckStatus;
                        _downloaderPendingStatus = true;
                    });
            }
            if (manifestUpdateReady)
            {
                int nextRev = manifestNextRev;
                if (GUILayout.Button($"Update to rev {nextRev}", _btnActiveStyle, GUILayout.Width(134), GUILayout.Height(21)))
                {
                    AgaAssetDownloader.SaveSourceUrl(_downloaderSourceInput);
                    _manifestCheckStatus = $"Updating manifest to rev {nextRev}...";
                    _ = _assetDownloader.StartManifestUpdateAsync(
                        _downloaderSourceInput,
                        targetDir,
                        nextRev,
                        (ok, msg) =>
                        {
                            _manifestCheckStatus = msg;
                            if (ok && _manifestCheckResult != null)
                            {
                                _manifestCheckResult.HasUpdate = false;
                                _manifestCheckResult.Message = msg;
                            }
                            _downloaderFinishedMsg = msg;
                            if (ok) _downloaderPendingRefresh = true;
                            else _downloaderPendingStatus = true;
                        });
                }
            }
            else
            {
                if (GUILayout.Button("Check & Update", _resetBtnActiveStyle, GUILayout.Width(112), GUILayout.Height(21)))
                {
                    AgaAssetDownloader.SaveSourceUrl(_downloaderSourceInput);
                    _manifestCheckStatus = "Checking for latest DMM AGA manifest...";
                    _ = _assetDownloader.StartCheckAndUpdateManifestAsync(
                        _downloaderSourceInput,
                        targetDir,
                        localManifestRev,
                        (res, updated, msg) =>
                        {
                            _manifestCheckResult = res;
                            _manifestCheckStatus = msg;
                            _downloaderFinishedMsg = msg;
                            if (updated) _downloaderPendingRefresh = true;
                            else _downloaderPendingStatus = true;
                        });
                }
            }
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(manifestStatus))
                GUILayout.Label(SanitizeSensitiveText(manifestStatus), _smallWrapLabelStyle);

            if (scan != null && scan.FullTotalCount > 0)
            {
                float fullPct = scan.FullTotalBytes > 0
                    ? (float)(scan.CachedTotalBytes * 100.0 / scan.FullTotalBytes)
                    : 0f;
                float viewerPct = scan.FullViewerBytes > 0
                    ? (float)(scan.CachedViewerBytes * 100.0 / scan.FullViewerBytes)
                    : 0f;
                GUILayout.Label(
                    $"Current Cache: {AgaAssetDownloader.FormatSize(scan.CachedTotalBytes)} ({scan.CachedTotalCount} files)  /  " +
                    $"Full Game: {AgaAssetDownloader.FormatSize(scan.FullTotalBytes)} ({scan.FullTotalCount} files)  [{fullPct:F1}%]",
                    _smallLabelStyle);
                GUILayout.Label(
                    $"Viewer Assets: {AgaAssetDownloader.FormatSize(scan.CachedViewerBytes)} / {AgaAssetDownloader.FormatSize(scan.FullViewerBytes)}  " +
                    $"[{viewerPct:F1}% · Missing {AgaAssetDownloader.FormatSize(scan.BytesByCategory[MissingAssetCategory.ViewerAll])}]",
                    _smallLabelStyle);
            }

            // 1. Source CDN URL or Local Mirror Folder (pre-filled with official COLOPL PC CDN, masked by default)
            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Source (DMM PC CDN pre-filled, or Local Mirror Folder)", _smallLabelStyle, GUILayout.ExpandWidth(true));
            if (GUILayout.Button(showSensitive ? "Hide URL/Paths" : "Show URL/Paths", showSensitive ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Width(104), GUILayout.Height(19)))
                _showSensitiveInfo = !_showSensitiveInfo;
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            if (showSensitive)
            {
                _downloaderSourceInput = GUILayout.TextField(_downloaderSourceInput ?? string.Empty, _textFieldStyle, GUILayout.Height(22));
            }
            else
            {
                bool isDefaultCdn = string.Equals((_downloaderSourceInput ?? string.Empty).Trim(), AgaAssetDownloader.DefaultCdnBaseUrl, StringComparison.OrdinalIgnoreCase);
                string maskedSrc = isDefaultCdn
                    ? "<Official DMM PC CDN (Hidden)>"
                    : (AgaAssetDownloader.IsLocalMirrorFolder(_downloaderSourceInput) ? "<Local Mirror Folder (Hidden)>" : "<Custom Source URL (Hidden)>");
                GUILayout.Box(maskedSrc, _textFieldStyle, GUILayout.ExpandWidth(true), GUILayout.Height(22));
            }
            if (GUILayout.Button("DMM CDN", _resetBtnStyle, GUILayout.Width(66), GUILayout.Height(22)))
            {
                _downloaderSourceInput = AgaAssetDownloader.DefaultCdnBaseUrl;
                AgaAssetDownloader.SaveSourceUrl(_downloaderSourceInput);
            }
            if (GUILayout.Button("Folder", _resetBtnStyle, GUILayout.Width(52), GUILayout.Height(22)))
            {
                string picked = WindowsFolderPicker.PickFolder("Select AGA Asset Mirror / Backup Folder");
                if (!string.IsNullOrEmpty(picked))
                {
                    _downloaderSourceInput = picked;
                    AgaAssetDownloader.SaveSourceUrl(picked);
                }
            }
            if (GUILayout.Button("Test", _resetBtnActiveStyle, GUILayout.Width(46), GUILayout.Height(22)))
            {
                AgaAssetDownloader.SaveSourceUrl(_downloaderSourceInput);
                _downloaderTestResult = "Testing source...";
                _ = _assetDownloader.TestSourceAsync(_downloaderSourceInput, scan).ContinueWith(t =>
                {
                    _downloaderTestResult = t.IsFaulted ? $"Test error: {t.Exception?.GetBaseException().Message}" : t.Result.message;
                });
            }
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(testResult))
                GUILayout.Label(SanitizeSensitiveText(testResult), _smallWrapLabelStyle);

            // 2. Active Progress Bar & Cancel
            if (dlRunning)
            {
                GUILayout.Space(4);
                Rect pb = GUILayoutUtility.GetRect(100, 18);
                GUI.Box(pb, string.Empty);
                GUI.Box(new Rect(pb.x, pb.y, pb.width * dlProgress, pb.height), string.Empty, _btnActiveStyle);
                GUILayout.BeginHorizontal();
                GUILayout.Label(SanitizeSensitiveText(dlStatusMsg), _smallWrapLabelStyle, GUILayout.ExpandWidth(true));
                if (GUILayout.Button("Cancel", _resetBtnStyle, GUILayout.Width(64), GUILayout.Height(21)))
                    _assetDownloader.Cancel();
                GUILayout.EndHorizontal();
            }
            else if (!string.IsNullOrEmpty(dlStatusMsg) &&
                     dlStatusMsg != "Idle" &&
                     !string.Equals(dlStatusMsg, manifestStatus, StringComparison.Ordinal))
            {
                GUILayout.Label(SanitizeSensitiveText(dlStatusMsg), _smallWrapLabelStyle);
            }

            // 3. Batch Missing/Outdated Assets Download (covers what in-game Full Download skipped)
            if (scan != null)
            {
                GUILayout.Space(6);
                GUILayout.Label("Download Missing / Outdated Assets to DMM Cache", _headerStyle);

                MissingAssetCategory[] cats =
                {
                    MissingAssetCategory.ViewerAll,
                    MissingAssetCategory.Parts,
                    MissingAssetCategory.Clips,
                    MissingAssetCategory.Effects,
                    MissingAssetCategory.Stages,
                    MissingAssetCategory.Bgm,
                    MissingAssetCategory.Everything
                };
                string[] catNames =
                {
                    "All Viewer Assets (Parts+Clips+FX+Stages+BGM)",
                    "3D Character & Gear Parts (hd/avatar/parts)",
                    "Animations & Cutscenes (hd/avatar/clips)",
                    "Gear & Battle VFX (hd/effect)",
                    "3D Stages & Sky Domes",
                    "BGM Audio Tracks (.cpk)",
                    "Full Game Cache (common + common-ext + rev)"
                };

                bool canStart = !dlRunning && !string.IsNullOrWhiteSpace(_downloaderSourceInput);
                GUI.enabled = canStart;
                for (int i = 0; i < cats.Length; i++)
                {
                    var list = scan.ByCategory[cats[i]];
                    string cachedStr = AgaAssetDownloader.FormatSize(scan.CachedBytesByCategory[cats[i]]);
                    string fullStr = AgaAssetDownloader.FormatSize(scan.FullBytesByCategory[cats[i]]);
                    string missStr = AgaAssetDownloader.FormatSize(scan.BytesByCategory[cats[i]]);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label($"{catNames[i]}  —  {cachedStr} / {fullStr}  (+{list.Count} · {missStr})", _smallLabelStyle, GUILayout.ExpandWidth(true));
                    if (list.Count > 0 && GUILayout.Button("Download", i == 0 ? _btnActiveStyle : _btnStyle, GUILayout.Width(76), GUILayout.Height(20)))
                    {
                        AgaAssetDownloader.SaveSourceUrl(_downloaderSourceInput);
                        _assetDownloader.StartBatchDownloadAsync(
                            _downloaderSourceInput,
                            targetDir,
                            scan.Revision,
                            list,
                            (ok, msg) =>
                            {
                                _downloaderFinishedMsg = msg;
                                if (ok) _downloaderPendingRefresh = true;
                            });
                    }
                    GUILayout.EndHorizontal();
                }
                GUI.enabled = true;

                // 4. Single-Actress Asset Download (grouped by IP / Collaboration)
                GUILayout.Space(8);
                GUILayout.BeginHorizontal();
                GUILayout.Label("Download Single Actress Assets (by IP)", _headerStyle, GUILayout.ExpandWidth(true));
                _downloaderActressSearch = GUILayout.TextField(_downloaderActressSearch ?? string.Empty, _textFieldStyle, GUILayout.Width(160), GUILayout.Height(20));
                GUILayout.EndHorizontal();

                var missingParts = scan.ByCategory[MissingAssetCategory.Parts];
                _downloaderActressScroll = GUILayout.BeginScrollView(_downloaderActressScroll, GUILayout.ExpandHeight(true));
                if (_catalog != null && _catalog.ActressColors != null && _catalog.ActressColors.Count > 0)
                {
                    string q = (_downloaderActressSearch ?? string.Empty).Trim();
                    string activeAid = _assembler?.CurrentBody?.actressId;
                    bool hasDlSearch = !string.IsNullOrEmpty(q);

                    // Cache IP grouping so OnGUI doesn't re-allocate/sort every frame
                    if (_cachedDlActressCount != _catalog.ActressColors.Count ||
                        !string.Equals(_cachedDlSearchKey, q, StringComparison.Ordinal))
                    {
                        _cachedDlIps.Clear();
                        _cachedDlIpOrder.Clear();
                        for (int i = 0; i < _catalog.ActressColors.Count; i++)
                        {
                            var ac = _catalog.ActressColors[i];
                            if (ac == null || string.IsNullOrEmpty(ac.actressId)) continue;
                            string ipName = AgaCatalog.GetActressIpGroup(ac.actressId, out int ipOrd);
                            if (hasDlSearch &&
                                ac.actressName.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                                ac.actressId.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                                ipName.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
                                continue;

                            if (!_cachedDlIps.TryGetValue(ipName, out var grp))
                            {
                                grp = (ipOrd, new List<ActressColorPreset>());
                                _cachedDlIps[ipName] = grp;
                                _cachedDlIpOrder.Add(ipName);
                            }
                            grp.list.Add(ac);
                        }
                        _cachedDlIpOrder.Sort((a, b) => _cachedDlIps[a].order.CompareTo(_cachedDlIps[b].order));
                        _cachedDlSearchKey = q;
                        _cachedDlActressCount = _catalog.ActressColors.Count;
                    }

                    for (int g = 0; g < _cachedDlIpOrder.Count; g++)
                    {
                        string ipName = _cachedDlIpOrder[g];
                        var grp = _cachedDlIps[ipName];
                        bool expanded = hasDlSearch || _expandedDlIpGroups.Contains(ipName);
                        if (GUILayout.Button($"{(expanded ? "▼ " : "▶ ")}[{ipName}] ({grp.list.Count})", expanded ? _btnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
                        {
                            if (!_expandedDlIpGroups.Remove(ipName))
                                _expandedDlIpGroups.Add(ipName);
                        }
                        if (!expanded) continue;

                        GUI.enabled = canStart && missingParts.Count > 0;
                        for (int i = 0; i < grp.list.Count; i++)
                        {
                            var ac = grp.list[i];
                            bool isCurrent = string.Equals(ac.actressId, activeAid, StringComparison.OrdinalIgnoreCase);
                            GUILayout.BeginHorizontal();
                            GUILayout.Label(isCurrent ? $"  ★ [{ac.actressId}] {ac.actressName}" : $"  [{ac.actressId}] {ac.actressName}", _smallLabelStyle, GUILayout.ExpandWidth(true));
                            if (GUILayout.Button("Download", isCurrent ? _btnActiveStyle : _btnStyle, GUILayout.Width(76), GUILayout.Height(20)))
                            {
                                AgaAssetDownloader.SaveSourceUrl(_downloaderSourceInput);
                                var owned = CollectActressKnownPrefixes(ac.actressId);
                                _assetDownloader.StartSingleActressDownloadAsync(
                                    _downloaderSourceInput,
                                    targetDir,
                                    scan.Revision,
                                    ac.actressId,
                                    ac.actressName,
                                    owned,
                                    missingParts,
                                    (ok, msg) =>
                                    {
                                        _downloaderFinishedMsg = msg;
                                        if (ok) _downloaderPendingRefresh = true;
                                    });
                            }
                            GUILayout.EndHorizontal();
                        }
                        GUI.enabled = true;
                    }
                }
                else
                {
                    GUILayout.Label("Load catalog first to browse actresses.", _smallLabelStyle);
                }
                GUILayout.EndScrollView();
            }

            }
            finally
            {
                GUI.enabled = true;
                GUILayout.EndArea();
            }
        }

        private void CycleActiveVernier()
        {
            if (_assembler == null || _catalog == null || _isBusy) return;
            if (!_catalog.PartsByCategory.TryGetValue(PartCategory.Vernier, out var verniers) || verniers == null || verniers.Count == 0) return;
            int idx = -1;
            if (_assembler.CurrentVernier != null)
            {
                for (int i = 0; i < verniers.Count; i++)
                {
                    if (string.Equals(verniers[i].partId, _assembler.CurrentVernier.partId, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }
            }
            var next = verniers[(idx + 1) % verniers.Count];
            _assembler.SetVernierGfxEnabled(true);
            StartCoroutine(_assembler.AttachPartAsync(next, msg => _statusText = msg));
        }

        private void DrawPhotoViewportOverlay()
        {
            bool drawAspect = _showHotsampleFrame && _hotsampleAspectIdx != 0;
            bool drawGrid = _compositionGridMode != 0;
            if (!drawAspect && !drawGrid) return;

            if (_overlayPixelTex == null)
            {
                _overlayPixelTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _overlayPixelTex.SetPixel(0, 0, Color.white);
                _overlayPixelTex.Apply();
            }

            float sw = Screen.width;
            float sh = Screen.height;
            Rect frame = new Rect(0f, 0f, sw, sh);

            if (drawAspect)
            {
                GetTargetScreenshotSize(out int tw, out int th);
                float targetAspect = (float)tw / Mathf.Max(1, th);
                float screenAspect = sw / Mathf.Max(1f, sh);
                if (targetAspect > screenAspect + 0.005f)
                {
                    float fh = sw / targetAspect;
                    float y = (sh - fh) * 0.5f;
                    frame = new Rect(0f, y, sw, fh);
                    Color maskCol = new Color(0f, 0f, 0f, 0.55f);
                    DrawSolidRect(new Rect(0f, 0f, sw, y), maskCol);
                    DrawSolidRect(new Rect(0f, y + fh, sw, sh - (y + fh)), maskCol);
                }
                else if (targetAspect < screenAspect - 0.005f)
                {
                    float fw = sh * targetAspect;
                    float x = (sw - fw) * 0.5f;
                    frame = new Rect(x, 0f, fw, sh);
                    Color maskCol = new Color(0f, 0f, 0f, 0.55f);
                    DrawSolidRect(new Rect(0f, 0f, x, sh), maskCol);
                    DrawSolidRect(new Rect(x + fw, 0f, sw - (x + fw), sh), maskCol);
                }

                // Thin cyan safe-frame border
                Color borderCol = new Color(0.25f, 0.85f, 1.0f, 0.72f);
                DrawSolidRect(new Rect(frame.x, frame.y, frame.width, 1.5f), borderCol);
                DrawSolidRect(new Rect(frame.x, frame.yMax - 1.5f, frame.width, 1.5f), borderCol);
                DrawSolidRect(new Rect(frame.x, frame.y, 1.5f, frame.height), borderCol);
                DrawSolidRect(new Rect(frame.xMax - 1.5f, frame.y, 1.5f, frame.height), borderCol);
            }

            if (drawGrid)
            {
                Color lineCol = new Color(1f, 1f, 1f, 0.32f);
                if (_compositionGridMode == 1) // Rule of Thirds
                {
                    DrawSolidRect(new Rect(frame.x + frame.width / 3f, frame.y, 1f, frame.height), lineCol);
                    DrawSolidRect(new Rect(frame.x + frame.width * 2f / 3f, frame.y, 1f, frame.height), lineCol);
                    DrawSolidRect(new Rect(frame.x, frame.y + frame.height / 3f, frame.width, 1f), lineCol);
                    DrawSolidRect(new Rect(frame.x, frame.y + frame.height * 2f / 3f, frame.width, 1f), lineCol);
                }
                else if (_compositionGridMode == 2) // Golden Ratio (Phi)
                {
                    float g1 = 0.382f, g2 = 0.618f;
                    DrawSolidRect(new Rect(frame.x + frame.width * g1, frame.y, 1f, frame.height), lineCol);
                    DrawSolidRect(new Rect(frame.x + frame.width * g2, frame.y, 1f, frame.height), lineCol);
                    DrawSolidRect(new Rect(frame.x, frame.y + frame.height * g1, frame.width, 1f), lineCol);
                    DrawSolidRect(new Rect(frame.x, frame.y + frame.height * g2, frame.width, 1f), lineCol);
                }
                else if (_compositionGridMode == 3) // Center Crosshair
                {
                    float cx = frame.x + frame.width * 0.5f;
                    float cy = frame.y + frame.height * 0.5f;
                    DrawSolidRect(new Rect(cx, frame.y, 1f, frame.height), lineCol);
                    DrawSolidRect(new Rect(frame.x, cy, frame.width, 1f), lineCol);
                }
            }
        }

        private void DrawSolidRect(Rect r, Color c)
        {
            if (_overlayPixelTex == null || r.width <= 0f || r.height <= 0f) return;
            Color prev = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, _overlayPixelTex);
            GUI.color = prev;
        }

        private void ApplyGlobalTimeControl()
        {
            float scale = _globalTimestop ? 0f : Mathf.Clamp(_globalTimeScale, 0f, 2.0f);
            Time.timeScale = scale;
            foreach (var s in _slots)
            {
                s.Assembler?.SetEmbeddedParticlesPaused(_globalTimestop || scale < 0.001f);
                s.EffectPlayer?.SetParticlesPaused(_globalTimestop || scale < 0.001f);
            }
        }

        private void StepGlobalFrames(int frames)
        {
            if (frames <= 0) return;
            _globalTimestop = true;
            Time.timeScale = 0f;
            float dt = frames / 60f;
            foreach (var s in _slots)
            {
                if (s.AnimPlayer != null && s.AnimPlayer.Duration > 0.001f)
                {
                    float nextT = s.AnimPlayer.CurrentTime + dt * Mathf.Max(0.1f, s.AnimPlayer.PlaybackSpeed);
                    if (s.AnimPlayer.Loop) nextT %= s.AnimPlayer.Duration;
                    else nextT = Mathf.Min(nextT, s.AnimPlayer.Duration);
                    s.AnimPlayer.CurrentTime = nextT;
                }
                s.Assembler?.StepEmbeddedParticles(dt);
                s.EffectPlayer?.StepParticles(dt);
            }
            _statusText = $"Stepped +{frames} frame{(frames > 1 ? "s" : "")} (Timestop)";
        }

        private void SetAllActressesVisible(bool visible)
        {
            _hideAllActresses = !visible;
            foreach (var s in _slots)
            {
                if (s.Assembler?.CharacterRoot != null)
                    s.Assembler.CharacterRoot.SetActive(visible);
            }
        }

        private void DrawPhotoTab()
        {
            bool hasStage = _stageLoader != null && _stageLoader.HasStage;
            bool hasSky = _stageLoader != null && _stageLoader.HasSkyBg;

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Shoot", _photoSubTab == 0 ? _btnActiveStyle : _btnStyle, GUILayout.Height(23))) _photoSubTab = 0;
            if (GUILayout.Button("Camera", _photoSubTab == 1 ? _btnActiveStyle : _btnStyle, GUILayout.Height(23))) _photoSubTab = 1;
            if (GUILayout.Button("Grade", _photoSubTab == 2 ? _btnActiveStyle : _btnStyle, GUILayout.Height(23))) _photoSubTab = 2;
            if (GUILayout.Button("Quality", _photoSubTab == 3 ? _btnActiveStyle : _btnStyle, GUILayout.Height(23))) _photoSubTab = 3;
            GUILayout.EndHorizontal();

            _photoScroll = GUILayout.BeginScrollView(_photoScroll);

            if (_photoSubTab == 0)
            {
                // 1. Hotsampling & Shutter (arbitrary aspect ratio & ultra-res clean PNG capture)
                GUILayout.Label("Hotsampling & Shutter", _headerStyle);
                GetTargetScreenshotSize(out int shotW, out int shotH);

                // Aspect Ratio selector (2 rows of 4)
                for (int r = 0; r < 2; r++)
                {
                    GUILayout.BeginHorizontal();
                    for (int c = 0; c < 4; c++)
                    {
                        int idx = r * 4 + c;
                        if (idx >= HotsampleAspectLabels.Length) break;
                        if (GUILayout.Button(HotsampleAspectLabels[idx], _hotsampleAspectIdx == idx ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                            _hotsampleAspectIdx = idx;
                    }
                    GUILayout.EndHorizontal();
                }

                if (_hotsampleAspectIdx == 7) // Custom W x H
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("W:", _smallLabelStyle, GUILayout.Width(20));
                    string nextW = GUILayout.TextField(_customShotWText, GUILayout.Width(68));
                    if (nextW != _customShotWText)
                    {
                        _customShotWText = nextW;
                        if (int.TryParse(nextW, out int pw)) _customShotWidth = Mathf.Clamp(pw, 128, 8192);
                    }
                    GUILayout.Label("H:", _smallLabelStyle, GUILayout.Width(20));
                    string nextH = GUILayout.TextField(_customShotHText, GUILayout.Width(68));
                    if (nextH != _customShotHText)
                    {
                        _customShotHText = nextH;
                        if (int.TryParse(nextH, out int ph)) _customShotHeight = Mathf.Clamp(ph, 128, 8192);
                    }
                    if (GUILayout.Button("Swap", _resetBtnStyle, GUILayout.Width(48), GUILayout.Height(20)))
                    {
                        int tmp = _customShotWidth; _customShotWidth = _customShotHeight; _customShotHeight = tmp;
                        _customShotWText = _customShotWidth.ToString();
                        _customShotHText = _customShotHeight.ToString();
                    }
                    GUILayout.EndHorizontal();
                }
                else
                {
                    GUILayout.BeginHorizontal();
                    string[] shotLabels = ShotResLabels;
                    for (int i = 0; i < shotLabels.Length; i++)
                    {
                        if (GUILayout.Button(shotLabels[i], _screenshotResMode == i ? _btnActiveStyle : _btnStyle, GUILayout.Height(21)))
                            _screenshotResMode = i;
                    }
                    GUILayout.EndHorizontal();
                }

                _transparentShot = GUILayout.Toggle(_transparentShot, " Transparent PNG · selected actress only, no post-FX");
                DrawCaptureControls(shotW, shotH);

                // Composition Grid & Safe Aspect Frame Overlay
                GUILayout.BeginHorizontal();
                GUILayout.Label("Grid:", _smallLabelStyle, GUILayout.Width(36));
                for (int g = 0; g < CompGridLabels.Length; g++)
                {
                    if (GUILayout.Button(CompGridLabels[g], _compositionGridMode == g ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                        _compositionGridMode = g;
                }
                _showHotsampleFrame = GUILayout.Toggle(_showHotsampleFrame, " Frame", GUILayout.Width(62));
                GUILayout.EndHorizontal();

                // 2. Timestop, Slomo & Frame-Step
                GUILayout.Space(8);
                GUILayout.BeginHorizontal();
                GUILayout.Label("Timestop, Slomo & Frame Skip", _headerStyle);
                if (GUILayout.Button("1.0x", _resetBtnStyle, GUILayout.Width(44), GUILayout.Height(19)))
                {
                    _globalTimestop = false;
                    _globalTimeScale = 1.0f;
                    ApplyGlobalTimeControl();
                }
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                if (GUILayout.Button(_globalTimestop ? "Resume Time ▶" : "Timestop ❚❚", _globalTimestop ? _btnActiveStyle : _btnStyle, GUILayout.Height(23)))
                {
                    _globalTimestop = !_globalTimestop;
                    ApplyGlobalTimeControl();
                }
                if (GUILayout.Button("+1 Frame", _resetBtnStyle, GUILayout.Width(72), GUILayout.Height(23)))
                    StepGlobalFrames(1);
                if (GUILayout.Button("+5 Frames", _resetBtnStyle, GUILayout.Width(74), GUILayout.Height(23)))
                    StepGlobalFrames(5);
                GUILayout.EndHorizontal();

                if (DrawSliderWithReset("Game Speed", ref _globalTimeScale, 0.0f, 2.0f, 1.0f))
                {
                    _globalTimestop = _globalTimeScale < 0.001f;
                    ApplyGlobalTimeControl();
                }

                // 3. Pose, Eye Contact & Visibility (HUD / Actress toggle)
                GUILayout.Space(8);
                GUILayout.Label(_slots.Count > 1 ? "Group Pose, Eye Contact & Visibility" : "Pose, Eye Contact & Visibility", _headerStyle);
                if (_slots.Count > 0)
                {
                    bool multi = _slots.Count > 1;
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(multi ? "All Look At Cam" : "Look At Cam", _btnStyle))
                        foreach (var s in _slots) { s.LookAtEnabled = true; s.SyncLookAt(); }
                    if (GUILayout.Button("Clear Look-At", _resetBtnStyle, GUILayout.Width(90)))
                        foreach (var s in _slots) { s.LookAtEnabled = false; s.SyncLookAt(); }
                    GUILayout.EndHorizontal();

                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(multi ? "Freeze All Poses" : "Freeze Pose", _btnStyle))
                        foreach (var s in _slots) s.AnimPlayer?.SetPlaying(false);
                    if (GUILayout.Button(multi ? "Resume All" : "Resume Pose", _btnStyle))
                        foreach (var s in _slots) s.AnimPlayer?.SetPlaying(true);
                    GUILayout.EndHorizontal();
                }

                GUILayout.BeginHorizontal();
                if (GUILayout.Button(_hideAllActresses ? "Show Actress(es)" : "Hide Actress(es)", _hideAllActresses ? _btnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                    SetAllActressesVisible(_hideAllActresses);
                if (GUILayout.Button("Hide HUD [Tab]", _resetBtnStyle, GUILayout.Height(22)))
                    _showUI = false;
                GUILayout.EndHorizontal();
            }
            else if (_photoSubTab == 1)
            {
                // CAMERA & DOLLY PATHS SUB-TAB
                GUILayout.BeginHorizontal();
                GUILayout.Label("Camera Mode (Orbit / Free Cam)", _headerStyle);
                if (GUILayout.Button("Reset Cam", _resetBtnStyle, GUILayout.Width(72)))
                {
                    _orbitCam.SetMouseLookMode(false);
                    _orbitCam.SetFreeCamMode(false);
                    _orbitCam.MouseLookSensitivity = 3.5f;
                    _cameraFov = 35f;
                    _mainCamera.fieldOfView = _cameraFov;
                    _orbitCam.Roll = 0f;
                    _orbitCam.CameraDamping = 0f;
                    _orbitCam.ShakeStrength = 0f;
                    if (_slots.Count > 1) FocusCameraOnGroup(); else _orbitCam.FocusFullBody();
                }
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Orbit Camera", !_orbitCam.FreeCamMode ? _btnActiveStyle : _btnStyle, GUILayout.Height(24)))
                    _orbitCam.SetFreeCamMode(false);
                if (GUILayout.Button("Free Cam (WASD)", _orbitCam.FreeCamMode ? _btnActiveStyle : _btnStyle, GUILayout.Height(24)))
                    _orbitCam.SetFreeCamMode(true);
                GUILayout.EndHorizontal();

                bool mouseLookOn = _orbitCam.MouseLookMode;
                if (GUILayout.Button(mouseLookOn ? "Mouse Look (No-Click) [L]: ON" : "Mouse Look (No-Click) [L]: OFF", mouseLookOn ? _btnActiveStyle : _btnStyle, GUILayout.Height(24)))
                    ToggleMouseLookMode();
                if (mouseLookOn)
                    DrawSliderWithReset("Look Sens", ref _orbitCam.MouseLookSensitivity, 0.5f, 10f, 3.5f);

                if (_orbitCam.FreeCamMode)
                {
                    GUILayout.Label("WASD: Move | Q/E: Down/Up | Z/X: Tilt | Shift: Fast | Ctrl: Slow", _smallLabelStyle);
                    DrawSliderWithReset("Fly Speed", ref _orbitCam.FreeCamSpeed, 0.2f, 15f, 2.4f);
                }

                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Full Body [F]", _btnStyle)) { _orbitCam.SetFreeCamMode(false); _orbitCam.FocusFullBody(); }
                if (GUILayout.Button("Bust", _btnStyle)) { _orbitCam.SetFreeCamMode(false); _orbitCam.FocusBust(); }
                if (GUILayout.Button("Face [H]", _btnStyle)) { _orbitCam.SetFreeCamMode(false); _orbitCam.FocusFace(); }
                if (_slots.Count > 1 && GUILayout.Button("Group", _btnStyle)) { _orbitCam.SetFreeCamMode(false); FocusCameraOnGroup(); }
                GUILayout.EndHorizontal();

                if (DrawSliderWithReset("Camera FoV", ref _cameraFov, 10f, 110f, 35f))
                    _mainCamera.fieldOfView = _cameraFov;
                DrawSliderWithReset("Camera Roll", ref _orbitCam.Roll, -180f, 180f, 0f);
                GUILayout.BeginHorizontal();
                GUILayout.Label("Tilt:", _smallLabelStyle, GUILayout.Width(36));
                if (GUILayout.Button("-90°", _resetBtnStyle, GUILayout.Height(19))) _orbitCam.Roll = -90f;
                if (GUILayout.Button("-15°", _resetBtnStyle, GUILayout.Height(19))) _orbitCam.Roll = -15f;
                if (GUILayout.Button("0°", _resetBtnStyle, GUILayout.Height(19))) _orbitCam.Roll = 0f;
                if (GUILayout.Button("+15°", _resetBtnStyle, GUILayout.Height(19))) _orbitCam.Roll = 15f;
                if (GUILayout.Button("+90°", _resetBtnStyle, GUILayout.Height(19))) _orbitCam.Roll = 90f;
                GUILayout.EndHorizontal();

                DrawSliderWithReset("Smoothness", ref _orbitCam.CameraDamping, 0f, 0.92f, 0f);
                DrawSliderWithReset("Hand Shake", ref _orbitCam.ShakeStrength, 0f, 1.0f, 0f);
                if (_orbitCam.ShakeStrength > 0.001f)
                    DrawSliderWithReset("Shake Freq", ref _orbitCam.ShakeFrequency, 0.2f, 6.0f, 1.4f);

                // Native VR (OpenXR)
                if (_vrController != null)
                {
                    GUILayout.Space(8);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Native VR (OpenXR)", _headerStyle);
                    if (_vrController.IsVrActive && GUILayout.Button("Recenter", _resetBtnStyle, GUILayout.Width(68), GUILayout.Height(19)))
                        _vrController.RecenterToCharacter();
                    GUILayout.EndHorizontal();

                    bool vrOn = _vrController.IsVrActive;
                    string vrBtnText = _vrController.IsInitializing
                        ? "Starting OpenXR VR..."
                        : (vrOn ? $"Exit VR [F9] ({_vrController.ActiveHmdName})" : "Enter Native VR [F9]");
                    if (GUILayout.Button(vrBtnText, vrOn ? _btnActiveStyle : _btnStyle, GUILayout.Height(26)))
                        _vrController.ToggleVr();

                    if (vrOn)
                    {
                        GUILayout.Label("L-Stick: Move | R-Stick: Turn/Height | A/X: Recenter | L-Trig: Fast | R-Grip: Slow", _smallWrapLabelStyle);
                        float vrScale = _vrController.VrRenderScale;
                        if (DrawSliderWithReset("VR Res Scale", ref vrScale, 0.6f, 2.0f, 1.0f))
                            _vrController.SetVrRenderScale(vrScale);
                        DrawSliderWithReset("World Scale", ref _vrController.WorldScale, 0.25f, 2.5f, 1.0f);
                        GUILayout.BeginHorizontal();
                        GUILayout.Label("Scale:", _smallLabelStyle, GUILayout.Width(42));
                        if (GUILayout.Button("0.5x Fig", _resetBtnStyle, GUILayout.Height(19))) _vrController.WorldScale = 0.5f;
                        if (GUILayout.Button("1.0x Life", _resetBtnStyle, GUILayout.Height(19))) _vrController.WorldScale = 1.0f;
                        if (GUILayout.Button("1.5x", _resetBtnStyle, GUILayout.Height(19))) _vrController.WorldScale = 1.5f;
                        if (GUILayout.Button("2.0x", _resetBtnStyle, GUILayout.Height(19))) _vrController.WorldScale = 2.0f;
                        GUILayout.EndHorizontal();
                        DrawSliderWithReset("Height Offset", ref _vrController.HeightOffset, -1.0f, 1.5f, 0.0f);
                        DrawSliderWithReset("VR Move Spd", ref _vrController.MoveSpeed, 0.4f, 5.0f, 1.8f);
                        GUILayout.BeginHorizontal();
                        _vrController.SnapTurn = GUILayout.Toggle(_vrController.SnapTurn, " Snap Turn (30°)");
                        _vrController.ShowControllers = GUILayout.Toggle(_vrController.ShowControllers, " Show Hands");
                        GUILayout.EndHorizontal();
                    }
                    else
                    {
                        GUILayout.Label("Supports SteamVR, Quest Link / Air Link, Virtual Desktop (VDXR) & WMR via OpenXR.", _smallWrapLabelStyle);
                    }
                }

                // Camera Paths ("Dolly Cam")
                if (_cameraPath != null)
                {
                    GUILayout.Space(8);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label($"Camera Path / Dolly Cam ({_cameraPath.Nodes.Count} nodes)", _headerStyle);
                    if (_cameraPath.Nodes.Count > 0 && GUILayout.Button("Clear", _resetBtnStyle, GUILayout.Width(48), GUILayout.Height(19)))
                        _cameraPath.ClearNodes();
                    GUILayout.EndHorizontal();

                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button("+ Add Keyframe", _btnActiveStyle, GUILayout.Height(23)))
                        _cameraPath.AddNodeFromCurrent();
                    if (_cameraPath.Nodes.Count >= 2)
                    {
                        if (GUILayout.Button(_cameraPath.IsPlaying ? "Pause ❚❚" : "Play Path ▶", _cameraPath.IsPlaying ? _btnActiveStyle : _btnStyle, GUILayout.Height(23)))
                        {
                            if (_cameraPath.IsPlaying) _cameraPath.Pause();
                            else _cameraPath.Play();
                        }
                        if (GUILayout.Button("■", _resetBtnStyle, GUILayout.Width(28), GUILayout.Height(23)))
                            _cameraPath.Stop();
                    }
                    GUILayout.EndHorizontal();

                    DrawSliderWithReset("Path Duration", ref _cameraPath.Duration, 0.5f, 30f, 6.0f);
                    GUILayout.BeginHorizontal();
                    _cameraPath.Loop = GUILayout.Toggle(_cameraPath.Loop, " Loop");
                    _cameraPath.SmoothEase = GUILayout.Toggle(_cameraPath.SmoothEase, " Smooth Ease");
                    GUILayout.EndHorizontal();

                    if (_cameraPath.Nodes.Count >= 2)
                    {
                        float curNorm = _cameraPath.NormalizedTime;
                        float nextNorm = GUILayout.HorizontalSlider(curNorm, 0f, 1f);
                        if (Mathf.Abs(nextNorm - curNorm) > 0.002f)
                        {
                            _cameraPath.Pause();
                            _cameraPath.Scrub(nextNorm);
                        }
                    }

                    for (int n = 0; n < _cameraPath.Nodes.Count; n++)
                    {
                        var node = _cameraPath.Nodes[n];
                        GUILayout.BeginHorizontal();
                        GUILayout.Label($"{n + 1}. FoV {node.Fov:F0}°  Roll {node.Roll:F0}°", _smallLabelStyle);
                        if (GUILayout.Button("Go", _resetBtnStyle, GUILayout.Width(36), GUILayout.Height(19)))
                            _cameraPath.JumpToNode(n);
                        if (GUILayout.Button("✕", _resetBtnStyle, GUILayout.Width(24), GUILayout.Height(19)))
                        {
                            _cameraPath.RemoveNode(n);
                            break;
                        }
                        GUILayout.EndHorizontal();
                    }
                }
            }
            else if (_photoSubTab == 2)
            {
                // Quick Shading Style switcher + Post-FX Grading
                if (_photoFx != null)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Shading:", _smallLabelStyle, GUILayout.Width(58));
                    if (GUILayout.Button("Original AGA", _shadingStyleMode == 0 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                        ApplyShadingStylePreset(0);
                    if (GUILayout.Button("学マス GakuMas", _shadingStyleMode == 1 ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                        ApplyShadingStylePreset(1);
                    GUILayout.EndHorizontal();

                    GUILayout.Space(6);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Photo Post-FX Filters", _headerStyle);
                    if (GUILayout.Button("Reset FX", _resetBtnStyle, GUILayout.Width(68)))
                    {
                        _photoFx.ResetAll();
                        ApplyPhotoFxPreset(0);
                    }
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
                    DrawSliderWithReset("Exposure (EV)", ref _photoFx.Exposure, -2.0f, 2.0f, 0.0f);
                    DrawSliderWithReset("Temperature", ref _photoFx.Temperature, -1.0f, 1.0f, 0.0f);
                    DrawSliderWithReset("FX Brightness", ref _photoFx.Brightness, 0.5f, 1.5f, defFx.Brightness);
                    DrawSliderWithReset("FX Contrast", ref _photoFx.Contrast, 0.5f, 1.6f, defFx.Contrast);
                    DrawSliderWithReset("FX Saturation", ref _photoFx.Saturation, 0f, 1.8f, defFx.Saturation);
                    DrawSliderWithReset("Bloom Glow", ref _photoFx.Bloom, 0f, 1.0f, defFx.Bloom);
                    DrawSliderWithReset("Vignette", ref _photoFx.Vignette, 0f, 1.5f, defFx.Vignette);
                    DrawSliderWithReset("Chromatic Ab.", ref _photoFx.ChromaticAberration, 0f, 1.0f, 0.0f);
                    DrawSliderWithReset("Film Grain", ref _photoFx.FilmGrain, 0f, 1.0f, 0.0f);
                    DrawSliderWithReset("Clarity Sharp", ref _photoFx.Sharpness, 0f, 1.0f, 0.0f);
                    DrawSliderWithReset("Letterbox", ref _photoFx.Letterbox, 0f, 0.20f, 0.0f);

                    GUILayout.Space(6);
                    GUILayout.Label("Camera Depth of Field (DoF)", _headerStyle);
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button("Off", _photoFx.BackgroundBokeh < 0.01f ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                        ApplyDofPreset("Off", 0f, 1.1f, 4.5f, 0f, 0.65f);
                    if (GUILayout.Button("f/1.8", _resetBtnStyle, GUILayout.Height(20)))
                        ApplyDofPreset("Portrait f/1.8", 0.45f, 0.95f, 3.8f, 0f, 0.80f);
                    if (GUILayout.Button("f/2.8", _resetBtnStyle, GUILayout.Height(20)))
                        ApplyDofPreset("Cinematic f/2.8", 0.28f, 1.40f, 5.2f, 0.15f, 0.55f);
                    if (GUILayout.Button("f/1.2", _resetBtnStyle, GUILayout.Height(20)))
                        ApplyDofPreset("Dreamy f/1.2", 0.78f, 0.65f, 2.6f, 0.35f, 1.35f);
                    if (GUILayout.Button("Macro", _resetBtnStyle, GUILayout.Height(20)))
                        ApplyDofPreset("Macro Close-Up", 0.68f, 0.45f, 1.8f, 0.45f, 1.15f);
                    GUILayout.EndHorizontal();

                    DrawSliderWithReset("Aperture Blur", ref _photoFx.BackgroundBokeh, 0f, 1.0f, defFx.Bokeh);
                    if (_photoFx.BackgroundBokeh > 0.001f || _photoFx.FocusPeaking)
                    {
                        GUILayout.BeginHorizontal();
                        _photoFx.FocusPeaking = GUILayout.Toggle(_photoFx.FocusPeaking, " Focus Guide");
                        int mode = GUILayout.Toolbar(!_dofAutoFocus ? 0 : _dofFollowFace ? 2 : 1, FocusLabels);
                        _dofAutoFocus = mode != 0;
                        _dofFollowFace = mode == 2;
                        GUILayout.EndHorizontal();
                        if (_dofFollowFace) DrawSliderWithReset("Face offset (m)", ref _dofFocusOffset, -0.3f, 0.3f, 0f);

                        if (!_dofAutoFocus)
                            DrawSliderWithReset("Focus Dist (m)", ref _dofManualFocusDist, 0.3f, 15f, _orbitCam != null ? _orbitCam.Distance : 2.6f);

                        if (GUILayout.Button(_dofAdvancedOpen ? "DoF Lens Tuning ▲" : "DoF Lens Tuning ▼", _resetBtnStyle, GUILayout.Height(19)))
                            _dofAdvancedOpen = !_dofAdvancedOpen;

                        if (_dofAdvancedOpen)
                        {
                            DrawSliderWithReset("Focus Range", ref _photoFx.FocusRange, 0.2f, 6.0f, 1.1f);
                            DrawSliderWithReset("Blur Falloff", ref _photoFx.DofFalloff, 0.5f, 10.0f, 4.5f);
                            DrawSliderWithReset("Near Blur", ref _photoFx.NearBlur, 0f, 1.0f, 0f);
                            DrawSliderWithReset("Bokeh Pop", ref _photoFx.BokehHighlight, 0f, 2.0f, 0.65f);
                        }
                    }

                    if (GUILayout.Button(_photoTintOpen ? "Color Tint (RGB) ▲" : "Color Tint (RGB) ▼", _resetBtnStyle, GUILayout.Height(20)))
                        _photoTintOpen = !_photoTintOpen;

                    if (_photoTintOpen)
                    {
                        float tr = _photoFx.Tint.r, tg = _photoFx.Tint.g, tb = _photoFx.Tint.b;
                        bool tintChg = false;
                        tintChg |= DrawSliderWithReset("Tint R", ref tr, 0.7f, 1.3f, defFx.Tint.r);
                        tintChg |= DrawSliderWithReset("Tint G", ref tg, 0.7f, 1.3f, defFx.Tint.g);
                        tintChg |= DrawSliderWithReset("Tint B", ref tb, 0.7f, 1.3f, defFx.Tint.b);
                        if (tintChg) _photoFx.Tint = new Color(tr, tg, tb, 1f);
                    }
                }

                // Studio Backdrop Color only when no 3D stage or sky is covering it
                if (!hasStage && !hasSky)
                {
                    GUILayout.Space(8);
                    GUILayout.Label("Studio Backdrop", _headerStyle);
                    GUILayout.BeginHorizontal();
                    string[] bgNames = BgPresetLabels;
                    for (int i = 0; i < bgNames.Length; i++)
                    {
                        if (GUILayout.Button(bgNames[i], _bgPreset == i ? _btnActiveStyle : _btnStyle))
                        {
                            _bgPreset = i;
                            _mainCamera.backgroundColor = BgPresets[i];
                        }
                    }
                    GUILayout.EndHorizontal();
                }
            }
            else
            {
                // QUALITY & EXPORT SUB-TAB
                if (ActiveSlot?.Assembler?.CharacterRoot != null)
                {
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
                    _supersampler.SetMsaaLevel(0);
                    _supersampler.DlaaEnabled = false;
                    _supersampler.DlaaSharpness = 0.35f;
                    _supersampler.SetDlssPreset(DlssRenderPreset.PresetK);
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
                    MarkSceneDirty();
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
                        MarkSceneDirty();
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
                    {
                        _supersampler.SetMsaaLevel(msaaOpts[i]);
                        MarkSceneDirty();
                    }
                }
                GUILayout.EndHorizontal();

                // DLAA: Off | NVIDIA Native (RTX NGX Tensor) | Shader TAA + RCAS
                GUILayout.BeginHorizontal();
                GUILayout.Label("DLAA:", _smallLabelStyle, GUILayout.Width(48));
                DlaaMode curDlaa = _supersampler.CurrentDlaaMode;
                if (GUILayout.Button("Off", curDlaa == DlaaMode.Off ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                {
                    _supersampler.SetDlaaMode(DlaaMode.Off);
                    MarkSceneDirty();
                    AgaDebugLog.Info("Render", "DLAA disabled.");
                }
                string nvLabel = _supersampler.IsNvidiaDlaaRunning
                    ? "NVIDIA RTX ✓"
                    : (_supersampler.IsNvidiaDlaaSupported ? "NVIDIA Native" : "NVIDIA (N/A)");
                if (GUILayout.Button(nvLabel, curDlaa == DlaaMode.NvidiaNative ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                {
                    _supersampler.SetDlaaMode(DlaaMode.NvidiaNative);
                    MarkSceneDirty();
                    AgaDebugLog.Info("Render", $"DLAA set to NVIDIA Native ({_supersampler.NvidiaDlaaStatus}).");
                }
                if (GUILayout.Button("Shader TAA", curDlaa == DlaaMode.ShaderTaa ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                {
                    _supersampler.SetDlaaMode(DlaaMode.ShaderTaa);
                    MarkSceneDirty();
                    AgaDebugLog.Info("Render", "DLAA set to Shader Temporal AA + RCAS.");
                }
                GUILayout.EndHorizontal();

                if (curDlaa == DlaaMode.NvidiaNative)
                {
                    DlssRenderPreset curPreset = _supersampler.CurrentDlssPreset;

                    // Row 1: Primary DLSS 4 / 4.5 Transformer presets + Default / Latest
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Preset:", _smallLabelStyle, GUILayout.Width(48));
                    DlssRenderPreset[] primaryPresets =
                    {
                        DlssRenderPreset.Default,
                        DlssRenderPreset.Latest,
                        DlssRenderPreset.PresetJ,
                        DlssRenderPreset.PresetK,
                        DlssRenderPreset.PresetL,
                        DlssRenderPreset.PresetM
                    };
                    for (int i = 0; i < primaryPresets.Length; i++)
                    {
                        DlssRenderPreset p = primaryPresets[i];
                        bool active = curPreset == p;
                        if (GUILayout.Button(DlssRenderPresetInfo.GetShortLabel(p), active ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(21)))
                        {
                            _supersampler.SetDlssPreset(p);
                            MarkSceneDirty();
                        }
                    }
                    GUILayout.EndHorizontal();

                    // Row 2: Legacy CNN (E, F) & SDK Reserved/Experimental (N, O) presets
                    GUILayout.BeginHorizontal();
                    GUILayout.Space(52);
                    DlssRenderPreset[] extraPresets =
                    {
                        DlssRenderPreset.PresetE,
                        DlssRenderPreset.PresetF,
                        DlssRenderPreset.PresetN,
                        DlssRenderPreset.PresetO
                    };
                    string[] extraLabels = { "E (CNN)", "F (CNN)", "N", "O" };
                    for (int i = 0; i < extraPresets.Length; i++)
                    {
                        DlssRenderPreset p = extraPresets[i];
                        bool active = curPreset == p;
                        if (GUILayout.Button(extraLabels[i], active ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                        {
                            _supersampler.SetDlssPreset(p);
                            MarkSceneDirty();
                        }
                    }
                    GUILayout.EndHorizontal();

                    GUILayout.Label($"  NGX: {_supersampler.NvidiaDlaaStatus}", _smallLabelStyle);
                    GUILayout.Label($"  Model: {DlssRenderPresetInfo.GetDescription(curPreset)} ({_supersampler.DlssPresetStatus})", _smallLabelStyle);
                }

                if (_supersampler.DlaaEnabled)
                {
                    float sharp = _supersampler.DlaaSharpness;
                    if (DrawSliderWithReset("DLAA Sharpen", ref sharp, 0f, 1f, 0.35f))
                    {
                        _supersampler.DlaaSharpness = sharp;
                        MarkSceneDirty();
                    }
                }

                // Planar Mirror Resolution & Glass Sheen (shown only when the current scene has an active mirror)
                if (PlanarMirrorRenderer.HasActiveMirror)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Mirror:", _smallLabelStyle, GUILayout.Width(48));
                    float[] mScales = { 1.0f, 1.5f, 2.0f };
                    string[] mLabels = { "1x Native", "1.5x", "2x Ultra" };
                    for (int i = 0; i < mScales.Length; i++)
                    {
                        bool active = Mathf.Abs(PlanarMirrorRenderer.GlobalMirrorScale - mScales[i]) < 0.08f;
                        if (GUILayout.Button(mLabels[i], active ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(22)))
                        {
                            PlanarMirrorRenderer.GlobalMirrorScale = mScales[i];
                            MarkSceneDirty();
                        }
                    }
                    bool nextMirrorSheen = GUILayout.Toggle(PlanarMirrorRenderer.GlobalMirrorGlassSheen, " Sheen", GUILayout.Width(64));
                    if (nextMirrorSheen != PlanarMirrorRenderer.GlobalMirrorGlassSheen)
                    {
                        PlanarMirrorRenderer.GlobalMirrorGlassSheen = nextMirrorSheen;
                        MarkSceneDirty();
                    }
                    GUILayout.EndHorizontal();
                }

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

                if (string.IsNullOrEmpty(_customResWText)) _customResWText = Screen.width.ToString();
                if (string.IsNullOrEmpty(_customResHText)) _customResHText = Screen.height.ToString();

                GUILayout.BeginHorizontal();
                GUILayout.Label("Size:", _smallLabelStyle, GUILayout.Width(54));
                if (GUILayout.Button("720p", (Screen.width == 1280 && Screen.height == 720) ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                    ApplyDisplayResolution(1280, 720);
                if (GUILayout.Button("1080p", (Screen.width == 1920 && Screen.height == 1080) ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                    ApplyDisplayResolution(1920, 1080);
                if (GUILayout.Button("1440p", (Screen.width == 2560 && Screen.height == 1440) ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                    ApplyDisplayResolution(2560, 1440);
                if (GUILayout.Button("4K", (Screen.width == 3840 && Screen.height == 2160) ? _resetBtnActiveStyle : _resetBtnStyle, GUILayout.Height(20)))
                    ApplyDisplayResolution(3840, 2160);
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.Label("Custom:", _smallLabelStyle, GUILayout.Width(54));
                _customResWText = GUILayout.TextField(_customResWText, GUILayout.Width(58));
                GUILayout.Label("×", _smallLabelStyle, GUILayout.Width(12));
                _customResHText = GUILayout.TextField(_customResHText, GUILayout.Width(58));
                if (GUILayout.Button("Swap", _resetBtnStyle, GUILayout.Width(44), GUILayout.Height(20)))
                {
                    string tmp = _customResWText;
                    _customResWText = _customResHText;
                    _customResHText = tmp;
                }
                if (GUILayout.Button("Apply", _resetBtnActiveStyle, GUILayout.Height(20)))
                {
                    if (int.TryParse(_customResWText.Trim(), out int cw) && int.TryParse(_customResHText.Trim(), out int ch))
                        ApplyDisplayResolution(cw, ch);
                    else
                        _statusText = "Invalid custom resolution. Enter numeric width and height (e.g. 1920 x 1080).";
                }
                GUILayout.EndHorizontal();
            }


                GUILayout.Space(8);
                DrawDebugLoggingSection();
            }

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

        private int _cachedDebugLogVersion = -1;
        private bool _cachedDebugLogShowSensitive;
        private bool _cachedDebugLogErrorsOnly;
        private string _cachedDebugHeaderText = string.Empty;
        private readonly List<(string text, Color color)> _cachedDebugLines = new List<(string, Color)>(400);

        private void RefreshDebugLogCacheIfNeeded()
        {
            int ver = AgaDebugLog.Version;
            if (ver == _cachedDebugLogVersion &&
                _showSensitiveInfo == _cachedDebugLogShowSensitive &&
                _debugLogErrorsOnly == _cachedDebugLogErrorsOnly)
                return;

            _cachedDebugLogVersion = ver;
            _cachedDebugLogShowSensitive = _showSensitiveInfo;
            _cachedDebugLogErrorsOnly = _debugLogErrorsOnly;
            _cachedDebugHeaderText = $"Debug Console ({AgaDebugLog.EntryCount} entries | {AgaDebugLog.ErrorCount} err | {AgaDebugLog.WarnCount} warn)";

            _cachedDebugLines.Clear();
            var snap = AgaDebugLog.GetSnapshot();
            Color errCol = new Color(1f, 0.45f, 0.45f, 1f);
            Color warnCol = new Color(1f, 0.85f, 0.40f, 1f);
            Color infoCol = new Color(0.86f, 0.90f, 0.96f, 1f);
            for (int i = snap.Length - 1; i >= 0; i--)
            {
                var e = snap[i];
                bool isErr = e.Type == LogType.Error || e.Type == LogType.Exception || e.Type == LogType.Assert;
                bool isWarn = e.Type == LogType.Warning;
                if (_debugLogErrorsOnly && !isErr && !isWarn)
                    continue;
                Color c = isErr ? errCol : isWarn ? warnCol : infoCol;
                _cachedDebugLines.Add(($"[{e.Timestamp}] [{e.Category}] {SanitizeSensitiveText(e.Message)}", c));
            }
        }

        private void DrawDebugLogPanel()
        {
            RefreshDebugLogCacheIfNeeded();

            GUILayout.BeginArea(_debugLogRect, _panelStyle);

            GUILayout.BeginHorizontal();
            GUILayout.Label(_cachedDebugHeaderText, _headerStyle, GUILayout.ExpandWidth(true));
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
                GUIUtility.systemCopyBuffer = SanitizeSensitiveText(AgaDebugLog.BuildFullText());
                _statusText = "Copied debug log to clipboard.";
            }
            if (GUILayout.Button("Clear", _resetBtnStyle, GUILayout.Width(48), GUILayout.Height(21)))
                AgaDebugLog.Clear();
            GUILayout.EndHorizontal();

            GUILayout.Label(_showSensitiveInfo ? ("File: " + AgaDebugLog.LogFilePath) : "File: <Debug Log Path (Hidden)>", _smallLabelStyle);

            _debugLogScroll = GUILayout.BeginScrollView(_debugLogScroll);
            Color prevColor = GUI.contentColor;
            for (int i = 0; i < _cachedDebugLines.Count; i++)
            {
                var line = _cachedDebugLines[i];
                GUI.contentColor = line.color;
                GUILayout.Label(line.text, _labelStyle);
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

            string currentLabel = $"[{ActiveSlot?.ShortLabel}] {player.ActiveStageLabel}{DescribeCurrentClipPack(player)}";
            GUILayout.Label(new GUIContent($"{currentLabel}  ({player.CurrentTime:F2}s / {player.Duration:F2}s)", currentLabel), _smallLabelStyle);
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

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("-1 frame", _btnStyle, GUILayout.Width(66))) player.StepSample(-1);
            if (GUILayout.Button("+1 frame", _btnStyle, GUILayout.Width(66))) player.StepSample(1);
            if (GUILayout.Button("In", _btnStyle, GUILayout.Width(40))) player.MarkPreview(true);
            if (GUILayout.Button("Out", _btnStyle, GUILayout.Width(40))) player.MarkPreview(false);
            if (GUILayout.Button("Clear", _resetBtnStyle, GUILayout.Width(52))) player.ClearPreview();
            GUILayout.Label(player.PreviewRange ? $"Repeat {player.PreviewStart:F3} – {player.PreviewEnd:F3}s" : "Pose only", _smallLabelStyle);
            GUILayout.EndHorizontal();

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
                case PartCategory.SpGear: return _assembler.CurrentSpGear?.partId;
                case PartCategory.Vernier: return _assembler.CurrentVernier?.partId;
                case PartCategory.Accessory: return _assembler.GetAccessorySlot(_activeAccessorySlot)?.partId;
                default: return null;
            }
        }

        private void GetTargetScreenshotSize(out int width, out int height)
        {
            int maxDim = Mathf.Min(SystemInfo.maxTextureSize, 8192);
            if (_hotsampleAspectIdx == 7) // Custom W x H
            {
                width = Mathf.Clamp(_customShotWidth, 128, maxDim);
                height = Mathf.Clamp(_customShotHeight, 128, maxDim);
                return;
            }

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

            if (_hotsampleAspectIdx > 0 && _hotsampleAspectIdx < HotsampleAspectRatios.Length)
            {
                float targetAspect = HotsampleAspectRatios[_hotsampleAspectIdx];
                if (targetAspect > 0.01f)
                {
                    if (targetAspect >= 1f)
                        height = Mathf.Max(64, Mathf.RoundToInt(width / targetAspect));
                    else
                        width = Mathf.Max(64, Mathf.RoundToInt(height * targetAspect));
                }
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

            IEnumerator work = asGlb
                ? ActressModelExporter.ExportActressGlbAsync(
                    characterRoot,
                    outputPath,
                    st => _statusText = st,
                    (success, result) => { ok = success; msg = result; })
                : ActressModelExporter.ExportActressObjAsync(
                    characterRoot,
                    outputPath,
                    st => _statusText = st,
                    (success, result) => { ok = success; msg = result; });

            // Step nested enumerators manually so any exception is caught and _isBusy is always cleared.
            var stack = new System.Collections.Generic.Stack<IEnumerator>();
            stack.Push(work);
            while (stack.Count > 0)
            {
                IEnumerator top = stack.Peek();
                bool moved;
                object current = null;
                try
                {
                    moved = top.MoveNext();
                    if (moved) current = top.Current;
                }
                catch (System.Exception ex)
                {
                    Debug.LogException(ex);
                    ok = false;
                    msg = $"Export failed: {ex.Message}";
                    break;
                }

                if (!moved) { stack.Pop(); continue; }
                if (current is IEnumerator nested) { stack.Push(nested); continue; }
                yield return current;
            }

            if (!ok && string.IsNullOrEmpty(msg))
                msg = "Export did not complete (actress may have been unloaded).";

            _statusText = ok
                ? $"Exported 3D model: {Path.GetFileName(msg)}"
                : msg;
            _isBusy = false;
        }

        private void OnApplicationQuit()
        {
            if (_autoSaveScene)
                SaveSceneNow();
        }

        private void OnDestroy()
        {
            ExitSolo();
            Time.timeScale = 1f;
            if (_overlayPixelTex != null) Destroy(_overlayPixelTex);
            _assetDownloader?.Dispose();
            if (_autoSaveScene)
                SaveSceneNow();
            ClearAllSlots();
            _stageLoader?.UnloadAll();
            SyncCameraSkyboxMode();
            _bundles?.Dispose();
        }
    }
}
