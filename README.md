# AgaViewer — Alice Gear Aegis 3D Character Viewer (Native Unity)

An unofficial, fan-made native Unity (`2022.3.62f3`, Built-in Render Pipeline) 3D character model viewer & photo studio for **Alice Gear Aegis (アリス・ギア・アイギス)** (DMM PC version), modeled on the architecture of [UmaViewer](https://github.com/katboi01/UmaViewer).

> [!IMPORTANT]
> AgaViewer is **not affiliated with, endorsed by, or supported by COLOPL, Inc.** Releases contain **no game assets**: the viewer only reads the asset cache of your own Alice Gear Aegis installation. Read the [Copyright & legal notice](#copyright--legal-notice) before downloading or using it.

## Download

Prebuilt Windows x64 builds are on the [Releases](https://github.com/rikimtasu/AgaViewer/releases) page.

1. Download `AgaViewer-<version>-win64.zip` from the latest release.
2. Check the SHA-256 hash listed in the release notes (optional).
3. Extract it to any folder and run `AgaViewer.exe`.
4. The viewer auto-detects the DMM PC asset cache. If yours is elsewhere, pick the folder in the top folder bar, put the path in `asset_path.txt` next to the exe, or start it with `--asset-dir <path>`.

By downloading or using a release you agree to the [Copyright & legal notice](#copyright--legal-notice).

## Features
- **Zero File Duplication:** Auto-detects the local DMM PC asset cache (`%USERPROFILE%\AppData\LocalLow\COLOPL, Inc_\アリス・ギア・アイギス`) and streams encrypted `.unity3d` bundles read-only in memory via `AssetBundleEncStream` + `AssetBundle.LoadFromStreamAsync`.
- **Master Data & Catalog Indexing:** Decrypts `common.<rev>` manifests and parses COLOPL's CRC32-indexed MsgPack + Zlib + LZ4 master tables natively in pure C# (no third-party DLLs) for Japanese actress names, costume names, and default face/hair pairings.
- **Modular Character & Alice Gear Assembly:** Supports Body (`chr1`), Face (`fce1`), Hair (`hir1`), Top Gear (`arm1` + `*_opt`), Bottom Gear (`leg1` + `*_opt`), Shot/Melee Weapons (`shw1`/`fiw1`), and Accessories (`acs1`) with recursive skeleton merging (`SkinMeshUtility.mergeSkeleton`) and dynamic Generic `Avatar` rebuilding (`SkinMeshUtility.createGenericAvatar`).
- **DX11 & OpenGLCore Shaders:** Includes HLSL ports of AGA's toon, rim, cheek-blush, matcap, 2-pass through-hair eyebrows, alpha, glasses, FX, and stage shaders for DX11 while supporting native compiled shaders on OpenGLCore.
- **Home & Battle Animations:** Plays Home Humanoid clips (`130` muscle curves + `19` facial BlendShapes with automatic `Entry → Loop` crossfade) and 3-layer synchronized Battle clips (`_chr_` + `_arm_` + `_leg_`), with gear GFX and animation-driven verniers.
- **In-Game 3D Stages & Lighting:** Loads cached Home Rooms (`hstg1_*`), 3D Hangar, Battle Stages (`stg1_*`), Gacha Stages, dressing-room planar mirrors, and layered Sky/BG domes (`bg1_*`) with automatic in-game actress spawn spots (`chara_node*`) and all 9 official `avatarambientcolor` lighting presets.
- **Multi-Actress & Photo Mode:** Up to 6 simultaneous actresses in one scene with group formations, per-actress head Look-At Camera, 12 facial expression presets + 19 BlendShape sliders, camera FOV/Roll, camera paths, Post-FX color grading, depth of field, and UI-free PNG screenshot capture up to 8K.
- **Rendering Options:** NVIDIA DLSS/DLAA presets, SSAA, and native OpenXR VR mode.
- **3D Model Export:** Exports the current actress as a rigged `.glb` (glTF 2.0) or a posed `.obj` + `.mtl` with PNG textures, including the current face expression.
- **BGM Player:** Plays in-game BGM `.cpk` tracks with seamless looping via the bundled vgmstream.
- **Asset Downloader:** Fetches missing assets your installation has not downloaded yet, from the game's CDN or a local mirror folder, by category, single actress, or single scene.
- **Scene Autosave:** Restores your last scene on launch, with a backup kept in case a save is interrupted.

## Requirements
- **Windows 10/11 x64**
- A local DMM PC installation of **Alice Gear Aegis** with its downloaded asset cache
- Optional: an NVIDIA RTX GPU for DLSS/DLAA, and an OpenXR headset for VR mode
- To build from source: **Unity `2022.3.62f3`** (Built-in Render Pipeline)

## Building from Source
1. Clone this repository and open the folder in **Unity `2022.3.62f3`**.
2. Open `Assets/Scenes/MainViewer.unity` and press **Play**, or build with **AgaViewer → Windows Build** (`AgaViewer.Editor.WindowsBuildTool.BuildWindowsBatch` in batch mode).

## Controls
- **Left-drag:** Orbit camera | **Right/Middle-drag:** Pan | **Scroll:** Zoom
- **`Tab`:** Toggle UI | **`F` / `R`:** Focus Full Body | **`H`:** Focus Face

### Inspect and compare

- **Parts → Frame / Solo:** Choose the category of a visible equipped item (and the slot for accessories). Frame centers the camera on the part. Solo also hides other character geometry. Press **Esc** or **Exit Solo** to restore the camera and visibility. Use manual orbit for these controls.
- **Parts → Pin A / Pin B:** Load two visible actresses, select the first and pin A, then select the second and pin B. Compose a shot on either one and click **Compare A / B** to switch while keeping the camera angle and distance relative to each actress. **Photo → Shoot → Timestop** freezes both poses.
- **Timeline:** Scrub to the beginning and end of a gesture and press **In** and **Out**. The range repeats within the current clip stage until you press **Clear** or change clips. **−1 frame / +1 frame** pauses the active actress and steps at the clip's sample rate. These buttons move the pose and gear; particles have separate timing.
- **Face:** Type a name above the facial sliders and click **Save expression**. Click **Blend** on a saved expression, adjust strength, then **Apply** or **Cancel**. Shapes match by name, so missing shapes are skipped. The library lives in `aga_expressions.json` in Unity's persistent data directory, separate from scene saves.

### Photo studio

- **Photo → Grade:** Choose a depth-of-field preset and select **Face**, **Orbit** or **Manual**. Face follows the active head with an adjustable depth offset. The Focus Guide stays in the preview.
- **Scene → Shading:** Enable **Consistent outlines** to compensate for changes to lens and distance on the viewer's toon and matcap shaders.
- **Photo → Shoot:** Save a scene PNG or select **Transparent PNG** for the active actress's visible meshes without the stage, particles or post-processing. The viewer uses asynchronous GPU readback where supported and saves one image at a time. If the first render target cannot be allocated, it retries at half width and height.
- **Turntable / Dolly PNGs:** In desktop orbit mode, choose 2–180 views. Turntable circles the orbit target without duplicating the first view. For a dolly, add at least two camera nodes in **Photo → Camera** and pause path playback first. Both exports freeze the pose and save numbered PNGs under `Screenshots` beside the executable. Press **Esc** to stop after the current file and keep the completed images.

The synthetic studio checks run with Unity's `-batchmode -quit -projectPath <project> -executeMethod AgaViewer.Viewer.AgaViewerApp.RunStudioChecks`. Use a graphics device; the checks render and decode PNGs including 4K and 8K captures.

## Copyright & Legal Notice

**Please read this before downloading or using a release.**

- **Unofficial project.** AgaViewer is a fan-made tool. It is not affiliated with, endorsed by, sponsored by, or supported by COLOPL, Inc. or any other rights holder of Alice Gear Aegis.
- **Game content belongs to its owners.** *Alice Gear Aegis* (アリス・ギア・アイギス), its characters, 3D models, textures, animations, effects, stages, music, sound, names, logos, and all other game content are © COLOPL, Inc. and their respective rights holders. No ownership of any game content is claimed.
- **No game assets are distributed.** This repository and its releases contain only the viewer itself and the third-party components listed below. All game content is read at runtime from **your own** local installation.
- **Own the game.** Use AgaViewer only with a copy of Alice Gear Aegis you have legitimately installed on your own PC.
- **Personal, non-commercial use only.** Do not use game content viewed, captured, or exported with AgaViewer for commercial purposes.
- **Do not redistribute game content.** Do not share, upload, sell, or repackage asset bundles, files fetched by the downloader, exported models (`.glb` / `.obj` / textures), extracted audio, or any other game data obtained with this tool. Screenshots and fan works made with it remain subject to the rights holders' rights and to COLOPL's guidelines for fan works.
- **Terms of service.** Using third-party tools with a game, including downloading assets from its servers, may violate the game's terms of service. You are responsible for checking and following them, and you use AgaViewer **at your own risk**.
- **No warranty.** AgaViewer is provided "as is", without warranty of any kind. The author is not liable for any damage, data loss, account action, or legal consequence arising from its use.
- **Rights holders.** If you are a rights holder and want something changed or removed, please open an issue on this repository and it will be addressed promptly.

## Third-Party Components

Releases bundle the following components, which remain under their own licenses:

| Component | Use | License |
|---|---|---|
| [vgmstream](https://github.com/vgmstream/vgmstream) (with FFmpeg, mpg123, Vorbis, Speex, CELT libraries) | BGM decoding | See `AgaViewer_Data/StreamingAssets/vgmstream/COPYING` and the respective library licenses |
| [Noto Sans JP](https://fonts.google.com/noto/specimen/Noto+Sans+JP) | UI font | SIL Open Font License 1.1 |
| NVIDIA DLSS (`nvngx_dlss.dll`, `NVUnityPlugin.dll`) | DLSS/DLAA upscaling and anti-aliasing | NVIDIA RTX SDK license |
| Unity runtime | Engine | Unity Terms of Service |

All trademarks are the property of their respective owners.

## License

AgaViewer's own source code is released under the [MIT License](LICENSE).

The MIT License covers **only the viewer's code** in this repository. It does **not** cover Alice Gear Aegis or any of its content, which remain © COLOPL, Inc. and their respective rights holders (see the [Copyright & legal notice](#copyright--legal-notice)), and it does not cover the [third-party components](#third-party-components), which keep their own licenses.
