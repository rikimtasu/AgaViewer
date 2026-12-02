using System;
using System.IO;
using UnityEngine;

namespace AgaViewer.Core
{
    /// <summary>
    /// Auto-detects the local DMM PC installation of Alice Gear Aegis (Mono build, Unity 2022.3.62f3)
    /// and its downloaded persistentDataPath asset cache without duplicating game files.
    /// </summary>
    public static class AliceGearLocator
    {
        private const string AssetPathPref = "AgaAssetPath";
        private const string ExePathPref = "AgaExePath";

        public static string GetDefaultAssetPath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string localLow = Path.GetFullPath(Path.Combine(localAppData, "..", "LocalLow"));
            return Path.Combine(localLow, "COLOPL, Inc_", "アリス・ギア・アイギス");
        }

        public static string FindAssetPath()
        {
            // 1. Optional CLI override: AgaViewer.exe --asset-dir "D:\path\to\cache"
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--asset-dir", StringComparison.OrdinalIgnoreCase))
                {
                    string cliPath = args[i + 1]?.Trim().Trim('"');
                    if (!string.IsNullOrEmpty(cliPath) && Directory.Exists(cliPath))
                        return cliPath;
                }
            }

            // 2. Previously saved user-selected path (in-app custom folder picker takes priority over old defaults)
            string saved = PlayerPrefs.GetString(AssetPathPref, string.Empty);
            if (!string.IsNullOrEmpty(saved) && Directory.Exists(saved))
                return saved;

            // 3. Optional portable override file "asset_path.txt" placed next to AgaViewer.exe
            try
            {
                string exeDir = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string cfgFile = Path.Combine(exeDir, "asset_path.txt");
                if (File.Exists(cfgFile))
                {
                    string cfgPath = File.ReadAllText(cfgFile).Trim().Trim('"');
                    if (!string.IsNullOrEmpty(cfgPath) && Directory.Exists(cfgPath))
                        return cfgPath;
                }
            }
            catch { }

            // 4. Default Windows DMM PC installation path (%USERPROFILE%\AppData\LocalLow\COLOPL, Inc_\アリス・ギア・アイギス)
            string defaultAssetPath = GetDefaultAssetPath();
            if (Directory.Exists(defaultAssetPath))
            {
                PlayerPrefs.SetString(AssetPathPref, defaultAssetPath);
                return defaultAssetPath;
            }

            return null;
        }

        public static void SetAssetPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string clean = path.Trim().Trim('"');
            if (!Directory.Exists(clean)) return;

            PlayerPrefs.SetString(AssetPathPref, clean);
            PlayerPrefs.Save();

            // Also persist portably to asset_path.txt next to AgaViewer.exe when running standalone
#if !UNITY_EDITOR
            try
            {
                string exeDir = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string cfgFile = Path.Combine(exeDir, "asset_path.txt");
                File.WriteAllText(cfgFile, clean);
            }
            catch { }
#endif
        }

        public static string ResetToDefaultAssetPath()
        {
            PlayerPrefs.DeleteKey(AssetPathPref);
            PlayerPrefs.Save();
#if !UNITY_EDITOR
            try
            {
                string exeDir = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string cfgFile = Path.Combine(exeDir, "asset_path.txt");
                if (File.Exists(cfgFile))
                    File.Delete(cfgFile);
            }
            catch { }
#endif
            return FindAssetPath();
        }

        public static string FindExeFolder()
        {
            string saved = PlayerPrefs.GetString(ExePathPref, string.Empty);
            if (!string.IsNullOrEmpty(saved) && IsValidExeFolder(saved))
                return saved;

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] candidates =
            {
                Path.Combine(userProfile, "alicegearaegisexe"),
                @"C:\DMMGames\alicegearaegisexe",
                @"C:\Program Files\alicegearaegisexe"
            };

            foreach (string path in candidates)
            {
                if (IsValidExeFolder(path))
                {
                    PlayerPrefs.SetString(ExePathPref, path);
                    return path;
                }
            }

            return null;
        }

        private static bool IsValidExeFolder(string path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
                return false;

            return File.Exists(Path.Combine(path, "alice_main.exe"))
                || File.Exists(Path.Combine(path, "UnityPlayer.dll"));
        }
    }
}
