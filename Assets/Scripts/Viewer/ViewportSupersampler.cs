using System;
using System.IO;
using AgaViewer.Core;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR;
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
using UnityEngine.NVIDIA;
#endif

namespace AgaViewer.Viewer
{
    public enum DlaaMode
    {
        Off = 0,
        NvidiaNative = 1,
        ShaderTaa = 2
    }

    /// <summary>
    /// Provides live viewport supersampling (SSAA 1.0x - 4.0x with 4x4 multi-tap resolve + MSAA),
    /// true hardware NVIDIA Native DLAA (NGX Tensor Cores via UnityEngine.NVIDIA.GraphicsDevice on DX11/DX12/Vulkan),
    /// fallback Shader Temporal AA + RCAS sharpening, and crisp high-resolution offscreen PNG capture.
    /// </summary>
    public sealed class ViewportSupersampler : MonoBehaviour
    {
        private sealed class PresentBlit : MonoBehaviour
        {
            public RenderTexture Source;
            public float RenderScale = 1f;
            private Material _downsampleMat;

            private void OnRenderImage(RenderTexture src, RenderTexture dst)
            {
                if (Source == null)
                {
                    Graphics.Blit(src, dst);
                    return;
                }

                if (RenderScale > 1.05f)
                {
                    if (_downsampleMat == null)
                    {
                        Shader sh = Shader.Find("AgaViewer/SupersampleDownsample");
                        if (sh != null)
                            _downsampleMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
                    }
                    if (_downsampleMat != null)
                    {
                        _downsampleMat.SetFloat("_Scale", RenderScale);
                        Graphics.Blit(Source, dst, _downsampleMat);
                        return;
                    }
                }

                Graphics.Blit(Source, dst);
            }

            private void OnDestroy()
            {
                if (_downsampleMat != null)
                {
                    Destroy(_downsampleMat);
                    _downsampleMat = null;
                }
            }
        }

        /// <summary>
        /// Attached to the Main Camera to provide real hardware NVIDIA Native DLAA (NGX)
        /// with automatic fallback to Shader Temporal Anti-Aliasing + RCAS Sharpening.
        /// </summary>
        private sealed class DlaaTemporalEffect : MonoBehaviour
        {
            // 16-sample Halton(2, 3) sequence (NVIDIA DLAA official recommendation for 1:1 native AA)
            private static readonly Vector2[] Halton16 =
            {
                new Vector2(0.500000f, 0.333333f),
                new Vector2(0.250000f, 0.666667f),
                new Vector2(0.750000f, 0.111111f),
                new Vector2(0.125000f, 0.444444f),
                new Vector2(0.625000f, 0.777778f),
                new Vector2(0.375000f, 0.222222f),
                new Vector2(0.875000f, 0.555556f),
                new Vector2(0.062500f, 0.888889f),
                new Vector2(0.562500f, 0.037037f),
                new Vector2(0.312500f, 0.370370f),
                new Vector2(0.812500f, 0.703704f),
                new Vector2(0.187500f, 0.148148f),
                new Vector2(0.687500f, 0.481481f),
                new Vector2(0.437500f, 0.814815f),
                new Vector2(0.937500f, 0.259259f),
                new Vector2(0.031250f, 0.592593f)
            };

            public DlaaMode Mode = DlaaMode.Off;
            public float Sharpness = 0.35f;
            public bool SuppressForCapture;

            public bool IsNvidiaSupported { get; private set; }
            public bool IsNvidiaRunning { get; private set; }
            public string NvidiaStatus { get; private set; } = "Not probed";
            public DlssRenderPreset RenderPreset { get; private set; } = DlssRenderPreset.PresetK;
            public string PresetStatus { get; private set; } = "Preset K";

            private Camera _cam;
            private Material _mat;
            private RenderTexture _historyA;
            private RenderTexture _historyB;
            private bool _hasHistory;
            private int _frameIndex;
            private Matrix4x4 _prevVP;
            private Matrix4x4 _currVP;
            private Vector2 _jitterUv;
            private Vector2 _jitterPx;
            private bool _wasXrEnabled;

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            private bool _nvProbed;
            private UnityEngine.NVIDIA.GraphicsDevice _nvDevice;
            private DLSSContext _nvContext;
            private CommandBuffer _nvCmd;
            private RenderTexture _nvInputColor;
            private RenderTexture _nvOutputColor;
            private RenderTexture _nvDepth;
            private RenderTexture _nvMotion;
            private int _nvW;
            private int _nvH;
            private bool _nvVerifiedOnce;
            private bool _nvFallbackTriggered;
            private bool _nvPresetApplied;
#endif

            private void Awake()
            {
                _cam = GetComponent<Camera>();
                ProbeNvidiaDevice();
            }

            public void ProbeNvidiaDevice()
            {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
                if (_nvProbed) return;
                _nvProbed = true;
                IsNvidiaSupported = false;
                try
                {
                    var api = SystemInfo.graphicsDeviceType;
                    if (api != GraphicsDeviceType.Direct3D11 &&
                        api != GraphicsDeviceType.Direct3D12 &&
                        api != GraphicsDeviceType.Vulkan)
                    {
                        NvidiaStatus = $"Unsupported API ({api})";
                        return;
                    }

                    if (!NVUnityPlugin.IsLoaded())
                    {
                        bool loaded = NVUnityPlugin.Load();
                        AgaDebugLog.Info("DLAA", $"NVUnityPlugin.Load() => {loaded} (API={api}, GPU={SystemInfo.graphicsDeviceName})");
                    }

                    if (!NVUnityPlugin.IsLoaded())
                    {
                        NvidiaStatus = "NVUnityPlugin not loaded";
                        return;
                    }

                    string appDir = Path.GetDirectoryName(Application.dataPath);
                    _nvDevice = UnityEngine.NVIDIA.GraphicsDevice.device
                        ?? UnityEngine.NVIDIA.GraphicsDevice.CreateGraphicsDevice("AgaViewerDLAA", appDir)
                        ?? UnityEngine.NVIDIA.GraphicsDevice.CreateGraphicsDevice();

                    if (_nvDevice == null)
                    {
                        NvidiaStatus = "No RTX / NGX device";
                        AgaDebugLog.Info("DLAA", "NVIDIA GraphicsDevice unavailable (non-RTX GPU or missing nvngx_dlss.dll).");
                        return;
                    }

                    if (!_nvDevice.IsFeatureAvailable(GraphicsDeviceFeature.DLSS))
                    {
                        NvidiaStatus = "DLSS/DLAA unsupported on GPU";
                        AgaDebugLog.Info("DLAA", $"NVIDIA GPU detected ({SystemInfo.graphicsDeviceName}) but NGX DLSS/DLAA feature is unavailable.");
                        return;
                    }

                    IsNvidiaSupported = true;
                    NvidiaStatus = "RTX Native Ready";
                    AgaDebugLog.Info("DLAA", $"NVIDIA Native DLAA READY on {SystemInfo.graphicsDeviceName} ({api}, plugin v{UnityEngine.NVIDIA.GraphicsDevice.version}).");
                }
                catch (Exception ex)
                {
                    IsNvidiaSupported = false;
                    NvidiaStatus = "NGX init error";
                    AgaDebugLog.Warn("DLAA", $"NVIDIA NGX probe exception: {ex.Message}");
                }
#else
                IsNvidiaSupported = false;
                NvidiaStatus = "Windows only";
#endif
            }

            public void ResetHistory()
            {
                _hasHistory = false;
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
                _nvFallbackTriggered = false;
#endif
            }

            public void SetRenderPreset(DlssRenderPreset preset)
            {
                bool changed = RenderPreset != preset;
                RenderPreset = preset;

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
                if (NvidiaDlssPresetBridge.ApplyPreset(preset, out string drsDetail))
                {
                    _nvPresetApplied = true;
                    PresetStatus = drsDetail;
                    AgaDebugLog.Info("DLAA", $"DLSS/DLAA preset set to {DlssRenderPresetInfo.GetDescription(preset)} ({drsDetail}).");
                }
                else
                {
                    _nvPresetApplied = true;
                    PresetStatus = drsDetail;
                    AgaDebugLog.Warn("DLAA", $"DLSS/DLAA preset {DlssRenderPresetInfo.GetShortLabel(preset)} could not update DRS ({drsDetail}).");
                }

                // Recreate NGX DLSSContext on next frame so nvngx_dlss.dll reloads the selected preset live
                if (changed || _nvContext != null)
                {
                    ReleaseNvidiaResources();
                    ResetHistory();
                }
#else
                PresetStatus = "Windows only";
#endif
            }

            private void OnPreCull()
            {
                if (_cam == null) return;
                if (XRSettings.enabled)
                {
                    _wasXrEnabled = true;
                    _jitterUv = Vector2.zero;
                    _jitterPx = Vector2.zero;
                    IsNvidiaRunning = false;
                    return;
                }
                if (_wasXrEnabled)
                {
                    _wasXrEnabled = false;
                    _cam.ResetWorldToCameraMatrix();
                    _cam.ResetStereoViewMatrices();
                    _cam.ResetStereoProjectionMatrices();
                    _cam.ResetAspect();
                    _cam.ResetProjectionMatrix();
                    ResetHistory();
                }
                _cam.ResetProjectionMatrix();

                if (Mode == DlaaMode.Off || SuppressForCapture)
                {
                    _cam.nonJitteredProjectionMatrix = _cam.projectionMatrix;
                    _jitterUv = Vector2.zero;
                    _jitterPx = Vector2.zero;
                    IsNvidiaRunning = false;
                    return;
                }

                _cam.depthTextureMode |= DepthTextureMode.Depth | DepthTextureMode.MotionVectors;

                int w = _cam.pixelWidth > 0 ? _cam.pixelWidth : Screen.width;
                int h = _cam.pixelHeight > 0 ? _cam.pixelHeight : Screen.height;
                Vector2 halton = Halton16[_frameIndex % Halton16.Length];
                _frameIndex++;

                // Jitter in [-0.5, +0.5] pixel range:
                // In Unity's right-handed clip space (w = -z_view), x_ndc = ... - m02 and y_ndc = ... - m12.
                // Setting m02 -= 2*jx/w and m12 += 2*jy/h shifts rendered pixels by (+jx, +jy) in D3D/Vulkan
                // screen coordinates (X right, Y down), matching NGX jitterOffset = (-jx, -jy) with 0 blur!
                float jx = halton.x - 0.5f;
                float jy = halton.y - 0.5f;
                _jitterPx = new Vector2(jx, jy);
                _jitterUv = new Vector2(jx / Mathf.Max(1, w), -jy / Mathf.Max(1, h));

                // CRITICAL: Assign nonJitteredProjectionMatrix BEFORE jittering projectionMatrix so
                // Unity's Built-in _CameraMotionVectorsTexture (used by SkinnedMeshRenderer models) computes
                // unjittered motion vectors matching DLSSFeatureFlags.MVJittered = false!
                // Without this, DLSS 4 Transformer presets (J/K/L/M) shake the character model every frame.
                Matrix4x4 proj = _cam.projectionMatrix;
                _cam.nonJitteredProjectionMatrix = proj;
                _cam.useJitteredProjectionMatrixForTransparentRendering = true;
                _currVP = GL.GetGPUProjectionMatrix(proj, true) * _cam.worldToCameraMatrix;

                proj.m02 -= (jx * 2f) / Mathf.Max(1, w);
                proj.m12 += (jy * 2f) / Mathf.Max(1, h);
                _cam.projectionMatrix = proj;
            }

            private void OnPostRender()
            {
                if (_cam != null && Mode != DlaaMode.Off)
                    _cam.ResetProjectionMatrix();
            }

            private void EnsureHistoryRTs(int w, int h)
            {
                if (_historyA != null && _historyA.width == w && _historyA.height == h)
                    return;

                ReleaseHistory();
                _historyA = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32)
                {
                    name = "AgaDlaaHistoryA",
                    filterMode = FilterMode.Bilinear,
                    hideFlags = HideFlags.HideAndDontSave
                };
                _historyA.Create();

                _historyB = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32)
                {
                    name = "AgaDlaaHistoryB",
                    filterMode = FilterMode.Bilinear,
                    hideFlags = HideFlags.HideAndDontSave
                };
                _historyB.Create();
                _hasHistory = false;
            }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            private bool EnsureNvidiaResources(int w, int h)
            {
                if (!IsNvidiaSupported || _nvDevice == null || _nvFallbackTriggered)
                    return false;

                if (_nvContext != null && _nvW == w && _nvH == h &&
                    _nvInputColor != null && _nvOutputColor != null && _nvDepth != null && _nvMotion != null)
                {
                    return true;
                }

                ReleaseNvidiaResources();

                try
                {
                    // Ensure the active default/selected DLSS render preset (Preset K by default)
                    // is applied to NVIDIA DRS before CreateFeature initializes nvngx_dlss.dll.
                    if (!_nvPresetApplied)
                    {
                        _nvPresetApplied = true;
                        if (NvidiaDlssPresetBridge.ApplyPreset(RenderPreset, out string drsDetail))
                            PresetStatus = drsDetail;
                        else if (!string.IsNullOrEmpty(drsDetail))
                            PresetStatus = drsDetail;
                    }

                    _nvCmd = new CommandBuffer { name = "AgaViewer_NVIDIA_DLAA" };

                    _nvInputColor = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf)
                    {
                        name = "AgaNvDlaaInput",
                        filterMode = FilterMode.Bilinear,
                        antiAliasing = 1,
                        hideFlags = HideFlags.HideAndDontSave
                    };
                    _nvInputColor.Create();

                    _nvOutputColor = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf)
                    {
                        name = "AgaNvDlaaOutput",
                        filterMode = FilterMode.Bilinear,
                        antiAliasing = 1,
                        enableRandomWrite = true, // Required UAV target for NGX DLSS/DLAA compute shader
                        hideFlags = HideFlags.HideAndDontSave
                    };
                    _nvOutputColor.Create();

                    _nvDepth = new RenderTexture(w, h, 0, RenderTextureFormat.RFloat)
                    {
                        name = "AgaNvDlaaDepth",
                        filterMode = FilterMode.Point,
                        antiAliasing = 1,
                        hideFlags = HideFlags.HideAndDontSave
                    };
                    _nvDepth.Create();

                    _nvMotion = new RenderTexture(w, h, 0, RenderTextureFormat.RGHalf)
                    {
                        name = "AgaNvDlaaMotion",
                        filterMode = FilterMode.Point,
                        antiAliasing = 1,
                        hideFlags = HideFlags.HideAndDontSave
                    };
                    _nvMotion.Create();

                    var initData = new DLSSCommandInitializationData();
                    initData.inputRTWidth = (uint)w;
                    initData.inputRTHeight = (uint)h;
                    initData.outputRTWidth = (uint)w;
                    initData.outputRTHeight = (uint)h;
                    initData.SetFlag(DLSSFeatureFlags.IsHDR, false);
                    initData.SetFlag(DLSSFeatureFlags.DepthInverted, SystemInfo.usesReversedZBuffer);
                    initData.SetFlag(DLSSFeatureFlags.MVLowRes, true);
                    initData.SetFlag(DLSSFeatureFlags.MVJittered, false);
                    // DLSS 3.7+ / 310.x deprecates NGX built-in sharpening; apply RCAS Pass 1 instead so
                    // CreateFeature works cleanly on DLSS 310.9.16 AND the DLAA Sharpen slider stays responsive!
                    initData.SetFlag(DLSSFeatureFlags.DoSharpening, false);

                    // Unity 2022.3's NVUnityPlugin.dll validates DLSSQuality against 0..3;
                    // passing MaximumQuality with 1:1 native inputRT == outputRT runs NVIDIA NGX DLAA
                    // at full native resolution on Tensor Cores without triggering GPU-side feature rejection!
                    initData.quality = DLSSQuality.MaximumQuality;
                    _nvCmd.Clear();
                    _nvContext = _nvDevice.CreateFeature(_nvCmd, in initData);

                    if (_nvContext == null)
                    {
                        ReleaseNvidiaResources();
                        _nvFallbackTriggered = true;
                        NvidiaStatus = "Feature creation failed";
                        AgaDebugLog.Warn("DLAA", $"NVIDIA NGX CreateFeature returned null for {w}x{h}; falling back to Shader TAA.");
                        return false;
                    }

                    Graphics.ExecuteCommandBuffer(_nvCmd);
                    _nvW = w;
                    _nvH = h;
                    _hasHistory = false;
                    _nvVerifiedOnce = false;
                    string presetTag = RenderPreset == DlssRenderPreset.Default
                        ? "Default"
                        : $"Preset {DlssRenderPresetInfo.GetShortLabel(RenderPreset)}";
                    NvidiaStatus = $"RTX Active ({w}×{h}) · {presetTag}";
                    AgaDebugLog.Info("DLAA", $"NVIDIA Native DLAA context created at {w}x{h} (quality={initData.quality}, preset={DlssRenderPresetInfo.GetDescription(RenderPreset)}).");
                    return true;
                }
                catch (Exception ex)
                {
                    ReleaseNvidiaResources();
                    _nvFallbackTriggered = true;
                    NvidiaStatus = "Runtime fallback";
                    AgaDebugLog.Warn("DLAA", $"NVIDIA Native DLAA setup failed: {ex.Message}; using Shader TAA fallback.");
                    return false;
                }
            }

            private bool TryExecuteNvidiaDlaa(RenderTexture src, RenderTexture dst)
            {
                if (!EnsureNvidiaResources(src.width, src.height))
                    return false;

                try
                {
                    // 1. Copy single-sample color, hardware depth, and combined pixel-space motion vectors
                    Graphics.Blit(src, _nvInputColor);
                    Graphics.Blit(src, _nvDepth, _mat, 2);

                    _mat.SetFloat("_ResetHistory", _hasHistory ? 0f : 1f);
                    _mat.SetMatrix("_InvCurrVP", _currVP.inverse);
                    _mat.SetMatrix("_PrevVP", _hasHistory ? _prevVP : _currVP);
                    Graphics.Blit(src, _nvMotion, _mat, 3);

                    // 2. Populate NGX per-frame execution data & texture table
                    _nvContext.executeData.jitterOffsetX = -_jitterPx.x;
                    _nvContext.executeData.jitterOffsetY = -_jitterPx.y;
                    _nvContext.executeData.mvScaleX = 1.0f;
                    _nvContext.executeData.mvScaleY = 1.0f;
                    _nvContext.executeData.subrectOffsetX = 0;
                    _nvContext.executeData.subrectOffsetY = 0;
                    _nvContext.executeData.subrectWidth = (uint)src.width;
                    _nvContext.executeData.subrectHeight = (uint)src.height;
                    _nvContext.executeData.preExposure = 1.0f;
                    _nvContext.executeData.sharpness = 0.0f;
                    _nvContext.executeData.invertXAxis = 0;
                    _nvContext.executeData.invertYAxis = 0;
                    _nvContext.executeData.reset = _hasHistory ? 0 : 1;

                    var texTable = new DLSSTextureTable
                    {
                        colorInput = _nvInputColor,
                        colorOutput = _nvOutputColor,
                        depth = _nvDepth,
                        motionVectors = _nvMotion
                    };

                    _nvCmd.Clear();
                    _nvDevice.ExecuteDLSS(_nvCmd, _nvContext, in texTable);
                    Graphics.ExecuteCommandBuffer(_nvCmd);

                    // Verify on second frame that NGX reports a valid feature execution
                    if (!_nvVerifiedOnce && _hasHistory)
                    {
                        _nvVerifiedOnce = true;
                        var dbg = _nvDevice.CreateDebugView();
                        if (dbg != null)
                        {
                            _nvDevice.UpdateDebugView(dbg);
                            bool anyValid = false;
                            if (dbg.dlssFeatureInfos != null)
                            {
                                foreach (var info in dbg.dlssFeatureInfos)
                                {
                                    if (info.validFeature) { anyValid = true; break; }
                                }
                            }
                            uint ngxVer = dbg.ngxVersion;
                            _nvDevice.DeleteDebugView(dbg);
                            if (!anyValid)
                            {
                                AgaDebugLog.Warn("DLAA", "NVIDIA NGX reported invalid DLSS feature execution; falling back to Shader TAA.");
                                ReleaseNvidiaResources();
                                _nvFallbackTriggered = true;
                                NvidiaStatus = "Fallback (NGX invalid)";
                                return false;
                            }
                            string dllVer = ReadBundledDlssFileVersion();
                            string presetTag = RenderPreset == DlssRenderPreset.Default
                                ? "Default"
                                : (RenderPreset == DlssRenderPreset.Latest ? "Latest" : $"Preset {DlssRenderPresetInfo.GetShortLabel(RenderPreset)}");
                            NvidiaStatus = !string.IsNullOrEmpty(dllVer)
                                ? $"RTX Native (DLSS {dllVer}) · {presetTag}"
                                : $"RTX Native (NGX {ngxVer}) · {presetTag}";
                            AgaDebugLog.Info("DLAA", $"NVIDIA Native DLAA verified active ({NvidiaStatus}, {src.width}x{src.height}).");
                        }
                    }

                    // Apply optional RCAS detail sharpening cleanly after NGX DLAA resolve
                    if (Sharpness > 0.001f && _mat != null)
                    {
                        _mat.SetFloat("_Sharpness", Mathf.Clamp01(Sharpness));
                        Graphics.Blit(_nvOutputColor, dst, _mat, 1);
                    }
                    else
                    {
                        Graphics.Blit(_nvOutputColor, dst);
                    }
                    _prevVP = _currVP;
                    _hasHistory = true;
                    IsNvidiaRunning = true;
                    return true;
                }
                catch (Exception ex)
                {
                    AgaDebugLog.Warn("DLAA", $"NVIDIA Native DLAA execution error: {ex.Message}; falling back to Shader TAA.");
                    ReleaseNvidiaResources();
                    _nvFallbackTriggered = true;
                    NvidiaStatus = "Fallback (Error)";
                    IsNvidiaRunning = false;
                    return false;
                }
            }

            private static string ReadBundledDlssFileVersion()
            {
                try
                {
                    string appDir = Path.GetDirectoryName(Application.dataPath);
                    string dllPath = Path.Combine(appDir ?? string.Empty, "nvngx_dlss.dll");
                    if (File.Exists(dllPath))
                    {
                        var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(dllPath);
                        if (!string.IsNullOrEmpty(vi.FileVersion))
                            return vi.FileVersion.Replace(',', '.').Replace(" ", string.Empty);
                    }
                }
                catch { }
                return string.Empty;
            }

            private void ReleaseNvidiaResources()
            {
                IsNvidiaRunning = false;
                if (_nvContext != null && _nvDevice != null)
                {
                    try
                    {
                        if (_nvCmd == null) _nvCmd = new CommandBuffer { name = "AgaViewer_NVIDIA_DLAA_Cleanup" };
                        _nvCmd.Clear();
                        _nvDevice.DestroyFeature(_nvCmd, _nvContext);
                        Graphics.ExecuteCommandBuffer(_nvCmd);
                    }
                    catch { }
                    _nvContext = null;
                }
                if (_nvCmd != null) { _nvCmd.Release(); _nvCmd = null; }
                if (_nvInputColor != null) { _nvInputColor.Release(); Destroy(_nvInputColor); _nvInputColor = null; }
                if (_nvOutputColor != null) { _nvOutputColor.Release(); Destroy(_nvOutputColor); _nvOutputColor = null; }
                if (_nvDepth != null) { _nvDepth.Release(); Destroy(_nvDepth); _nvDepth = null; }
                if (_nvMotion != null) { _nvMotion.Release(); Destroy(_nvMotion); _nvMotion = null; }
                _nvW = 0;
                _nvH = 0;
            }
#endif

            private void OnRenderImage(RenderTexture src, RenderTexture dst)
            {
                if (Mode == DlaaMode.Off || SuppressForCapture || XRSettings.enabled)
                {
                    IsNvidiaRunning = false;
                    Graphics.Blit(src, dst);
                    return;
                }

                if (_mat == null)
                {
                    Shader sh = Shader.Find("AgaViewer/DlaaTemporalAA");
                    if (sh != null)
                        _mat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
                }

                if (_mat == null)
                {
                    IsNvidiaRunning = false;
                    Graphics.Blit(src, dst);
                    return;
                }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
                if (Mode == DlaaMode.NvidiaNative && IsNvidiaSupported && !_nvFallbackTriggered)
                {
                    if (TryExecuteNvidiaDlaa(src, dst))
                        return;
                }
                else
                {
                    IsNvidiaRunning = false;
                }
#endif

                EnsureHistoryRTs(src.width, src.height);

                _mat.SetTexture("_HistoryTex", _historyA);
                _mat.SetVector("_Jitter", new Vector4(_jitterUv.x, _jitterUv.y, 0f, 0f));
                _mat.SetFloat("_Feedback", 0.86f);
                _mat.SetFloat("_Sharpness", Mathf.Clamp01(Sharpness));
                _mat.SetFloat("_ResetHistory", _hasHistory ? 0f : 1f);
                _mat.SetMatrix("_InvCurrVP", _currVP.inverse);
                _mat.SetMatrix("_PrevVP", _hasHistory ? _prevVP : _currVP);

                // Pass 0: Temporal resolve into _historyB
                Graphics.Blit(src, _historyB, _mat, 0);
                // Pass 1: RCAS detail sharpening to output
                Graphics.Blit(_historyB, dst, _mat, 1);

                // Swap ping-pong history buffers
                var tmp = _historyA;
                _historyA = _historyB;
                _historyB = tmp;
                _prevVP = _currVP;
                _hasHistory = true;
            }

            private void ReleaseHistory()
            {
                if (_historyA != null) { _historyA.Release(); Destroy(_historyA); _historyA = null; }
                if (_historyB != null) { _historyB.Release(); Destroy(_historyB); _historyB = null; }
                _hasHistory = false;
            }

            private void OnDestroy()
            {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
                ReleaseNvidiaResources();
#endif
                ReleaseHistory();
                if (_mat != null) { Destroy(_mat); _mat = null; }
            }
        }

        private Camera _mainCam;
        private Camera _presentCam;
        private PresentBlit _presentBlit;
        private DlaaTemporalEffect _dlaa;
        private RenderTexture _ssRT;

        private float _renderScale = 1.0f;
        private int _msaaLevel = 0;
        private int _rtW;
        private int _rtH;
        private int _rtMsaa;

        public float RenderScale => _renderScale;
        public int MsaaLevel => _msaaLevel;
        public int ActiveRenderWidth => XRSettings.enabled && XRSettings.eyeTextureWidth > 0
            ? XRSettings.eyeTextureWidth
            : (_ssRT != null ? _ssRT.width : Screen.width);
        public int ActiveRenderHeight => XRSettings.enabled && XRSettings.eyeTextureHeight > 0
            ? XRSettings.eyeTextureHeight
            : (_ssRT != null ? _ssRT.height : Screen.height);

        public DlaaMode CurrentDlaaMode => _dlaa != null ? _dlaa.Mode : DlaaMode.Off;
        public bool IsNvidiaDlaaSupported => _dlaa != null && _dlaa.IsNvidiaSupported;
        public bool IsNvidiaDlaaRunning => _dlaa != null && _dlaa.IsNvidiaRunning;
        public string NvidiaDlaaStatus => _dlaa != null ? _dlaa.NvidiaStatus : "Unavailable";
        public DlssRenderPreset CurrentDlssPreset => _dlaa != null ? _dlaa.RenderPreset : DlssRenderPreset.PresetK;
        public string DlssPresetStatus => _dlaa != null ? _dlaa.PresetStatus : "Preset K";

        public void SetDlssPreset(DlssRenderPreset preset)
        {
            if (_dlaa == null) return;
            _dlaa.SetRenderPreset(preset);
        }

        public void SetDlaaMode(DlaaMode mode)
        {
            if (_dlaa == null) return;
            if (_dlaa.Mode != mode)
                _dlaa.ResetHistory();
            _dlaa.Mode = mode;

            // Disable MSAA while DLAA is active to prevent double-AA softening & ensure clean depth/motion resolve;
            // restore user's MSAA level automatically when DLAA is turned Off.
            bool dlaaActive = mode != DlaaMode.Off;
            QualitySettings.antiAliasing = dlaaActive ? 0 : _msaaLevel;
            if (_mainCam != null)
                _mainCam.allowMSAA = !dlaaActive && _msaaLevel > 0;
            SyncRenderTarget();
        }

        public bool DlaaEnabled
        {
            get => _dlaa != null && _dlaa.Mode != DlaaMode.Off;
            set
            {
                if (_dlaa != null)
                    SetDlaaMode(value ? (_dlaa.IsNvidiaSupported ? DlaaMode.NvidiaNative : DlaaMode.ShaderTaa) : DlaaMode.Off);
            }
        }

        public float DlaaSharpness
        {
            get => _dlaa != null ? _dlaa.Sharpness : 0.35f;
            set
            {
                if (_dlaa != null)
                    _dlaa.Sharpness = Mathf.Clamp01(value);
            }
        }

        public void Init(Camera mainCamera)
        {
            _mainCam = mainCamera;
            QualitySettings.antiAliasing = _msaaLevel;
            if (_mainCam != null)
            {
                _mainCam.allowMSAA = _msaaLevel > 0;
                _dlaa = _mainCam.GetComponent<DlaaTemporalEffect>();
                if (_dlaa == null)
                    _dlaa = _mainCam.gameObject.AddComponent<DlaaTemporalEffect>();
                _dlaa.Mode = DlaaMode.Off;
            }
            EnsurePresentCamera();
            SyncRenderTarget();
        }

        public void SetRenderScale(float scale)
        {
            _renderScale = Mathf.Clamp(scale, 1.0f, 4.0f);
            _dlaa?.ResetHistory();
            SyncRenderTarget();
        }

        public void ForceRefreshRenderTarget()
        {
            _dlaa?.ResetHistory();
            ReleaseRT();
            SyncRenderTarget();
        }

        public void SetMsaaLevel(int samples)
        {
            if (samples != 0 && samples != 2 && samples != 4 && samples != 8)
                samples = 0;
            _msaaLevel = samples;
            bool dlaaActive = DlaaEnabled;
            QualitySettings.antiAliasing = dlaaActive ? 0 : _msaaLevel;
            if (_mainCam != null)
                _mainCam.allowMSAA = !dlaaActive && _msaaLevel > 0;
            SyncRenderTarget();
        }

        private void EnsurePresentCamera()
        {
            if (_presentCam != null) return;
            var go = new GameObject("AgaViewportPresentCamera");
            go.transform.SetParent(transform, false);
            _presentCam = go.AddComponent<Camera>();
            _presentCam.clearFlags = CameraClearFlags.Nothing;
            _presentCam.cullingMask = 0;
            _presentCam.depth = 100f;
            _presentCam.allowHDR = false;
            _presentCam.allowMSAA = false;
            _presentCam.useOcclusionCulling = false;
            _presentCam.stereoTargetEye = StereoTargetEyeMask.None;
            _presentCam.enabled = false;
            _presentBlit = go.AddComponent<PresentBlit>();
        }

        private void LateUpdate()
        {
            if (_mainCam == null) return;
            SyncRenderTarget();
        }

        private void SyncRenderTarget()
        {
            if (_mainCam == null) return;

            if (_renderScale <= 1.001f || XRSettings.enabled)
            {
                if (_mainCam.targetTexture == _ssRT)
                    _mainCam.targetTexture = null;
                if (_presentCam != null)
                    _presentCam.enabled = false;
                if (_presentBlit != null)
                {
                    _presentBlit.Source = null;
                    _presentBlit.RenderScale = 1f;
                }
                ReleaseRT();
                return;
            }

            int maxDim = Mathf.Min(SystemInfo.maxTextureSize, 8192);
            int targetW = Mathf.Clamp(Mathf.RoundToInt(Screen.width * _renderScale), 64, maxDim);
            int targetH = Mathf.Clamp(Mathf.RoundToInt(Screen.height * _renderScale), 64, maxDim);

            // Preserve exact window aspect ratio when clamped to maxDim (e.g. 4x SSAA on 1440p/4K)
            if (targetW == maxDim || targetH == maxDim)
            {
                float aspect = (float)Screen.width / Mathf.Max(1, Screen.height);
                if (aspect >= 1f)
                {
                    targetW = maxDim;
                    targetH = Mathf.Clamp(Mathf.RoundToInt(maxDim / aspect), 64, maxDim);
                }
                else
                {
                    targetH = maxDim;
                    targetW = Mathf.Clamp(Mathf.RoundToInt(maxDim * aspect), 64, maxDim);
                }
            }

            // Cap RT MSAA automatically at >1440p / >4K so 3x/4x SSAA never OOMs DX11 VRAM
            int targetMsaa = Mathf.Max(1, _msaaLevel);
            long pixels = (long)targetW * targetH;
            if (pixels > 3840L * 2160L)
                targetMsaa = 1;
            else if (pixels > 2560L * 1440L)
                targetMsaa = Mathf.Min(targetMsaa, 2);

            if (_ssRT == null || _rtW != targetW || _rtH != targetH || _rtMsaa != targetMsaa)
            {
                ReleaseRT();
                _ssRT = new RenderTexture(targetW, targetH, 24, RenderTextureFormat.ARGB32)
                {
                    name = "AgaViewerSupersampleRT",
                    antiAliasing = targetMsaa,
                    filterMode = FilterMode.Bilinear,
                    useMipMap = false,
                    autoGenerateMips = false
                };
                _ssRT.Create();
                _rtW = targetW;
                _rtH = targetH;
                _rtMsaa = targetMsaa;
                _dlaa?.ResetHistory();
            }

            _mainCam.targetTexture = _ssRT;
            EnsurePresentCamera();
            _presentBlit.Source = _ssRT;
            _presentBlit.RenderScale = (float)targetW / Mathf.Max(1, Screen.width);
            _presentCam.enabled = true;
        }

        /// <summary>
        /// Renders the 3D scene directly to a crisp high-resolution offscreen RenderTexture (with PhotoPostFx
        /// and MSAA, without IMGUI or subpixel jitter) and saves it as a lossless PNG file.
        /// </summary>
        public bool CaptureHighResPng(string outputPath, int targetWidth, int targetHeight, out int actualW, out int actualH, out string error)
        {
            actualW = 0;
            actualH = 0;
            error = null;

            if (_mainCam == null)
            {
                error = "Main Camera is unavailable.";
                return false;
            }

            int maxDim = Mathf.Min(SystemInfo.maxTextureSize, 8192);
            actualW = Mathf.Clamp(targetWidth, 64, maxDim);
            actualH = Mathf.Clamp(targetHeight, 64, maxDim);

            RenderTexture prevCamRT = _mainCam.targetTexture;
            RenderTexture prevActive = RenderTexture.active;
            RenderTexture shotRT = null;
            Texture2D tex = null;

            if (_dlaa != null) _dlaa.SuppressForCapture = true;

            try
            {
                int aa = Mathf.Clamp(Mathf.Max(4, _msaaLevel), 1, 8);
                if ((long)actualW * actualH > 3840L * 2160L)
                    aa = 1;
                shotRT = new RenderTexture(actualW, actualH, 24, RenderTextureFormat.ARGB32)
                {
                    name = "AgaViewerHighResShotRT",
                    antiAliasing = aa,
                    filterMode = FilterMode.Bilinear
                };
                shotRT.Create();

                _mainCam.targetTexture = shotRT;
                _mainCam.Render();

                RenderTexture.active = shotRT;
                tex = new Texture2D(actualW, actualH, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, actualW, actualH), 0, 0, false);
                tex.Apply(false, false);

                byte[] pngBytes = tex.EncodeToPNG();
                string dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllBytes(outputPath, pngBytes);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (_dlaa != null) _dlaa.SuppressForCapture = false;
                _mainCam.targetTexture = prevCamRT;
                RenderTexture.active = prevActive;
                if (tex != null) Destroy(tex);
                if (shotRT != null)
                {
                    shotRT.Release();
                    Destroy(shotRT);
                }
            }
        }

        private void ReleaseRT()
        {
            if (_ssRT != null)
            {
                if (_mainCam != null && _mainCam.targetTexture == _ssRT)
                    _mainCam.targetTexture = null;
                _ssRT.Release();
                Destroy(_ssRT);
                _ssRT = null;
            }
            _rtW = 0;
            _rtH = 0;
            _rtMsaa = 0;
        }

        private void OnDestroy()
        {
            ReleaseRT();
            if (_presentCam != null)
                Destroy(_presentCam.gameObject);
        }
    }
}
