# AgaViewer — Alice Gear Aegis 3D Character Viewer (Native Unity)

A native Unity (`2022.3.62f3`, Built-in Render Pipeline) 3D character model viewer & photo studio for **Alice Gear Aegis (アリス・ギア・アイギス)** (DMM PC version), modeled on the architecture of [UmaViewer](https://github.com/katboi01/UmaViewer).

## Features
- **Zero File Duplication:** Auto-detects the local DMM PC asset cache (`%USERPROFILE%\AppData\LocalLow\COLOPL, Inc_\アリス・ギア・アイギス`) and streams encrypted `.unity3d` bundles read-only in memory via `AssetBundleEncStream` + `AssetBundle.LoadFromStreamAsync`.
- **Master Data & Catalog Indexing:** Decrypts `common.<rev>` manifests and parses COLOPL's CRC32-indexed MsgPack + Zlib + LZ4 master tables natively in pure C# (no third-party DLLs) for Japanese actress names, costume names, and default face/hair pairings.
- **Modular Character & Alice Gear Assembly:** Supports Body (`chr1`), Face (`fce1`), Hair (`hir1`), Top Gear (`arm1` + `*_opt`), Bottom Gear (`leg1` + `*_opt`), Shot/Melee Weapons (`shw1`/`fiw1`), and Accessories (`acs1`) with recursive skeleton merging (`SkinMeshUtility.mergeSkeleton`) and dynamic Generic `Avatar` rebuilding (`SkinMeshUtility.createGenericAvatar`).
- **DX11 & OpenGLCore Shaders:** Includes HLSL ports of AGA's toon, rim, cheek-blush, matcap, 2-pass through-hair eyebrows, alpha, glasses, and stage shaders for DX11 while supporting native compiled shaders on OpenGLCore.
- **Home & Battle Animations:** Plays Home Humanoid clips (`130` muscle curves + `19` facial BlendShapes with automatic `Entry → Loop` crossfade) and 3-layer synchronized Battle clips (`_chr_` + `_arm_` + `_leg_`).
- **In-Game 3D Stages & Lighting:** Loads cached Home Rooms (`hstg1_*`), 3D Hangar, Battle Stages (`stg1_*`), Gacha Stages, and layered Sky/BG domes (`bg1_*`) with automatic in-game actress spawn spots (`chara_node*`) and all 9 official `avatarambientcolor` lighting presets.
- **Multi-Actress & Photo Mode:** Up to 6 simultaneous actresses in one scene with group formations, per-actress head Look-At Camera, 12 facial expression presets + 19 BlendShape sliders, camera FOV/Roll, Post-FX color grading, and UI-free PNG screenshot capture.

## Requirements
- **Unity `2022.3.62f3`** (Built-in Render Pipeline)
- Local DMM PC installation of **Alice Gear Aegis** with downloaded asset cache

## Quick Start
1. Clone this repository and open the folder in **Unity `2022.3.62f3`**.
2. Open `Assets/Scenes/MainViewer.unity` and press **Play**.
3. Controls:
   - **Left-drag:** Orbit camera | **Right/Middle-drag:** Pan | **Scroll:** Zoom
   - **`Tab`:** Toggle UI | **`F` / `R`:** Focus Full Body | **`H`:** Focus Face
