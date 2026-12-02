# Alice Gear Aegis — 3D Character Model Viewer (Unity Native)

Handoff specification for continuing development in **Google Antigravity**.

## 1. Project Goal
Build a native Unity 3D character model viewer for **Alice Gear Aegis (アリス・ギア・アイギス)** (DMM PC version), modeled on the architecture of [katboi01/UmaViewer](https://github.com/katboi01/UmaViewer) and informed by [djkaty/Il2CppInspector](https://github.com/djkaty/Il2CppInspector) for reverse-engineering game schemas.

The viewer should:
1. Auto-detect the local DMM PC installation and read assets directly from disk without duplicating game files.
2. Parse the game's asset manifest and load character models, modular Alice Gear (top/bottom/weapons), animations, facial blendshapes, and physics components.
3. Provide an interactive 3D viewport (orbit/pan/zoom camera, animation playback, lighting, and optional export).

## 2. Local DMM PC Paths
* **Executable & Engine Folder:** `C:\Users\User\alicegearaegisexe`
  * Contains `UnityPlayer.dll` (check File Version for the exact Unity Editor version), `GameAssembly.dll`, and `*_Data\il2cpp_data\Metadata\global-metadata.dat`.
* **Downloaded Assets (`persistentDataPath`):** `C:\Users\User\AppData\LocalLow\COLOPL, Inc_\アリス・ギア・アイギス`
  * Contains downloaded character models, gear, animations, textures, and asset manifests.

## 3. Auto-Detection Helper (`AliceGearLocator.cs`)

```csharp
using System;
using System.IO;
using UnityEngine;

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

    public static string FindExeFolder()
    {
        string saved = PlayerPrefs.GetString(ExePathPref, string.Empty);
        if (!string.IsNullOrEmpty(saved) && File.Exists(Path.Combine(saved, "GameAssembly.dll")))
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
            if (File.Exists(Path.Combine(path, "GameAssembly.dll")))
            {
                PlayerPrefs.SetString(ExePathPref, path);
                return path;
            }
        }

        return null;
    }
}
```

## 4. Next Steps for Antigravity
1. **Check Unity version:** Inspect `UnityPlayer.dll` in `C:\Users\User\alicegearaegisexe` to determine the exact Unity Editor version to target.
2. **Inspect asset cache:** List the directory structure and file headers inside `C:\Users\User\AppData\LocalLow\COLOPL, Inc_\アリス・ギア・アイギス` to check whether bundles use standard `UnityFS` headers or custom encryption/wrappers, and locate the asset manifest database/index.
3. **Dump IL2CPP metadata:** Run [Il2CppInspector](https://github.com/djkaty/Il2CppInspector) (or [Il2CppInspectorPro](https://github.com/Jadis0x/Il2CppInspectorPro)) on `GameAssembly.dll` + `global-metadata.dat` to recover:
   * AssetBundle loading/decryption classes
   * Character & gear attachment scripts
   * Custom `MonoBehaviour` physics/facial controllers and shader property names
4. **Scaffold the Unity project:** Create a matching Unity LTS project, add `AliceGearLocator.cs`, and implement a read-only `AssetBundle.LoadFromStreamAsync` loader (`FileAccess.Read, FileShare.ReadWrite`).
