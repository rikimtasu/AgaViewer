using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace AgaViewer.Viewer
{
    [Serializable]
    public sealed class SavedBlendShape
    {
        public string name;
        public float weight;
    }

    [Serializable]
    public sealed class SavedActressSlot
    {
        public string bodyPartId;
        public string facePartId;
        public string hairPartId;
        public string topGearPartId;
        public string bottomGearPartId;
        public string shotWeaponPartId;
        public string meleeWeaponPartId;
        public string accessoryPartId;
        public string[] accessoryPartIds;

        public int displayMode; // 0 = Home, 1 = Battle
        public bool useBlendShapeFaceInBattle = true;
        public bool showGearSkillProps;
        public bool topGearOpen;
        public bool bottomGearOpen;

        public Vector3 position;
        public Vector3 defaultPosition;
        public float yaw;
        public float defaultYaw;
        public bool visible = true;
        public bool lookAtEnabled;
        public float lookAtWeight = 0.68f;
        public int assignedSpotIndex = -1;

        public string clipBundleFile;
        public string clipAssetPath;
        public bool clipLoop = true;
        public float clipSpeed = 1f;
        public bool clipPlaying = true;

        public int activeFacePresetIdx;
        public List<SavedBlendShape> blendShapes = new List<SavedBlendShape>();
    }

    [Serializable]
    public sealed class SavedSceneState
    {
        public int version = 3;
        public string assetDir;
        public int activeSlotIdx;
        public List<SavedActressSlot> slots = new List<SavedActressSlot>();

        // 3D Stage & Backdrop
        public string stageId;
        public string skyBgId;
        public Vector3 stageOffset;
        public float stageYaw;
        public float stageScale = 1f;
        public bool studioFloorVisible = true;
        public int bgPreset;

        // Camera
        public Vector3 camTarget = new Vector3(0f, 0.85f, 0f);
        public float camDistance = 2.6f;
        public float camYaw = 180f;
        public float camPitch = 8f;
        public float camRoll;
        public float camFov = 35f;

        // Lighting & Post-FX
        public int lightPresetIdx;
        public Color ambientColor = Color.white;
        public float fillLight;
        public float rimScale = 1f;
        public float toonBrightness = 1f;
        public float outlineScale = 1f;
        public bool consistentOutlines;
        public float cheekBlush;
        public bool forceOpaqueGear = true;
        public float lightYaw = 155f;
        public float lightPitch = 38f;
        public float lightIntensity = 1.15f;
        public float sceneAmbient = 0.80f;

        public int shadingStyleMode; // 0 = Original AGA, 1 = Gakuen Idolmaster (GakuMas)
        public float gakuShadowStrength = 0.72f;
        public float gakuRimStrength = 0.65f;
        public float gakuSssWarmth = 0.65f;
        public float gakuShadowSoftness = 0.28f;
        public float gakuShadowOffset = 0.14f;
        public float lightTemperature = 0.0f;
        public float stageExposure = 1.0f;
        public bool syncStageLighting = true;
        public bool dofAutoFocus = true;
        public bool dofFollowFace;
        public float dofFocusOffset;
        public float dofFocusDistance = 2.6f;
        public float dofFocusRange = 1.1f;
        public float dofFalloff = 4.5f;
        public float dofNearBlur = 0.0f;
        public float dofHighlight = 0.65f;
        public int shadowResolution; // 0 = Off, 512, 1024, 2048, 4096, 8192
        public bool shadowSelfEnabled;
        public float shadowCastStrength = 0.55f;
        public float shadowDistance = 12f;
        public float shadowBias = 0.015f;
        public float shadowNormalBias = 0.35f;

        public int fxPresetIdx;
        public float photoBrightness = 1f;
        public float photoContrast = 1f;
        public float photoSaturation = 1f;
        public float photoVignette;
        public float photoBloom;
        public float photoBokeh;
        public Color photoTint = Color.white;
        // v2: previously these were never persisted and silently reset on every launch
        public float photoExposure;
        public float photoTemperature;
        public float photoChromatic;
        public float photoGrain;
        public float photoSharpness;
        public float photoLetterbox;

        public bool physicsEnabled = true;
        public bool specialGfxEnabled = true;
        public float specialGfxScale = 1f;

        // BGM selection (never auto-plays on launch)
        public string bgmTrackId;
        public float bgmVolume = 0.35f;
        public bool bgmMuted;

        // v3: viewer render quality + behaviour toggles (previously reset on every launch).
        // hasRenderQuality distinguishes a real v3 save from a v2 save, where every field
        // below would otherwise read as 0/false and be indistinguishable from an explicit
        // "1.0x SSAA / MSAA off / DLAA off" choice.
        public bool hasRenderQuality;
        public float renderScale = 1f;      // SSAA multiplier (1.0 - 4.0)
        public int msaaLevel;               // 0 / 2 / 4 / 8
        public int dlaaMode;                // DlaaMode: 0 = Off, 1 = NvidiaNative, 2 = ShaderTaa
        public int dlssPreset = 11;         // DlssRenderPreset (PresetK)
        public float dlaaSharpness = 0.35f;
        public float mirrorScale = 1f;      // PlanarMirrorRenderer.GlobalMirrorScale
        public bool mirrorGlassSheen = true;
        public bool autoPlayDefaultHomePose;
        public bool autoPairFaceHair = true;
    }

    public static class ScenePersistence
    {
        private static string SaveFilePath => Path.Combine(Application.persistentDataPath, "aga_autosave_scene.json");
        private static string _lastSavedJson;

        public static bool Save(SavedSceneState state)
        {
            if (state == null) return false;
            try
            {
                string path = SaveFilePath;
                string json = JsonUtility.ToJson(state, prettyPrint: true);
                // Skip redundant disk writes when scene state has not changed since last save
                if (string.Equals(json, _lastSavedJson, StringComparison.Ordinal) && File.Exists(path))
                    return true;

                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                // Write to a temp file first and swap it in, so a crash mid-write never leaves a truncated save.
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, json);
                if (File.Exists(path))
                {
                    try
                    {
                        File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
                    }
                    catch (Exception)
                    {
                        File.Copy(path, path + ".bak", overwrite: true);
                        File.Copy(tmp, path, overwrite: true);
                        File.Delete(tmp);
                    }
                }
                else
                {
                    File.Move(tmp, path);
                }
                _lastSavedJson = json;
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AgaViewer] Could not auto-save scene: {ex.Message}");
                return false;
            }
        }

        public static SavedSceneState Load()
        {
            try
            {
                var state = TryLoadFrom(SaveFilePath);
                if (state != null) return state;

                // Primary save missing or unreadable (e.g. a write interrupted by an older build): fall back to the previous save.
                state = TryLoadFrom(SaveFilePath + ".bak");
                if (state != null)
                    Debug.LogWarning("[AgaViewer] Saved scene was unreadable; restored the previous autosave instead.");
                return state;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AgaViewer] Could not load saved scene: {ex.Message}");
                return null;
            }
        }

        private static SavedSceneState TryLoadFrom(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json)) return null;
                var state = JsonUtility.FromJson<SavedSceneState>(json);
                return (state != null && state.slots != null && state.slots.Count > 0) ? state : null;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AgaViewer] Could not read saved scene '{Path.GetFileName(path)}': {ex.Message}");
                return null;
            }
        }

        public static void Clear()
        {
            _lastSavedJson = null;
            foreach (string p in new[] { SaveFilePath, SaveFilePath + ".bak", SaveFilePath + ".tmp" })
            {
                try
                {
                    if (File.Exists(p))
                        File.Delete(p);
                }
                catch { }
            }
        }
    }
}
