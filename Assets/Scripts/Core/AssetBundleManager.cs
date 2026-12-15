using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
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

        private const int MaxNonPersistentBundles = 64;

        private sealed class LoadedBundle
        {
            public AssetBundle Bundle;
            public AssetBundleEncStream Stream;
            public bool Persistent;
            public long LastUsedTick;
        }

        private sealed class PendingBundle
        {
            public AssetBundleCreateRequest Request;
            public AssetBundleEncStream Stream;
            public bool Persistent;
        }

        public struct DiscoveredBundleFile
        {
            public string Key;         // FileName or relative path used as bundleFile key
            public string FileName;    // Basename e.g. ae786cd9...unity3d
            public string RelativeDir; // Forward-slash directory e.g. hd/avatar/parts (stripped of server_data/)
        }

        private readonly string _assetDir;
        private readonly Dictionary<string, string> _filePathMap = new Dictionary<string, string>(32768, StringComparer.OrdinalIgnoreCase);
        private readonly List<DiscoveredBundleFile> _discoveredBundles = new List<DiscoveredBundleFile>(32768);
        private readonly List<string> _discoveredBgmFiles = new List<string>(256);
        private readonly Dictionary<string, LoadedBundle> _loaded = new Dictionary<string, LoadedBundle>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, PendingBundle> _inFlight = new Dictionary<string, PendingBundle>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Shader> _shaders = new Dictionary<string, Shader>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Shader> _resolvedShaderCache = new Dictionary<string, Shader>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _validatedBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _corruptBundles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private long _lruClock;
        private int _evictedSinceGc;
        private AsyncOperation _pendingUnloadOp;

        public string AssetDir => _assetDir;
        public IReadOnlyList<DiscoveredBundleFile> DiscoveredBundles => _discoveredBundles;
        public IReadOnlyList<string> DiscoveredBgmFiles => _discoveredBgmFiles;
        public Avatar HumanoidAvatar { get; private set; }
        public Avatar MaleHumanoidAvatar { get; private set; }
        public AvatarMask MaskArm { get; private set; }
        public AvatarMask MaskLeg { get; private set; }

        public AssetBundleManager(string assetDir)
        {
            _assetDir = assetDir;
            ScanLocalFiles();
        }

        // ==================== Fast Win32 Directory Enumeration (LARGE_FETCH, zero FileInfo alloc) ====================

        private const int FindExInfoBasic = 1;
        private const int FindExSearchNameMatch = 0;
        private const int FindFirstExLargeFetch = 2;
        private const int FileAttributeDirectory = 0x10;
        private static readonly IntPtr InvalidHandleValue = new IntPtr(-1);
        private static readonly bool IsWindowsOs =
            Environment.OSVersion.Platform == PlatformID.Win32NT;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WIN32_FIND_DATAW
        {
            public uint dwFileAttributes;
            public uint ftCreationTimeLow;
            public uint ftCreationTimeHigh;
            public uint ftLastAccessTimeLow;
            public uint ftLastAccessTimeHigh;
            public uint ftLastWriteTimeLow;
            public uint ftLastWriteTimeHigh;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint dwReserved0;
            public uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string cAlternateFileName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileExW(
            string lpFileName,
            int fInfoLevelId,
            out WIN32_FIND_DATAW lpFindFileData,
            int fSearchOp,
            IntPtr lpSearchFilter,
            int dwAdditionalFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATAW lpFindFileData);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindClose(IntPtr hFindFile);

        internal static void EnumerateTopLevelFileNames(string rootDir, Action<string, string> onFile)
        {
            if (IsWindowsOs)
            {
                string norm = rootDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string search = norm + @"\*";
                IntPtr h = FindFirstFileExW(search, FindExInfoBasic, out WIN32_FIND_DATAW data, FindExSearchNameMatch, IntPtr.Zero, FindFirstExLargeFetch);
                if (h != InvalidHandleValue)
                {
                    try
                    {
                        do
                        {
                            if ((data.dwFileAttributes & FileAttributeDirectory) != 0)
                                continue;
                            string name = data.cFileName;
                            if (!string.IsNullOrEmpty(name))
                                onFile(name, string.Concat(norm, "\\", name));
                        }
                        while (FindNextFileW(h, out data));
                    }
                    finally
                    {
                        FindClose(h);
                    }
                    return;
                }
            }

            foreach (string fullPath in Directory.EnumerateFiles(rootDir, "*", SearchOption.TopDirectoryOnly))
                onFile(Path.GetFileName(fullPath), fullPath);
        }

        internal static void EnumerateAllFilesWithSize(string rootDir, Action<string, string, long, bool> onFile)
        {
            string normRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (IsWindowsOs)
            {
                var stack = new Stack<string>(16);
                stack.Push(normRoot);
                while (stack.Count > 0)
                {
                    string dir = stack.Pop();
                    bool isRoot = ReferenceEquals(dir, normRoot);
                    string search = dir + @"\*";
                    IntPtr h = FindFirstFileExW(search, FindExInfoBasic, out WIN32_FIND_DATAW data, FindExSearchNameMatch, IntPtr.Zero, FindFirstExLargeFetch);
                    if (h == InvalidHandleValue) continue;
                    try
                    {
                        do
                        {
                            string name = data.cFileName;
                            if (string.IsNullOrEmpty(name) || name == "." || name == "..")
                                continue;
                            if ((data.dwFileAttributes & FileAttributeDirectory) != 0)
                            {
                                stack.Push(string.Concat(dir, "\\", name));
                                continue;
                            }
                            long size = ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
                            onFile(name, dir, size, isRoot);
                        }
                        while (FindNextFileW(h, out data));
                    }
                    finally
                    {
                        FindClose(h);
                    }
                }
                return;
            }

            var rootDi = new DirectoryInfo(normRoot);
            foreach (FileInfo fi in rootDi.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try
                {
                    string dir = fi.DirectoryName ?? normRoot;
                    bool isRoot = string.Equals(dir, normRoot, StringComparison.OrdinalIgnoreCase);
                    onFile(fi.Name, dir, fi.Length, isRoot);
                }
                catch { }
            }
        }

        private void ScanLocalFiles()
        {
            _filePathMap.Clear();
            _discoveredBundles.Clear();
            _discoveredBgmFiles.Clear();
            if (string.IsNullOrEmpty(_assetDir) || !Directory.Exists(_assetDir))
                return;

            try
            {
                int totalFilesScanned = 0;
                string normRoot = Path.GetFullPath(_assetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                int rootPrefixLen = normRoot.Length + 1;
                string rootCanonicalDir = NormalizeSubfolderDir(normRoot);
                bool rootHasCanonical = rootCanonicalDir.StartsWith("hd/", StringComparison.Ordinal) || rootCanonicalDir == "hd" ||
                                        rootCanonicalDir.StartsWith("jp/", StringComparison.Ordinal) || rootCanonicalDir == "jp";
                if (!rootHasCanonical) rootCanonicalDir = string.Empty;

                Dictionary<string, string> dirCanonicalCache = null;

                // Single-pass Win32 FindFirstFileExW (LARGE_FETCH) recursive scan of root + all subfolders
                EnumerateAllFilesWithSize(normRoot, (fileName, dir, fileSize, inRoot) =>
                {
                    totalFilesScanned++;
                    int nameLen = fileName.Length;
                    if (nameLen <= 0) return;

                    char lastCh = fileName[nameLen - 1];
                    bool isBundleFile = (lastCh == 'd' || lastCh == 'D') && nameLen > 8 &&
                                        fileName.EndsWith(".unity3d", StringComparison.OrdinalIgnoreCase);
                    string fullPath = null;
                    if (!isBundleFile)
                    {
                        if ((lastCh == 'b' || lastCh == 'B') && nameLen > 3 && fileName.EndsWith(".ab", StringComparison.OrdinalIgnoreCase))
                            isBundleFile = true;
                        else if ((lastCh == 'e' || lastCh == 'E') && nameLen > 7 && fileName.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase))
                            isBundleFile = true;
                        else if (fileSize >= 48 && nameLen >= 4 && fileName.IndexOf('.') < 0)
                        {
                            fullPath = string.Concat(dir, "\\", fileName);
                            isBundleFile = LooksLikeExtensionlessBundle(fileName, fullPath);
                        }
                    }

                    if (isBundleFile)
                    {
                        if (fullPath == null)
                            fullPath = string.Concat(dir, "\\", fileName);

                        string canonicalDir;
                        string relPath;
                        if (inRoot)
                        {
                            canonicalDir = rootCanonicalDir;
                            relPath = fileName;
                        }
                        else
                        {
                            relPath = fullPath.Length > rootPrefixLen
                                ? fullPath.Substring(rootPrefixLen).Replace('\\', '/')
                                : fileName;
                            int lastSlash = relPath.LastIndexOf('/');
                            string relDir = lastSlash > 0 ? relPath.Substring(0, lastSlash) : string.Empty;

                            if (dirCanonicalCache == null)
                                dirCanonicalCache = new Dictionary<string, string>(64, StringComparer.OrdinalIgnoreCase);

                            if (!dirCanonicalCache.TryGetValue(relDir, out canonicalDir))
                            {
                                canonicalDir = NormalizeSubfolderDir(relDir);
                                if (string.IsNullOrEmpty(canonicalDir) ||
                                    (!canonicalDir.StartsWith("hd", StringComparison.Ordinal) && !canonicalDir.StartsWith("jp", StringComparison.Ordinal)))
                                {
                                    string fromFull = NormalizeSubfolderDir(dir);
                                    if (fromFull.StartsWith("hd/", StringComparison.Ordinal) || fromFull == "hd" ||
                                        fromFull.StartsWith("jp/", StringComparison.Ordinal) || fromFull == "jp")
                                    {
                                        canonicalDir = fromFull;
                                    }
                                }
                                dirCanonicalCache[relDir] = canonicalDir;
                            }
                        }

                        string key;
                        if (!_filePathMap.ContainsKey(fileName))
                        {
                            key = fileName;
                            _filePathMap[fileName] = fullPath;
                            if (!inRoot && !_filePathMap.ContainsKey(relPath))
                                _filePathMap[relPath] = fullPath;
                        }
                        else
                        {
                            key = relPath;
                            _filePathMap[relPath] = fullPath;
                        }

                        _discoveredBundles.Add(new DiscoveredBundleFile
                        {
                            Key = key,
                            FileName = fileName,
                            RelativeDir = canonicalDir
                        });
                    }
                    else if ((lastCh == 'k' || lastCh == 'K' || lastCh == 'b' || lastCh == 'B' || lastCh == 'a' || lastCh == 'A') &&
                             nameLen > 7 &&
                             (fileName[0] == 'b' || fileName[0] == 'B') &&
                             (fileName[1] == 'g' || fileName[1] == 'G') &&
                             (fileName[2] == 'm' || fileName[2] == 'M') &&
                             (fileName.EndsWith(".cpk", StringComparison.OrdinalIgnoreCase) ||
                              fileName.EndsWith(".awb", StringComparison.OrdinalIgnoreCase) ||
                              fileName.EndsWith(".hca", StringComparison.OrdinalIgnoreCase)))
                    {
                        fullPath = string.Concat(dir, "\\", fileName);
                        if (!_filePathMap.ContainsKey(fileName))
                            _filePathMap[fileName] = fullPath;
                        _discoveredBgmFiles.Add(fullPath);
                    }
                });

                AgaDebugLog.Info("Scan", $"Flat scan of '{normRoot}': {totalFilesScanned} total files -> {_discoveredBundles.Count} bundles, {_discoveredBgmFiles.Count} BGM files.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AgaViewer] Recursive file scan warning in {_assetDir}: {ex.Message}");
            }
        }

        private static bool LooksLikeExtensionlessBundle(string fileName, string fullPath)
        {
            if (string.IsNullOrEmpty(fileName) || fileName.IndexOf('.') >= 0)
                return false;
            // Fast filter: only probe extensionless files with plausible bundle lengths (MD5 32-char or named bundles)
            if (fileName.Length < 4) return false;
            try
            {
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < 48) return false;
                    byte[] hdr = new byte[40];
                    int r = fs.Read(hdr, 0, hdr.Length);
                    if (r < 12) return false;
                    // Plain UnityFS / UnityRaw / UnityWeb
                    if (hdr[0] == 'U' && hdr[1] == 'n' && hdr[2] == 'i' && hdr[3] == 't' && hdr[4] == 'y' &&
                        (hdr[5] == 'F' || hdr[5] == 'R' || hdr[5] == 'W'))
                        return true;
                    // AGA encrypted with 32-byte CRC32 prefix
                    if (r >= 38 && hdr[0] == 'C' && hdr[1] == 'R' && hdr[2] == 'C' && hdr[3] == '3' && hdr[4] == '2' &&
                        hdr[32] == 'U' && hdr[33] == 'n' && hdr[34] == 'i' && hdr[35] == 't' && hdr[36] == 'y')
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static string NormalizeSubfolderDir(string relDir)
        {
            if (string.IsNullOrEmpty(relDir)) return string.Empty;
            string lower = relDir.Replace('\\', '/').ToLowerInvariant().Trim('/');
            int hdIdx = lower.LastIndexOf("/hd/", StringComparison.Ordinal);
            if (hdIdx >= 0) return lower.Substring(hdIdx + 1);
            if (lower.StartsWith("hd/", StringComparison.Ordinal) || lower == "hd") return lower;
            if (lower.EndsWith("/hd", StringComparison.Ordinal)) return "hd";

            int jpIdx = lower.LastIndexOf("/jp/", StringComparison.Ordinal);
            if (jpIdx >= 0) return lower.Substring(jpIdx + 1);
            if (lower.StartsWith("jp/", StringComparison.Ordinal) || lower == "jp") return lower;
            if (lower.EndsWith("/jp", StringComparison.Ordinal)) return "jp";
            return lower;
        }

        public string GetFullPath(string fileName)
        {
            if (string.IsNullOrEmpty(fileName))
                return string.Empty;
            if (Path.IsPathRooted(fileName))
                return fileName;
            if (_filePathMap.TryGetValue(fileName, out string mapped))
                return mapped;
            return Path.Combine(_assetDir, fileName);
        }

        public bool Exists(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            if (_filePathMap.ContainsKey(fileName)) return true;
            return File.Exists(GetFullPath(fileName));
        }

        /// <summary>
        /// Preloads all 302 compiled game shaders from hd/710d3024d07c7fd30c57bb187e64e9ec.unity3d.
        /// </summary>
        public IEnumerator LoadShadersAsync(Action<string> onStatus = null)
        {
            // AGA's bundled shaders (710d3024...) are compiled ONLY for OpenGLCore (#version 150, no DXBC/SPIR-V).
            // On DX11/DX12/Vulkan FindShader() exclusively uses our native HLSL ports in Assets/Shaders/, so
            // skipping the OpenGLCore shader bundle avoids ~300 unsupported-shader GPU errors, RAM, and startup I/O.
            bool isOpenGLCore = SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.OpenGLCore;
            if (isOpenGLCore && Exists(ShaderBundleFileName))
            {
                onStatus?.Invoke("Loading compiled game shaders...");
                AssetBundle bundle = null;
                yield return LoadBundleAsync(ShaderBundleFileName, persistent: true, b => bundle = b);

                if (bundle != null)
                {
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
                }
            }
            else if (isOpenGLCore)
            {
                Debug.LogWarning($"[AgaViewer] Shader bundle not found: {ShaderBundleFileName}");
            }
            else
            {
                AgaDebugLog.Info("Shaders", $"Skipped OpenGLCore-only game shader bundle on {SystemInfo.graphicsDeviceType}; using native HLSL ports.");
            }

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
            string cacheKey = shaderName ?? string.Empty;
            if (_resolvedShaderCache.TryGetValue(cacheKey, out Shader cached) && cached != null)
                return cached;

            // AGA's bundled shaders (710d3024...) are compiled ONLY for OpenGLCore (#version 150, no DXBC).
            // Use the raw compiled game shader when Unity runs on OpenGLCore; otherwise use our HLSL ports
            // in Assets/Shaders/ which work natively on DX11, DX12, OpenGLCore, and Vulkan.
            bool isOpenGLCore = SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.OpenGLCore;

            Shader resolved = null;
            if (isOpenGLCore && !string.IsNullOrEmpty(shaderName) &&
                _shaders.TryGetValue(shaderName, out Shader nativeSh) && nativeSh != null && nativeSh.isSupported)
            {
                resolved = nativeSh;
            }

            if (resolved == null)
                resolved = FindCompatShader(shaderName);

            if (resolved == null && !string.IsNullOrEmpty(shaderName))
            {
                Shader builtIn = Shader.Find(shaderName);
                if (builtIn != null && builtIn.isSupported)
                    resolved = builtIn;
            }

            if (resolved == null)
                resolved = Shader.Find("AgaViewer/Alice_Toon_Line_01_Home") ?? Shader.Find("Standard");

            if (resolved != null)
                _resolvedShaderCache[cacheKey] = resolved;
            return resolved;
        }

        /// <summary>
        /// Game shaders that are full-screen post effects or blit helpers (glitch/noise wipes, feedback blur,
        /// screen overlays, loading spinners, colour correction, bloom, copy/nothing). They only make sense as
        /// camera image effects; when one sits on a scene renderer, no port can draw it correctly and it shows up
        /// as a solid quad, so callers should disable that renderer.
        /// </summary>
        public static bool IsScreenSpaceFxShader(string shaderName)
        {
            if (string.IsNullOrEmpty(shaderName)) return false;
            string s = shaderName;
            bool Has(string t) => s.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0;
            bool Starts(string t) => s.StartsWith(t, StringComparison.OrdinalIgnoreCase);
            bool Is(string t) => string.Equals(s, t, StringComparison.OrdinalIgnoreCase);
            return Has("PostFx") || Has("PostFilter") ||
                   Starts("Common/Glitch/") ||
                   Has("FeedbackBlur") || Has("ForceScreenOverlay") || Has("LoadingEffect/") ||
                   Starts("FullScreenBlur/") || Starts("ColorCorrection/") || Starts("Hidden/Kino/") ||
                   Has("MonitorFadeFx") || Has("GradWipeFx") ||
                   Is("Common/CrtFx") || Is("Pyd/Copy") || Is("Pyd/Nothing");
            // Not Alice/UniversalFade: the bg1_* stages are textured backdrop planes drawn with it.
        }

        public static Shader FindCompatShader(string shaderName)
        {
            if (string.IsNullOrEmpty(shaderName))
                return Shader.Find("AgaViewer/Alice_Toon_Line_01_Home");

            if (shaderName.IndexOf("Eyebrows", StringComparison.OrdinalIgnoreCase) >= 0)
                return Shader.Find("AgaViewer/Alice_Toon_Line_01_Eyebrows");

            if (shaderName.IndexOf("SimpleGlasses", StringComparison.OrdinalIgnoreCase) >= 0)
                return Shader.Find("AgaViewer/SimpleGlasses");

            if (shaderName.IndexOf("FX_Standard", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("eff_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Particle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                // Game particle/trail/aura/hologram shaders that don't say "Particle" (Common/SparkPtcl,
                // SmokePtcl, ShellPtcl, TrailEx, SimpleAura, SFHolo3D). Without this they fell through to the
                // opaque character toon shader and drew as solid outlined quads.
                shaderName.IndexOf("Ptcl", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Trail", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Aura", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Holo", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Additive", StringComparison.OrdinalIgnoreCase) >= 0)
                return Shader.Find("AgaViewer/Alice_FX_Standard") ?? Shader.Find("AgaViewer/Alice_Map_Transparent");

            // See-through world surfaces (Common/Water/*, caustics, glass) must stay alpha-blended.
            if (shaderName.IndexOf("Water", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Caustics", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Glass", StringComparison.OrdinalIgnoreCase) >= 0 && shaderName.IndexOf("SimpleGlasses", StringComparison.OrdinalIgnoreCase) < 0)
                return Shader.Find("AgaViewer/Alice_Map_Transparent");

            if (shaderName.IndexOf("Map_Transparent", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("SpaceBox", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Projector", StringComparison.OrdinalIgnoreCase) >= 0)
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

            // Remaining game world shaders (Common/TokyoMap/*, Planet/*, Lava/*, VColony/*, PlateCRT, FarAwayView...)
            // are stage geometry, not characters: use the opaque map port instead of the outlined toon shader.
            if (shaderName.StartsWith("Common/", StringComparison.OrdinalIgnoreCase))
                return Shader.Find("AgaViewer/Alice_Map_01");

            return null;
        }

        /// <summary>
        /// Kicks off an async AssetBundle load immediately (non-blocking) so multiple bundles
        /// (e.g. Body + Face + Hair) can stream & decompress concurrently on Unity's worker threads.
        /// </summary>
        public bool TryGetCorruptReason(string fileName, out string reason)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                reason = null;
                return false;
            }
            return _corruptBundles.TryGetValue(fileName, out reason);
        }

        public void PrefetchBundle(string fileName, bool persistent = false)
        {
            if (string.IsNullOrEmpty(fileName)) return;
            if (_loaded.TryGetValue(fileName, out LoadedBundle existing) && existing.Bundle != null)
            {
                existing.LastUsedTick = ++_lruClock;
                if (persistent) existing.Persistent = true;
                return;
            }
            if (_inFlight.TryGetValue(fileName, out PendingBundle pend))
            {
                if (persistent) pend.Persistent = true;
                return;
            }

            string fullPath = GetFullPath(fileName);
            if (!File.Exists(fullPath))
                return;

            if (_corruptBundles.ContainsKey(fileName))
                return;

            if (!_validatedBundles.Contains(fileName))
            {
                if (!UnityFsContainerPeeker.ValidateBundleIntegrity(fullPath, out string corruptErr))
                {
                    _corruptBundles[fileName] = corruptErr;
                    Debug.LogError($"[AgaViewer] Skipping corrupt AssetBundle '{fileName}' ({corruptErr}) to prevent Unity crash. Delete this file and re-download it.");
                    AgaDebugLog.Error("Bundle", $"Corrupt AssetBundle '{fileName}': {corruptErr}");
                    return;
                }
                _validatedBundles.Add(fileName);
            }

            AssetBundleEncStream stream = null;
            try
            {
                stream = new AssetBundleEncStream(fullPath);
                var req = AssetBundle.LoadFromStreamAsync(stream);
                _inFlight[fileName] = new PendingBundle
                {
                    Request = req,
                    Stream = stream,
                    Persistent = persistent
                };
            }
            catch (Exception ex)
            {
                Debug.LogError($"[AgaViewer] Failed opening bundle {fileName}: {ex.Message}");
                stream?.Dispose();
            }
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
                existing.LastUsedTick = ++_lruClock;
                if (persistent)
                    existing.Persistent = true;
                onLoaded?.Invoke(existing.Bundle);
                yield break;
            }

            if (!_inFlight.ContainsKey(fileName))
                PrefetchBundle(fileName, persistent);

            if (!_inFlight.TryGetValue(fileName, out PendingBundle pending))
            {
                if (!_corruptBundles.ContainsKey(fileName))
                    Debug.LogWarning($"[AgaViewer] Bundle missing on disk: {GetFullPath(fileName)}");
                onLoaded?.Invoke(null);
                yield break;
            }

            if (persistent)
                pending.Persistent = true;

            yield return pending.Request;

            // Another coroutine waiting on the same bundle may have already finalized it
            if (_loaded.TryGetValue(fileName, out LoadedBundle finalized) && finalized.Bundle != null)
            {
                finalized.LastUsedTick = ++_lruClock;
                onLoaded?.Invoke(finalized.Bundle);
                yield break;
            }

            _inFlight.Remove(fileName);

            if (pending.Request.assetBundle == null)
            {
                Debug.LogWarning($"[AgaViewer] AssetBundle.LoadFromStreamAsync returned null for {fileName}");
                pending.Stream?.Dispose();
                onLoaded?.Invoke(null);
                yield break;
            }

            _loaded[fileName] = new LoadedBundle
            {
                Bundle = pending.Request.assetBundle,
                Stream = pending.Stream,
                Persistent = pending.Persistent,
                LastUsedTick = ++_lruClock
            };

            TrimNonPersistentCache();
            onLoaded?.Invoke(pending.Request.assetBundle);
        }

        private void TrimNonPersistentCache()
        {
            if (_loaded.Count <= MaxNonPersistentBundles)
                return;

            int nonPersistCount = 0;
            foreach (var kv in _loaded)
                if (!kv.Value.Persistent) nonPersistCount++;

            while (nonPersistCount > MaxNonPersistentBundles)
            {
                string oldestKey = null;
                long oldestTick = long.MaxValue;
                foreach (var kv in _loaded)
                {
                    if (!kv.Value.Persistent && kv.Value.LastUsedTick < oldestTick)
                    {
                        oldestTick = kv.Value.LastUsedTick;
                        oldestKey = kv.Key;
                    }
                }
                if (oldestKey == null) break;
                // Unload(false) keeps instantiated meshes/textures alive while freeing stream handles & bundle headers
                UnloadBundle(oldestKey, unloadAllLoadedObjects: false);
                nonPersistCount--;
                _evictedSinceGc++;
            }

            // Periodically reclaim orphaned textures/meshes/clips in VRAM & RAM after repeated swaps
            if (_evictedSinceGc >= 8 && (_pendingUnloadOp == null || _pendingUnloadOp.isDone))
            {
                _evictedSinceGc = 0;
                _pendingUnloadOp = Resources.UnloadUnusedAssets();
            }
        }

        private static string[] PeekAssetNamesUnityFallback(string fullPath)
        {
            if (!UnityFsContainerPeeker.ValidateBundleIntegrity(fullPath, out string corruptErr))
            {
                Debug.LogWarning($"[AgaViewer] Skipping corrupt AssetBundle during peek '{Path.GetFileName(fullPath)}' ({corruptErr}).");
                return Array.Empty<string>();
            }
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

        /// <summary>
        /// Multi-threaded batch peeker: inspects thousands of UnityFS bundles in parallel across all
        /// CPU cores in pure C# (50-100x faster than main-thread AssetBundle.LoadFromStream) while
        /// keeping the UI responsive, with automatic Unity fallback for any LZMA/unusual bundles.
        /// </summary>
        public IEnumerator PeekAssetNamesBatchAsync(
            IReadOnlyList<string> fileNames,
            Action<int, int> onProgress,
            Action<Dictionary<string, string[]>> onComplete,
            Dictionary<string, bool> dummyFlagsOut = null)
        {
            var result = new Dictionary<string, string[]>(fileNames.Count, StringComparer.OrdinalIgnoreCase);
            if (fileNames == null || fileNames.Count == 0)
            {
                onComplete?.Invoke(result);
                yield break;
            }

            var workKeys = new List<string>(fileNames.Count);
            var workPaths = new List<string>(fileNames.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < fileNames.Count; i++)
            {
                string fn = fileNames[i];
                if (string.IsNullOrEmpty(fn) || !seen.Add(fn)) continue;

                if (_loaded.TryGetValue(fn, out LoadedBundle existing) && existing.Bundle != null)
                {
                    result[fn] = existing.Bundle.GetAllAssetNames();
                    continue;
                }

                if (_filePathMap.TryGetValue(fn, out string mappedPath))
                {
                    workKeys.Add(fn);
                    workPaths.Add(mappedPath);
                }
                else
                {
                    string fullPath = GetFullPath(fn);
                    if (File.Exists(fullPath))
                    {
                        workKeys.Add(fn);
                        workPaths.Add(fullPath);
                    }
                    else
                    {
                        result[fn] = Array.Empty<string>();
                    }
                }
            }

            int total = workKeys.Count;
            if (total == 0)
            {
                onComplete?.Invoke(result);
                yield break;
            }

            string[][] rawOut = new string[total][];
            bool[] dummyOut = dummyFlagsOut != null ? new bool[total] : null;
            int doneCount = 0;

            Task bgTask = Task.Run(() =>
            {
                Parallel.For(0, total, idx =>
                {
                    if (dummyOut != null)
                        rawOut[idx] = UnityFsContainerPeeker.TryPeekContainerPaths(workPaths[idx], out dummyOut[idx]);
                    else
                        rawOut[idx] = UnityFsContainerPeeker.TryPeekContainerPaths(workPaths[idx]);
                    Interlocked.Increment(ref doneCount);
                });
            });

            while (!bgTask.IsCompleted)
            {
                onProgress?.Invoke(Volatile.Read(ref doneCount), total);
                yield return null;
            }

            onProgress?.Invoke(total, total);

            // Collect results and run Unity fallback only for any rare unsupported (e.g. LZMA) bundles
            int fallbackCount = 0;
            for (int i = 0; i < total; i++)
            {
                if (rawOut[i] != null)
                {
                    result[workKeys[i]] = rawOut[i];
                    if (dummyOut != null && dummyOut[i])
                        dummyFlagsOut[workKeys[i]] = true;
                }
                else
                {
                    result[workKeys[i]] = PeekAssetNamesUnityFallback(workPaths[i]);
                    fallbackCount++;
                    if ((fallbackCount & 7) == 0)
                        yield return null;
                }
            }

            AgaDebugLog.Info("FastPeek", $"Parallel-peeked {total} bundles (pure C# fast path={total - fallbackCount}, Unity fallback={fallbackCount}).");
            onComplete?.Invoke(result);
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

        public void Dispose()
        {
            var keys = new List<string>(_loaded.Keys);
            foreach (string key in keys)
            {
                UnloadBundle(key, true);
            }
            foreach (var pending in _inFlight.Values)
            {
                pending.Stream?.Dispose();
            }
            _inFlight.Clear();
            _shaders.Clear();
            _resolvedShaderCache.Clear();
            _validatedBundles.Clear();
            _corruptBundles.Clear();
        }
    }
}
