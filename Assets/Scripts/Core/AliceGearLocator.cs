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

        public static string FindAssetPath()
        {
            string saved = PlayerPrefs.GetString(AssetPathPref, string.Empty);
            if (!string.IsNullOrEmpty(saved) && Directory.Exists(saved))
                return saved;

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string localLow = Path.GetFullPath(Path.Combine(localAppData, "..", "LocalLow"));
            string defaultAssetPath = Path.Combine(localLow, "COLOPL, Inc_", "アリス・ギア・アイギス");

            if (Directory.Exists(defaultAssetPath))
            {
                PlayerPrefs.SetString(AssetPathPref, defaultAssetPath);
                return defaultAssetPath;
            }

            return null;
        }

        public static void SetAssetPath(string path)
        {
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
            {
                PlayerPrefs.SetString(AssetPathPref, path);
                PlayerPrefs.Save();
            }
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
