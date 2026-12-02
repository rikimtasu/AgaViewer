using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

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

            PlayerSettings.productName = "AgaViewer";
            PlayerSettings.runInBackground = true;
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            PlayerSettings.defaultScreenWidth = 1440;
            PlayerSettings.defaultScreenHeight = 900;
            PlayerSettings.resizableWindow = true;
            PlayerSettings.colorSpace = ColorSpace.Gamma;
            PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, ScriptingImplementation.Mono2x);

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
    }
}
