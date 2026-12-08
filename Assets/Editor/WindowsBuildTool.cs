using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Rendering;

namespace AgaViewer.Editor
{
    /// <summary>
    /// Builds AgaViewer as a Windows x64 Standalone executable into Build/Windows/AgaViewer.exe.
    /// Menu: AgaViewer -> Build Windows (x64)
    /// Batchmode: -executeMethod AgaViewer.Editor.WindowsBuildTool.BuildWindowsBatch
    /// </summary>
    public static class WindowsBuildTool
    {
        private const string WindowsOutputExe = "Build/Windows/AgaViewer.exe";
        private static readonly string[] BuildScenes = { "Assets/Scenes/MainViewer.unity" };

        [MenuItem("AgaViewer/Build Windows (x64)")]
        public static void BuildWindowsMenu()
        {
            BuildWindowsInternal(exitOnComplete: false);
        }

        public static void BuildWindowsBatch()
        {
            BuildWindowsInternal(exitOnComplete: true);
        }

        private static void BuildWindowsInternal(bool exitOnComplete)
        {
            if (!BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.Standalone, BuildTarget.StandaloneWindows64))
            {
                Debug.LogError("[AgaViewer] Windows Standalone x64 Build Support is NOT installed.");
                if (exitOnComplete)
                    EditorApplication.Exit(2);
                return;
            }

            // Ensure Native VR (OpenXR) settings are configured before building
            AgaVrSetup.EnsureOpenXrConfigured(silent: false);

            PlayerSettings.productName = "AgaViewer";
            PlayerSettings.runInBackground = true;
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            PlayerSettings.defaultScreenWidth = 1440;
            PlayerSettings.defaultScreenHeight = 900;
            PlayerSettings.resizableWindow = true;
            PlayerSettings.colorSpace = ColorSpace.Gamma;
            PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, ScriptingImplementation.Mono2x);

            // Compile Vulkan (default), Direct3D 12, and Direct3D 11 shader binaries into AgaViewer.exe
            // so AgaViewer launches on Vulkan by default while supporting -force-d3d12 / -force-d3d11 seamlessly.
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[]
            {
                GraphicsDeviceType.Vulkan,
                GraphicsDeviceType.Direct3D12,
                GraphicsDeviceType.Direct3D11
            });

            Directory.CreateDirectory(Path.GetDirectoryName(WindowsOutputExe));

            var options = new BuildPlayerOptions
            {
                scenes = BuildScenes,
                locationPathName = WindowsOutputExe,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None
            };

            Debug.Log($"[AgaViewer] Building Windows x64 Standalone to {Path.GetFullPath(WindowsOutputExe)}...");
            BuildReport report = BuildPipeline.BuildPlayer(options);
            BuildSummary summary = report.summary;

            if (summary.result == BuildResult.Succeeded)
            {
                EnsureNvidiaNgxDlls(Path.GetDirectoryName(Path.GetFullPath(WindowsOutputExe)));
                Debug.Log($"[AgaViewer] Windows x64 build SUCCEEDED! Output: {Path.GetFullPath(WindowsOutputExe)} ({summary.totalSize / (1024f * 1024f):F1} MB, {summary.totalTime.TotalSeconds:F1}s)");
                if (exitOnComplete)
                    EditorApplication.Exit(0);
            }
            else
            {
                Debug.LogError($"[AgaViewer] Windows x64 build FAILED: {summary.result} ({summary.totalErrors} errors)");
                if (exitOnComplete)
                    EditorApplication.Exit(1);
            }
        }

        private static void EnsureNvidiaNgxDlls(string buildDir)
        {
            try
            {
                string editorData = EditorApplication.applicationContentsPath;
                string variationDir = Path.Combine(editorData, "PlaybackEngines", "windowsstandalonesupport", "Variations", "win64_player_nondevelopment_mono");

                // 1. Copy Unity's NVUnityPlugin.dll host bridge
                if (Directory.Exists(variationDir))
                {
                    string pluginSrc = Path.Combine(variationDir, "NVUnityPlugin.dll");
                    string pluginDst = Path.Combine(buildDir, "NVUnityPlugin.dll");
                    if (File.Exists(pluginSrc))
                    {
                        File.Copy(pluginSrc, pluginDst, overwrite: true);
                        Debug.Log("[AgaViewer] Bundled NVIDIA host bridge: NVUnityPlugin.dll");
                    }
                }

                // 2. Prefer latest official NVIDIA DLSS DLL (ThirdParty/NVIDIA/nvngx_dlss.dll, e.g. 310.9.16),
                // falling back to Unity's built-in 3.1.11 copy if absent.
                string latestDlss = Path.GetFullPath("ThirdParty/NVIDIA/nvngx_dlss.dll");
                string fallbackDlss = Directory.Exists(variationDir) ? Path.Combine(variationDir, "nvngx_dlss.dll") : string.Empty;
                string dlssSrc = File.Exists(latestDlss) ? latestDlss : fallbackDlss;
                if (!string.IsNullOrEmpty(dlssSrc) && File.Exists(dlssSrc))
                {
                    string dlssDst = Path.Combine(buildDir, "nvngx_dlss.dll");
                    File.Copy(dlssSrc, dlssDst, overwrite: true);
                    var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(dlssDst);
                    Debug.Log($"[AgaViewer] Bundled NVIDIA DLSS runtime: nvngx_dlss.dll (v{vi.FileVersion})");
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[AgaViewer] Could not copy NVIDIA NGX DLLs: {ex.Message}");
            }
        }
    }
}
