using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace AgaViewer.Core
{
    /// <summary>
    /// Manages read-only AssetBundle streaming via AssetBundleEncStream (zero disk duplication).
    /// Keeps underlying FileStreams alive for the lifetime of each loaded AssetBundle and
    /// preloads the game's compiled shader bundle so character materials render natively.
    /// </summary>
    public sealed class AssetBundleManager : IDisposable
    {
        public const string ShaderBundleFileName = "710d3024d07c7fd30c57bb187e64e9ec.unity3d";
        public const string SharedAvatarBundleFileName = "19765eb2d796b0e1c7abdd7e20217590.unity3d";
        public const string MasterTableBundleFileName = "8d486d399eabc125aecef8eef47f3161.unity3d";

        private sealed class LoadedBundle
        {
            public AssetBundle Bundle;
            public AssetBundleEncStream Stream;
            public bool Persistent;
        }

        private readonly string _assetDir;
        private readonly Dictionary<string, LoadedBundle> _loaded = new Dictionary<string, LoadedBundle>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Shader> _shaders = new Dictionary<string, Shader>(StringComparer.OrdinalIgnoreCase);

        public string AssetDir => _assetDir;
        public IReadOnlyDictionary<string, Shader> Shaders => _shaders;
        public Avatar HumanoidAvatar { get; private set; }
        public Avatar MaleHumanoidAvatar { get; private set; }
        public AvatarMask MaskArm { get; private set; }
        public AvatarMask MaskLeg { get; private set; }

        public AssetBundleManager(string assetDir)
        {
            _assetDir = assetDir;
        }

        public string GetFullPath(string fileName)
        {
            return Path.Combine(_assetDir, fileName);
        }

        public bool Exists(string fileName)
        {
            return !string.IsNullOrEmpty(fileName) && File.Exists(GetFullPath(fileName));
        }

        /// <summary>
        /// Preloads all 302 compiled game shaders from hd/710d3024d07c7fd30c57bb187e64e9ec.unity3d.
        /// </summary>
        public IEnumerator LoadShadersAsync(Action<string> onStatus = null)
        {
            if (!Exists(ShaderBundleFileName))
            {
                Debug.LogWarning($"[AgaViewer] Shader bundle not found: {ShaderBundleFileName}");
                yield break;
            }

            onStatus?.Invoke("Loading compiled game shaders...");
            AssetBundle bundle = null;
            yield return LoadBundleAsync(ShaderBundleFileName, persistent: true, b => bundle = b);

            if (bundle == null)
                yield break;

            var req = bundle.LoadAllAssetsAsync<Shader>();
            yield return req;

            _shaders.Clear();
            foreach (UnityEngine.Object obj in req.allAssets)
            {
                if (obj is Shader sh && !string.IsNullOrEmpty(sh.name))
                {
                    _shaders[sh.name] = sh;
                }
            }

            Debug.Log($"[AgaViewer] Loaded {_shaders.Count} native game shaders.");

            // Also preload the shared Humanoid Avatar (19/25 mapped human bones) required for Home animations!
            // NOTE: humanoidAvatarAvatar is NOT a top-level m_Container asset — it is referenced by
            // rigcache.prefab (Common.Avatar.RigCache) and avatar_humanoidavatarprefab.prefab (Animator.avatar).
            if (Exists(SharedAvatarBundleFileName))
            {
                onStatus?.Invoke("Loading shared Humanoid Avatar rig...");
                AssetBundle avBundle = null;
                yield return LoadBundleAsync(SharedAvatarBundleFileName, persistent: true, b => avBundle = b);
                if (avBundle != null)
                {
                    var rcReq = avBundle.LoadAssetAsync<GameObject>("assets/assetbundle/hd/avatar/allstatesanimationcontroller/rigcache.prefab");
                    yield return rcReq;
                    if (rcReq.asset is GameObject rcPrefab)
                    {
                        var rc = rcPrefab.GetComponent<Common.Avatar.RigCache>();
                        if (rc != null)
                        {
                            HumanoidAvatar = rc.femaleHumanoidRig;
                            MaleHumanoidAvatar = rc.maleHumanoidRig;
                        }
                    }

                    // Fallback: read from avatar_humanoidavatarprefab.prefab's Animator
                    if (HumanoidAvatar == null)
                    {
                        var humReq = avBundle.LoadAssetAsync<GameObject>("assets/assetbundle/hd/avatar/allstatesanimationcontroller/avatar_humanoidavatarprefab.prefab");
                        yield return humReq;
                        if (humReq.asset is GameObject humPrefab)
                        {
                            var anim = humPrefab.GetComponentInChildren<Animator>(true);
                            if (anim != null && anim.avatar != null && anim.avatar.isHuman)
                                HumanoidAvatar = anim.avatar;
                        }
                    }

                    // Also load official battle layer AvatarMasks (mask_arm, mask_leg) for 3-layer Battle clip playback
                    var armMaskReq = avBundle.LoadAssetAsync<AvatarMask>("assets/assetbundle/hd/avatar/allstatesanimationcontroller/mask_arm.mask");
                    yield return armMaskReq;
                    MaskArm = armMaskReq.asset as AvatarMask;

                    var legMaskReq = avBundle.LoadAssetAsync<AvatarMask>("assets/assetbundle/hd/avatar/allstatesanimationcontroller/mask_leg.mask");
                    yield return legMaskReq;
                    MaskLeg = legMaskReq.asset as AvatarMask;

                    Debug.Log($"[AgaViewer] Loaded shared HumanoidAvatar={(HumanoidAvatar != null ? $"{HumanoidAvatar.name} (isHuman={HumanoidAvatar.isHuman})" : "NULL")}, Male={(MaleHumanoidAvatar != null ? MaleHumanoidAvatar.name : "NULL")}, Masks=({MaskArm != null}/{MaskLeg != null})");
                }
            }
        }

        public Shader FindShader(string shaderName)
        {
            // AGA's bundled shaders (710d3024...) are compiled ONLY for OpenGLCore (#version 150, no DXBC).
            // Use the raw compiled game shader when Unity runs on OpenGLCore; otherwise use our HLSL ports
            // in Assets/Shaders/ which work natively on DX11, DX12, OpenGLCore, and Vulkan.
            bool isOpenGLCore = SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.OpenGLCore;

            if (isOpenGLCore && !string.IsNullOrEmpty(shaderName) &&
                _shaders.TryGetValue(shaderName, out Shader nativeSh) && nativeSh != null && nativeSh.isSupported)
            {
                return nativeSh;
            }

            Shader mapped = FindCompatShader(shaderName);
            if (mapped != null)
                return mapped;

            if (!string.IsNullOrEmpty(shaderName))
            {
                Shader builtIn = Shader.Find(shaderName);
                if (builtIn != null && builtIn.isSupported)
                    return builtIn;
            }

            return Shader.Find("AgaViewer/Alice_Toon_Line_01_Home") ?? Shader.Find("Standard");
        }

        public static Shader FindCompatShader(string shaderName)
        {
            if (string.IsNullOrEmpty(shaderName))
                return Shader.Find("AgaViewer/Alice_Toon_Line_01_Home");

            if (shaderName.IndexOf("Eyebrows", StringComparison.OrdinalIgnoreCase) >= 0)
                return Shader.Find("AgaViewer/Alice_Toon_Line_01_Eyebrows");

            if (shaderName.IndexOf("SimpleGlasses", StringComparison.OrdinalIgnoreCase) >= 0)
                return Shader.Find("AgaViewer/SimpleGlasses");

            if (shaderName.IndexOf("Map_Transparent", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("SpaceBox", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("FX_Standard", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Projector", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("eff_", StringComparison.OrdinalIgnoreCase) >= 0)
                return Shader.Find("AgaViewer/Alice_Map_Transparent");

            if (shaderName.IndexOf("Alice_Map", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Model_Standard", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("UnlitTexture", StringComparison.OrdinalIgnoreCase) >= 0)
                return Shader.Find("AgaViewer/Alice_Map_01");

            if (shaderName.IndexOf("Alpha", StringComparison.OrdinalIgnoreCase) >= 0)
                return Shader.Find("AgaViewer/Alice_Toon_01_Alpha");

            if (shaderName.IndexOf("Matcap", StringComparison.OrdinalIgnoreCase) >= 0)
                return Shader.Find("AgaViewer/Alice_Toon_Line_01_Matcap_Home");

            if (shaderName.IndexOf("Alice", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Toon", StringComparison.OrdinalIgnoreCase) >= 0)
                return Shader.Find("AgaViewer/Alice_Toon_Line_01_Home");

            return null;
        }

        public IEnumerator LoadBundleAsync(string fileName, bool persistent, Action<AssetBundle> onLoaded)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                onLoaded?.Invoke(null);
                yield break;
            }

            if (_loaded.TryGetValue(fileName, out LoadedBundle existing) && existing.Bundle != null)
            {
                if (persistent)
                    existing.Persistent = true;
                onLoaded?.Invoke(existing.Bundle);
                yield break;
            }

            string fullPath = GetFullPath(fileName);
            if (!File.Exists(fullPath))
            {
                Debug.LogWarning($"[AgaViewer] Bundle missing on disk: {fullPath}");
                onLoaded?.Invoke(null);
                yield break;
            }

            AssetBundleEncStream stream = null;
            AssetBundleCreateRequest req = null;
            try
            {
                stream = new AssetBundleEncStream(fullPath);
                req = AssetBundle.LoadFromStreamAsync(stream);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[AgaViewer] Failed opening bundle {fileName}: {ex.Message}");
                stream?.Dispose();
                onLoaded?.Invoke(null);
                yield break;
            }

            yield return req;

            if (req.assetBundle == null)
            {
                Debug.LogWarning($"[AgaViewer] AssetBundle.LoadFromStreamAsync returned null for {fileName}");
                stream.Dispose();
                onLoaded?.Invoke(null);
                yield break;
            }

            _loaded[fileName] = new LoadedBundle
            {
                Bundle = req.assetBundle,
                Stream = stream,
                Persistent = persistent
            };

            onLoaded?.Invoke(req.assetBundle);
        }

        /// <summary>
        /// Synchronously inspects asset names inside a bundle and immediately unloads it (used during initial indexing).
        /// </summary>
        public string[] PeekAssetNames(string fileName)
        {
            if (_loaded.TryGetValue(fileName, out LoadedBundle existing) && existing.Bundle != null)
                return existing.Bundle.GetAllAssetNames();

            string fullPath = GetFullPath(fileName);
            if (!File.Exists(fullPath))
                return Array.Empty<string>();

            using (var stream = new AssetBundleEncStream(fullPath))
            {
                AssetBundle bundle = AssetBundle.LoadFromStream(stream);
                if (bundle == null)
                    return Array.Empty<string>();
                try
                {
                    return bundle.GetAllAssetNames();
                }
                finally
                {
                    bundle.Unload(true);
                }
            }
        }

        public void UnloadBundle(string fileName, bool unloadAllLoadedObjects = true)
        {
            if (_loaded.TryGetValue(fileName, out LoadedBundle entry))
            {
                if (entry.Bundle != null)
                    entry.Bundle.Unload(unloadAllLoadedObjects);
                entry.Stream?.Dispose();
                _loaded.Remove(fileName);
            }
        }

        public void UnloadNonPersistent(bool unloadAllLoadedObjects = true)
        {
            var toRemove = new List<string>();
            foreach (var kv in _loaded)
            {
                if (!kv.Value.Persistent)
                    toRemove.Add(kv.Key);
            }
            foreach (string key in toRemove)
            {
                UnloadBundle(key, unloadAllLoadedObjects);
            }
        }

        public void Dispose()
        {
            var keys = new List<string>(_loaded.Keys);
            foreach (string key in keys)
            {
                UnloadBundle(key, true);
            }
            _shaders.Clear();
        }
    }
}
