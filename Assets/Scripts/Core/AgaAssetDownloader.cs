using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace AgaViewer.Core
{
    public enum MissingAssetCategory
    {
        ViewerAll = 0,     // Parts + Clips + VFX + Stages + BGM (everything AgaViewer uses)
        Parts = 1,         // hd/avatar/parts
        Clips = 2,         // hd/avatar/clips, hd/avatar/cutdemo
        Effects = 3,       // hd/effect, hd/avatar/dynamiceffect
        Stages = 4,        // hd/home/stage, hd/stage, hd/home/bg, dresser, gacha, gpup, photo
        Bgm = 5,           // hd/sound (.cpk from common-ext)
        Everything = 6     // 100% of common.<rev> + common-ext.<rev> (all game assets)
    }

    /// <summary>
    /// Downloads missing Alice Gear Aegis DMM PC assets from a user-configured CDN base URL
    /// (or local/network mirror folder) directly into the DMM cache directory.
    /// Supports both category/full missing-asset sync and single-actress selective download
    /// using UnityFsContainerPeeker + HTTP Range header peeking with persistent local caching.
    /// </summary>
    public sealed class AgaAssetDownloader : IDisposable
    {
        public const string DefaultCdnBaseUrl = "https://i-cf.alice.colopl.jp/common/pc";
        // Internal (rev/) assets - the rev.<n> manifest and the jp/assets/scene bundles it
        // lists (incl. the master-table bundle) - live under /rev/<platform>/, not /common/.
        public const string DefaultCdnInternalBaseUrl = "https://i-cf.alice.colopl.jp/rev/pc";
        public const int KnownBaselineManifestRevision = 34349;
        private const string CdnUrlPrefKey = "AgaDownloaderCdnUrl";
        private static readonly string RemoteMapCachePath = Path.Combine(Application.persistentDataPath, "aga_remote_bundle_map_v2.bin");
        private static readonly string LegacyRemoteMapCachePath = Path.Combine(Application.persistentDataPath, "aga_remote_bundle_map_v1.json");
        private const uint RemoteMapMagic = 0x4D524741u; // "AGRM"
        private const int RemoteMapVersion = 2;
        private readonly object _remoteMapSaveLock = new object();
        private long _lastRemoteMapSaveUtcTicks;

        public sealed class ManifestCheckResult
        {
            public bool Ok;
            public bool HasUpdate;
            public int LocalRevision;
            public int LatestRevision;
            public long CommonSizeBytes;
            public long CommonExtSizeBytes;
            public bool HasCommonExt;
            // Latest rev.<n> (internal manifest listing jp/assets/scene bundles) found on the
            // source; its revision is independent of the common.<rev> numbering. 0 = none found.
            public int RevRevision;
            public long RevSizeBytes;
            public bool HasRevManifest;
            public DateTimeOffset? LastModifiedUtc;
            public string Message = string.Empty;
        }

        public sealed class MissingScanSummary
        {
            public string CommonManifestName = string.Empty;
            public string CommonExtManifestName = string.Empty;
            public string Revision = string.Empty;

            public int CachedTotalCount;
            public long CachedTotalBytes;
            public int FullTotalCount;
            public long FullTotalBytes;

            public int CachedViewerCount;
            public long CachedViewerBytes;
            public int FullViewerCount;
            public long FullViewerBytes;

            public readonly Dictionary<MissingAssetCategory, List<ManifestReader.ManifestEntry>> ByCategory =
                new Dictionary<MissingAssetCategory, List<ManifestReader.ManifestEntry>>();
            public readonly Dictionary<MissingAssetCategory, long> BytesByCategory =
                new Dictionary<MissingAssetCategory, long>();
            public readonly Dictionary<MissingAssetCategory, long> CachedBytesByCategory =
                new Dictionary<MissingAssetCategory, long>();
            public readonly Dictionary<MissingAssetCategory, long> FullBytesByCategory =
                new Dictionary<MissingAssetCategory, long>();

            public MissingScanSummary()
            {
                foreach (MissingAssetCategory c in Enum.GetValues(typeof(MissingAssetCategory)))
                {
                    ByCategory[c] = new List<ManifestReader.ManifestEntry>();
                    BytesByCategory[c] = 0;
                    CachedBytesByCategory[c] = 0;
                    FullBytesByCategory[c] = 0;
                }
            }
        }

        [Serializable]
        private sealed class RemoteMapEntry
        {
            public string fileName;
            public string[] stems;
        }

        [Serializable]
        private sealed class RemoteMapFile
        {
            public List<RemoteMapEntry> entries = new List<RemoteMapEntry>();
        }

        private readonly HttpClient _http;
        private CancellationTokenSource _cts;
        private readonly ConcurrentDictionary<string, string[]> _remoteStemMap =
            new ConcurrentDictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        private bool _remoteMapLoaded;

        public bool IsRunning { get; private set; }
        public string StatusMessage { get; private set; } = "Idle";
        // Updated concurrently by parallel download tasks: always use Interlocked on the backing fields.
        private int _completedCount;
        private int _failedCount;
        private long _bytesDownloaded;
        public int CompletedCount { get => Volatile.Read(ref _completedCount); private set => Volatile.Write(ref _completedCount, value); }
        public int FailedCount { get => Volatile.Read(ref _failedCount); private set => Volatile.Write(ref _failedCount, value); }
        public int TotalCount { get; private set; }
        public long BytesDownloaded { get => Interlocked.Read(ref _bytesDownloaded); private set => Interlocked.Exchange(ref _bytesDownloaded, value); }
        public long TotalBytes { get; private set; }
        public float Progress => TotalCount > 0 ? Mathf.Clamp01((float)(CompletedCount + FailedCount) / TotalCount) : 0f;

        public AgaAssetDownloader()
        {
            try { ServicePointManager.DefaultConnectionLimit = 32; } catch { }
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("AGA");
        }

        public static string LoadSavedSourceUrl()
        {
            string saved = PlayerPrefs.GetString(CdnUrlPrefKey, string.Empty);
            if (!string.IsNullOrWhiteSpace(saved))
                return saved.Trim();

            try
            {
                string exeDir = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string cfg = Path.Combine(exeDir, "cdn_url.txt");
                if (File.Exists(cfg))
                {
                    string txt = File.ReadAllText(cfg).Trim();
                    if (!string.IsNullOrWhiteSpace(txt)) return txt;
                }
            }
            catch { }
            return DefaultCdnBaseUrl;
        }

        public static void SaveSourceUrl(string urlOrFolder)
        {
            string clean = (urlOrFolder ?? string.Empty).Trim().Trim('"');
            PlayerPrefs.SetString(CdnUrlPrefKey, clean);
            PlayerPrefs.Save();
        }

        public static bool IsViewerDirectory(string dir, out MissingAssetCategory bucket)
        {
            bucket = MissingAssetCategory.Everything;
            if (string.IsNullOrEmpty(dir)) return false;
            string d = dir.Replace('\\', '/').Trim('/').ToLowerInvariant();

            if (d == "hd/avatar/parts")
            {
                bucket = MissingAssetCategory.Parts;
                return true;
            }
            if (d == "hd/avatar/clips" || d == "hd/avatar/cutdemo")
            {
                bucket = MissingAssetCategory.Clips;
                return true;
            }
            if (d == "hd/effect" || d == "hd/avatar/dynamiceffect")
            {
                bucket = MissingAssetCategory.Effects;
                return true;
            }
            if (d == "hd/home/stage" || d == "hd/home/bg" || d == "hd/home/dresser" ||
                d == "hd/stage" || d == "hd/gacha" || d == "hd/gpup" ||
                d == "hd/photo/stage" || d == "hd/invasion/stage" ||
                d == "hd/quest/frontierbg" || d == "hd/enigma/bg")
            {
                bucket = MissingAssetCategory.Stages;
                return true;
            }
            if (d == "hd/sound")
            {
                bucket = MissingAssetCategory.Bgm;
                return true;
            }
            return false;
        }

        /// <summary>
        /// A cached file only counts as up to date when its size matches the manifest entry.
        /// Bundle filenames are stable across revisions while content (hash + size) changes
        /// underneath them, so presence alone would keep stale files forever (e.g. a costume
        /// bundle that shipped as a placeholder model in one revision and the real model in
        /// the next). On-disk .unity3d files carry a 32-byte CRC32 header on top of the
        /// manifest (CDN) size; raw CDN/mirror copies have no header, so both are accepted.
        /// </summary>
        private static bool IsCachedFileCurrent(long diskSize, ManifestReader.ManifestEntry entry)
        {
            if (diskSize <= 0) return false;
            if (entry.Size <= 0) return true;
            if (diskSize == entry.Size) return true;
            if (entry.FileName.EndsWith(".unity3d", StringComparison.OrdinalIgnoreCase) && diskSize == entry.Size + 32)
                return true;
            return false;
        }

        public static MissingScanSummary ScanMissingAssets(string assetDir)
        {
            var summary = new MissingScanSummary();
            if (string.IsNullOrEmpty(assetDir) || !Directory.Exists(assetDir))
                return summary;

            ManifestReader.FindLatestManifestFiles(assetDir, out string commonPath, out string extPath, out string revPath);
            summary.CommonManifestName = commonPath != null ? Path.GetFileName(commonPath) : string.Empty;
            summary.CommonExtManifestName = extPath != null ? Path.GetFileName(extPath) : string.Empty;
            summary.Revision = ManifestReader.ExtractRevision(commonPath ?? extPath);

            // Run fast Win32 LARGE_FETCH directory scan (zero FileInfo allocations)
            // and all manifest decrypt/parse passes concurrently across CPU cores.
            var localSizes = new Dictionary<string, long>(32768, StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<ManifestReader.ManifestEntry> commonEntries = null;
            IReadOnlyList<ManifestReader.ManifestEntry> extEntries = null;
            IReadOnlyList<ManifestReader.ManifestEntry> revEntries = null;

            Parallel.Invoke(
                () =>
                {
                    try
                    {
                        AssetBundleManager.EnumerateAllFilesWithSize(assetDir, (fileName, dir, len, inRoot) =>
                        {
                            if (len > 0)
                                localSizes[fileName] = len;
                        });
                    }
                    catch { }
                },
                () =>
                {
                    if (!string.IsNullOrEmpty(commonPath))
                    {
                        try { commonEntries = ManifestReader.ParseAllEntriesReadOnly(commonPath); } catch { }
                    }
                },
                () =>
                {
                    if (!string.IsNullOrEmpty(extPath))
                    {
                        try { extEntries = ManifestReader.ParseAllEntriesReadOnly(extPath); } catch { }
                    }
                },
                () =>
                {
                    if (!string.IsNullOrEmpty(revPath))
                    {
                        try { revEntries = ManifestReader.ParseAllEntriesReadOnly(revPath); } catch { }
                    }
                });

            var entryLists = new[] { commonEntries, extEntries, revEntries };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int listIdx = 0; listIdx < entryLists.Length; listIdx++)
            {
                var list = entryLists[listIdx];
                if (list == null) continue;
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (string.IsNullOrEmpty(e.FileName) || !seen.Add(e.FileName))
                        continue;

                    bool isCached = localSizes.TryGetValue(e.FileName, out long diskSize) && IsCachedFileCurrent(diskSize, e);
                    long entrySize = e.Size > 0 ? e.Size : diskSize;

                    summary.FullTotalCount++;
                    summary.FullTotalBytes += entrySize;
                    summary.FullBytesByCategory[MissingAssetCategory.Everything] += entrySize;

                    if (isCached)
                    {
                        summary.CachedTotalCount++;
                        summary.CachedTotalBytes += entrySize;
                        summary.CachedBytesByCategory[MissingAssetCategory.Everything] += entrySize;
                    }
                    else
                    {
                        summary.ByCategory[MissingAssetCategory.Everything].Add(e);
                        summary.BytesByCategory[MissingAssetCategory.Everything] += entrySize;
                    }

                    if (IsViewerDirectory(e.Directory, out var bucket))
                    {
                        if (bucket == MissingAssetCategory.Bgm && !e.FileName.EndsWith(".cpk", StringComparison.OrdinalIgnoreCase))
                            continue;

                        summary.FullViewerCount++;
                        summary.FullViewerBytes += entrySize;
                        summary.FullBytesByCategory[bucket] += entrySize;
                        summary.FullBytesByCategory[MissingAssetCategory.ViewerAll] += entrySize;

                        if (isCached)
                        {
                            summary.CachedViewerCount++;
                            summary.CachedViewerBytes += entrySize;
                            summary.CachedBytesByCategory[bucket] += entrySize;
                            summary.CachedBytesByCategory[MissingAssetCategory.ViewerAll] += entrySize;
                        }
                        else
                        {
                            summary.ByCategory[bucket].Add(e);
                            summary.BytesByCategory[bucket] += entrySize;
                            summary.ByCategory[MissingAssetCategory.ViewerAll].Add(e);
                            summary.BytesByCategory[MissingAssetCategory.ViewerAll] += entrySize;
                        }
                    }

                    // rev-manifest scene bundles (incl. the master-table bundle) are viewer-critical:
                    // count them under ViewerAll so a normal sync keeps the tables current.
                    if (string.Equals(e.Directory, "jp/assets/scene", StringComparison.OrdinalIgnoreCase))
                    {
                        summary.FullViewerCount++;
                        summary.FullViewerBytes += entrySize;
                        summary.FullBytesByCategory[MissingAssetCategory.ViewerAll] += entrySize;
                        if (isCached)
                        {
                            summary.CachedViewerCount++;
                            summary.CachedViewerBytes += entrySize;
                            summary.CachedBytesByCategory[MissingAssetCategory.ViewerAll] += entrySize;
                        }
                        else
                        {
                            summary.ByCategory[MissingAssetCategory.ViewerAll].Add(e);
                            summary.BytesByCategory[MissingAssetCategory.ViewerAll] += entrySize;
                        }
                    }
                }
            }

            return summary;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024L * 1024L)
                return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
            return $"{bytes / (1024.0 * 1024.0):F0} MB";
        }

        public static string BuildEntryUrl(string sourceTemplate, ManifestReader.ManifestEntry entry, string revision)
        {
            string src = (sourceTemplate ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(src)) src = DefaultCdnBaseUrl;

            if (src.Contains("{key}") || src.Contains("{file}") || src.Contains("{dir}") || src.Contains("{hash}") || src.Contains("{rev}") || src.Contains("{crc}"))
            {
                return src
                    .Replace("{key}", entry.Key)
                    .Replace("{dir}", entry.Directory)
                    .Replace("{file}", entry.FileName)
                    .Replace("{hash}", entry.Hash ?? string.Empty)
                    .Replace("{crc}", entry.Crc.ToString())
                    .Replace("{rev}", revision ?? string.Empty);
            }

            // Native COLOPL PC CDN format (verified against i-cf.alice.colopl.jp/common/pc):
            //   enc == 1 (.unity3d): {base}/{key}.{hash}.e?h={hash}
            //   enc == 0 (.cpk/etc): {base}/{key}.{crc_or_hash}?h={hash}
            // jp/assets/scene bundles are internal (rev/) assets: the game client builds their
            // URL under the rev root instead of the common root (IO.Loader.getBaseUrl +
            // IO.AssetPathConverterBase.convertManifestAssetBundlePath in Assembly-CSharp.dll:
            // "{AssetHostName}/{InternalAssetPath=rev/}{Platform}/{key}.{hash}.e"), i.e.
            // https://i-cf.alice.colopl.jp/rev/pc/jp/assets/scene/<file>.<hash>.e?h=<hash>
            // (HEAD-verified against rev.34325: sizes match the manifest exactly).
            string baseClean = src.TrimEnd('/');
            if (string.Equals(entry.Directory, "jp/assets/scene", StringComparison.OrdinalIgnoreCase))
                baseClean = BuildInternalBaseUrl(src).TrimEnd('/');
            string keyClean = entry.Key.TrimStart('/');
            string h = string.IsNullOrEmpty(entry.Hash) ? "0" : entry.Hash;

            if (entry.EncType == 1)
                return $"{baseClean}/{keyClean}.{h}.e?h={h}";

            string verToken = (h == "0" && entry.Crc != 0) ? entry.Crc.ToString() : h;
            return $"{baseClean}/{keyClean}.{verToken}?h={h}";
        }

        public static string BuildManifestUrl(string sourceTemplate, string manifestFileName)
        {
            string src = (sourceTemplate ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(src)) src = DefaultCdnBaseUrl;

            if (src.Contains("{file}") || src.Contains("{key}"))
            {
                return src
                    .Replace("{file}", manifestFileName)
                    .Replace("{key}", manifestFileName)
                    .Replace("{dir}", string.Empty)
                    .Replace("{hash}", string.Empty)
                    .Replace("{crc}", string.Empty)
                    .Replace("{rev}", string.Empty);
            }

            return $"{src.TrimEnd('/')}/{manifestFileName}";
        }

        /// <summary>
        /// Derives the internal (rev/) base URL from a common (/common/&lt;platform&gt;) CDN base:
        /// https://i-cf.alice.colopl.jp/common/pc -&gt; https://i-cf.alice.colopl.jp/rev/pc.
        /// Template sources and bases without a /common/ segment are returned unchanged.
        /// </summary>
        public static string BuildInternalBaseUrl(string sourceTemplate)
        {
            string src = (sourceTemplate ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(src)) src = DefaultCdnBaseUrl;

            if (src.Contains("{key}") || src.Contains("{file}") || src.Contains("{dir}") || src.Contains("{hash}") || src.Contains("{rev}") || src.Contains("{crc}"))
                return src.TrimEnd('/');

            string clean = src.TrimEnd('/');
            const string commonSeg = "/common/";
            int idx = clean.IndexOf(commonSeg, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
                return clean.Substring(0, idx) + "/rev/" + clean.Substring(idx + commonSeg.Length);
            return clean;
        }

        /// <summary>
        /// URL of a rev.&lt;n&gt; manifest: {internalBase}/rev.&lt;n&gt;
        /// (HEAD-verified: https://i-cf.alice.colopl.jp/rev/pc/rev.34325 returns the exact
        /// 560-byte manifest the game client keeps locally).
        /// </summary>
        public static string BuildRevManifestUrl(string sourceTemplate, string revFileName)
        {
            string src = (sourceTemplate ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(src)) src = DefaultCdnBaseUrl;

            if (src.Contains("{file}") || src.Contains("{key}"))
                return BuildManifestUrl(src, revFileName);

            return $"{BuildInternalBaseUrl(src).TrimEnd('/')}/{revFileName}";
        }

        /// <summary>
        /// Builds the exact 32-byte ASCII CRC32 header expected by the official DMM PC Alice Gear Aegis client:
        /// "CRC32" + encFlag ('1'/'0') + 26-digit zero-padded decimal CRC32.
        /// </summary>
        private static byte[] BuildDmmCrcHeader(ManifestReader.ManifestEntry entry)
        {
            char encChar = entry.EncType == 1 ? '1' : '0';
            string header = "CRC32" + encChar + entry.Crc.ToString().PadLeft(26, '0');
            return System.Text.Encoding.ASCII.GetBytes(header);
        }

        public static bool IsLocalMirrorFolder(string source)
        {
            if (string.IsNullOrWhiteSpace(source)) return false;
            string s = source.Trim().Trim('"');
            if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return false;
            return Directory.Exists(s);
        }

        public async Task<(bool ok, string message)> TestSourceAsync(string source, MissingScanSummary scan)
        {
            if (string.IsNullOrWhiteSpace(source))
                return (false, "Enter a CDN Base URL (https://...) or pick a local mirror folder first.");

            if (IsLocalMirrorFolder(source))
            {
                int found = 0;
                if (scan != null && scan.ByCategory.TryGetValue(MissingAssetCategory.ViewerAll, out var list))
                {
                    string mirror = source.Trim().Trim('"');
                    int check = Math.Min(list.Count, 40);
                    for (int i = 0; i < check; i++)
                    {
                        if (FindInMirrorFolder(mirror, list[i]) != null) found++;
                    }
                    return (found > 0, found > 0
                        ? $"Mirror folder OK ({found}/{check} sampled missing bundles found)."
                        : "Folder exists, but none of the sampled missing bundles were found inside.");
                }
                return (true, "Local mirror folder exists.");
            }

            if (scan == null || !scan.ByCategory.TryGetValue(MissingAssetCategory.Parts, out var parts) || parts.Count == 0)
                return (false, "No missing bundles in manifest to test.");

            string testUrl = BuildEntryUrl(source, parts[0], scan.Revision);
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, testUrl))
                {
                    req.Headers.Range = new RangeHeaderValue(0, 1023);
                    using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead))
                    {
                        if (resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.PartialContent)
                        {
                            bool supportsRange = resp.StatusCode == HttpStatusCode.PartialContent;
                            return (true, $"Connected ({(int)resp.StatusCode} {(supportsRange ? "Range OK" : "Full GET")}) -> {testUrl}");
                        }
                        return (false, $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}) for {testUrl}");
                    }
                }
            }
            catch (Exception ex)
            {
                return (false, $"Connection failed: {ex.Message}");
            }
        }

        public void Cancel()
        {
            try { _cts?.Cancel(); } catch { }
        }

        /// <summary>
        /// Checks the configured DMM PC CDN (or local mirror folder) for the latest available
        /// common.&lt;rev&gt; / common-ext.&lt;rev&gt; manifest revision.
        /// </summary>
        public Task<ManifestCheckResult> CheckLatestManifestAsync(
            string source,
            string targetAssetDir,
            int localRevision,
            Action<ManifestCheckResult> onFinished = null)
        {
            if (IsRunning)
            {
                var busy = new ManifestCheckResult { Ok = false, Message = "Downloader is currently busy." };
                onFinished?.Invoke(busy);
                return Task.FromResult(busy);
            }

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            IsRunning = true;
            CompletedCount = 0;
            FailedCount = 0;
            TotalCount = 1;
            BytesDownloaded = 0;
            TotalBytes = 0;
            StatusMessage = "Checking for latest DMM AGA manifest...";

            return Task.Run(async () =>
            {
                try
                {
                    var res = await CheckLatestManifestInternalAsync(source, targetAssetDir, localRevision, ct);
                    StatusMessage = res.Message;
                    IsRunning = false;
                    onFinished?.Invoke(res);
                    return res;
                }
                catch (Exception ex)
                {
                    var err = new ManifestCheckResult { Ok = false, LocalRevision = localRevision, LatestRevision = localRevision, Message = $"Manifest check error: {ex.Message}" };
                    StatusMessage = err.Message;
                    IsRunning = false;
                    onFinished?.Invoke(err);
                    return err;
                }
            });
        }

        /// <summary>
        /// Downloads (or copies from local mirror) common.&lt;rev&gt; and common-ext.&lt;rev&gt; into targetAssetDir,
        /// verifying AES+GZip decryption before committing them atomically.
        /// </summary>
        public Task StartManifestUpdateAsync(
            string source,
            string targetAssetDir,
            int targetRevision,
            Action<bool, string> onFinished = null)
        {
            if (IsRunning || targetRevision <= 0)
            {
                onFinished?.Invoke(false, targetRevision <= 0 ? "Invalid target manifest revision." : "Downloader is currently busy.");
                return Task.CompletedTask;
            }

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            IsRunning = true;
            CompletedCount = 0;
            FailedCount = 0;
            TotalCount = 2;
            BytesDownloaded = 0;
            TotalBytes = 0;
            StatusMessage = $"Updating manifest to rev {targetRevision}...";

            return Task.Run(async () =>
            {
                try
                {
                    var (ok, msg) = await DownloadManifestInternalAsync(source, targetAssetDir, targetRevision, ct);
                    StatusMessage = msg;
                    IsRunning = false;
                    onFinished?.Invoke(ok, msg);
                }
                catch (Exception ex)
                {
                    string msg = $"Manifest update error: {ex.Message}";
                    StatusMessage = msg;
                    IsRunning = false;
                    onFinished?.Invoke(false, msg);
                }
            });
        }

        /// <summary>
        /// Checks for the latest DMM AGA manifest version and immediately downloads/updates it if a newer revision exists.
        /// </summary>
        public Task StartCheckAndUpdateManifestAsync(
            string source,
            string targetAssetDir,
            int localRevision,
            Action<ManifestCheckResult, bool, string> onFinished = null)
        {
            if (IsRunning)
            {
                var busy = new ManifestCheckResult { Ok = false, Message = "Downloader is currently busy." };
                onFinished?.Invoke(busy, false, busy.Message);
                return Task.CompletedTask;
            }

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            IsRunning = true;
            CompletedCount = 0;
            FailedCount = 0;
            TotalCount = 1;
            BytesDownloaded = 0;
            TotalBytes = 0;
            StatusMessage = "Checking for latest DMM AGA manifest...";

            return Task.Run(async () =>
            {
                try
                {
                    var check = await CheckLatestManifestInternalAsync(source, targetAssetDir, localRevision, ct);
                    if (!check.Ok || !check.HasUpdate || ct.IsCancellationRequested)
                    {
                        StatusMessage = check.Message;
                        IsRunning = false;
                        onFinished?.Invoke(check, false, check.Message);
                        return;
                    }

                    var (ok, msg) = await DownloadManifestInternalAsync(source, targetAssetDir, check.LatestRevision, ct);
                    if (ok)
                    {
                        check.LocalRevision = check.LatestRevision;
                        check.HasUpdate = false;
                        check.Message = msg;
                    }
                    StatusMessage = msg;
                    IsRunning = false;
                    onFinished?.Invoke(check, ok, msg);
                }
                catch (Exception ex)
                {
                    string msg = $"Manifest check/update error: {ex.Message}";
                    var err = new ManifestCheckResult { Ok = false, LocalRevision = localRevision, LatestRevision = localRevision, Message = msg };
                    StatusMessage = msg;
                    IsRunning = false;
                    onFinished?.Invoke(err, false, msg);
                }
            });
        }

        // The rev.<n> internal manifest has its own revision numbering (independent of
        // common.<rev>), so probe downward from the common revision in parallel waves and
        // stop at the first hit, taking the highest hit (e.g. with common.34393 current, the
        // latest rev manifest at or below it is rev.34392).
        private async Task<(bool exists, int rev, long size)> ProbeLatestRevManifestAsync(
            string source, int upperRevision, CancellationToken ct)
        {
            if (upperRevision <= 0) upperRevision = KnownBaselineManifestRevision;
            const int waveSize = 32;
            const int maxSpan = 512;

            for (int waveHigh = upperRevision; waveHigh >= 1 && upperRevision - waveHigh < maxSpan; waveHigh -= waveSize)
            {
                if (ct.IsCancellationRequested) return (false, 0, 0);
                int waveLow = Math.Max(1, waveHigh - waveSize + 1);
                var hits = new ConcurrentBag<(int rev, long size)>();
                var tasks = new List<Task>();
                for (int r = waveLow; r <= waveHigh; r++)
                {
                    int rev = r;
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            string url = BuildRevManifestUrl(source, "rev." + rev);
                            using (var req = new HttpRequestMessage(HttpMethod.Head, url))
                            using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct))
                            {
                                if (resp.IsSuccessStatusCode)
                                    hits.Add((rev, resp.Content?.Headers?.ContentLength ?? 0));
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch { }
                    }, ct));
                }
                try { await Task.WhenAll(tasks); }
                catch (OperationCanceledException) { return (false, 0, 0); }

                int bestRev = 0;
                long bestSize = 0;
                foreach (var hit in hits)
                {
                    if (hit.rev > bestRev) { bestRev = hit.rev; bestSize = hit.size; }
                }
                if (bestRev > 0)
                    return (true, bestRev, bestSize);
            }
            return (false, 0, 0);
        }

        private async Task<ManifestCheckResult> CheckLatestManifestInternalAsync(
            string source,
            string targetAssetDir,
            int localRevision,
            CancellationToken ct)
        {
            if (localRevision <= 0 && !string.IsNullOrEmpty(targetAssetDir) && Directory.Exists(targetAssetDir))
            {
                string localCommon = ManifestReader.FindLatestManifestFile(targetAssetDir, "common");
                if (int.TryParse(ManifestReader.ExtractRevision(localCommon), out int parsedLocal))
                    localRevision = parsedLocal;
            }

            if (string.IsNullOrWhiteSpace(source))
                source = DefaultCdnBaseUrl;

            if (IsLocalMirrorFolder(source))
            {
                string mirrorDir = source.Trim().Trim('"');
                string mirrorCommon = ManifestReader.FindLatestManifestFile(mirrorDir, "common");
                string mirrorExt = ManifestReader.FindLatestManifestFile(mirrorDir, "common-ext");
                if (string.IsNullOrEmpty(mirrorCommon) || !int.TryParse(ManifestReader.ExtractRevision(mirrorCommon), out int mirrorRev))
                {
                    return new ManifestCheckResult
                    {
                        Ok = false,
                        LocalRevision = localRevision,
                        LatestRevision = localRevision,
                        Message = "No common.<rev> manifest found in local mirror folder."
                    };
                }

                long commonSize = 0;
                DateTimeOffset? lastMod = null;
                try
                {
                    var fi = new FileInfo(mirrorCommon);
                    commonSize = fi.Length;
                    lastMod = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
                }
                catch { }

                long mirrorExtSize = 0;
                bool mirrorHasExt = false;
                string matchedExt = Path.Combine(Path.GetDirectoryName(mirrorCommon) ?? mirrorDir, "common-ext." + mirrorRev);
                if (!File.Exists(matchedExt) && !string.IsNullOrEmpty(mirrorExt) && ManifestReader.ExtractRevision(mirrorExt) == mirrorRev.ToString())
                    matchedExt = mirrorExt;
                if (File.Exists(matchedExt))
                {
                    mirrorHasExt = true;
                    try { mirrorExtSize = new FileInfo(matchedExt).Length; } catch { }
                }

                int mirrorRevManifestRev = 0;
                long mirrorRevManifestSize = 0;
                string mirrorRevManifest = ManifestReader.FindLatestManifestFile(mirrorDir, "rev");
                if (!string.IsNullOrEmpty(mirrorRevManifest) &&
                    int.TryParse(ManifestReader.ExtractRevision(mirrorRevManifest), out int parsedRevManifestRev))
                {
                    mirrorRevManifestRev = parsedRevManifestRev;
                    try { mirrorRevManifestSize = new FileInfo(mirrorRevManifest).Length; } catch { }
                }

                bool hasUpdate = mirrorRev > localRevision;
                string datePart = lastMod.HasValue ? $", {lastMod.Value.ToLocalTime():yyyy-MM-dd}" : string.Empty;
                string msg = hasUpdate
                    ? (localRevision > 0
                        ? $"Update available in mirror: rev {mirrorRev} ({FormatSize(commonSize)}{datePart}) — local is rev {localRevision}."
                        : $"Manifest found in mirror: rev {mirrorRev} ({FormatSize(commonSize)}{datePart}).")
                    : $"Manifest is up to date (rev {localRevision}, mirror has rev {mirrorRev}).";

                return new ManifestCheckResult
                {
                    Ok = true,
                    HasUpdate = hasUpdate,
                    LocalRevision = localRevision,
                    LatestRevision = Math.Max(localRevision, mirrorRev),
                    CommonSizeBytes = commonSize,
                    CommonExtSizeBytes = mirrorExtSize,
                    HasCommonExt = mirrorHasExt,
                    RevRevision = mirrorRevManifestRev,
                    RevSizeBytes = mirrorRevManifestSize,
                    HasRevManifest = mirrorRevManifestRev > 0,
                    LastModifiedUtc = lastMod,
                    Message = msg
                };
            }

            // HTTP CDN probe: COLOPL CloudFront publishes common.<rev> at {base}/common.<rev>
            // with sequential SVN-style revision numbers (typically +20..50 per weekly patch).
            int bestRev = localRevision;
            long bestSize = 0;
            DateTimeOffset? bestLastMod = null;
            int httpResponses = 0;
            int networkErrors = 0;
            string firstNetError = null;

            async Task<(bool exists, long size, DateTimeOffset? lastMod)> ProbeHeadAsync(string fileName)
            {
                string url = BuildManifestUrl(source, fileName);
                try
                {
                    using (var req = new HttpRequestMessage(HttpMethod.Head, url))
                    using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct))
                    {
                        Interlocked.Increment(ref httpResponses);
                        if (resp.IsSuccessStatusCode)
                        {
                            long len = resp.Content?.Headers?.ContentLength ?? 0;
                            DateTimeOffset? lm = resp.Content?.Headers?.LastModified ?? resp.Headers?.Date;
                            return (true, len, lm);
                        }
                        return (false, 0, null);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref networkErrors);
                    if (firstNetError == null)
                        firstNetError = ex.Message;
                    return (false, 0, null);
                }
            }

            // Fast jump-ahead to verified baseline if local manifest is missing or older than baseline
            int scanStart = localRevision + 1;
            if (localRevision < KnownBaselineManifestRevision)
            {
                StatusMessage = $"Checking DMM CDN baseline (rev {KnownBaselineManifestRevision})...";
                var baseProbe = await ProbeHeadAsync("common." + KnownBaselineManifestRevision);
                if (baseProbe.exists)
                {
                    bestRev = KnownBaselineManifestRevision;
                    bestSize = baseProbe.size;
                    bestLastMod = baseProbe.lastMod;
                    scanStart = KnownBaselineManifestRevision + 1;
                }
                else if (localRevision <= 0)
                {
                    scanStart = KnownBaselineManifestRevision;
                }
            }

            const int waveSize = 64;
            const int missStopThreshold = 200;
            const int maxScanSpan = 1600;
            int cursor = Math.Max(1, scanStart);
            int lastHitOrStart = bestRev > localRevision ? bestRev : (cursor - 1);
            int totalScanned = 0;

            using (var sem = new SemaphoreSlim(20))
            {
                while (!ct.IsCancellationRequested &&
                       (cursor - lastHitOrStart) <= missStopThreshold &&
                       totalScanned < maxScanSpan)
                {
                    int waveStart = cursor;
                    int waveEnd = Math.Min(cursor + waveSize - 1, scanStart + maxScanSpan - 1);
                    int count = waveEnd - waveStart + 1;

                    TotalCount = Math.Max(1, (lastHitOrStart + missStopThreshold) - scanStart + 1);
                    StatusMessage = bestRev > localRevision
                        ? $"Checking DMM CDN (rev {waveStart}..{waveEnd}, latest found: rev {bestRev})..."
                        : $"Checking DMM CDN for newer manifest (rev {waveStart}..{waveEnd})...";

                    var hits = new ConcurrentBag<(int rev, long size, DateTimeOffset? lastMod)>();
                    var tasks = new List<Task>(count);
                    for (int rev = waveStart; rev <= waveEnd; rev++)
                    {
                        if (ct.IsCancellationRequested) break;
                        int r = rev;
                        try { await sem.WaitAsync(ct); } catch (OperationCanceledException) { break; }
                        tasks.Add(Task.Run(async () =>
                        {
                            try
                            {
                                if (ct.IsCancellationRequested) return;
                                var p = await ProbeHeadAsync("common." + r);
                                if (p.exists)
                                    hits.Add((r, p.size, p.lastMod));
                            }
                            finally
                            {
                                Interlocked.Increment(ref totalScanned);
                                CompletedCount = Math.Min(TotalCount, totalScanned);
                                sem.Release();
                            }
                        }));
                    }

                    try { await Task.WhenAll(tasks); }
                    catch (OperationCanceledException) { break; }

                    foreach (var h in hits)
                    {
                        if (h.rev > bestRev)
                        {
                            bestRev = h.rev;
                            bestSize = h.size;
                            bestLastMod = h.lastMod;
                        }
                        if (h.rev > lastHitOrStart)
                            lastHitOrStart = h.rev;
                    }

                    cursor = waveEnd + 1;

                    // Abort early if the entire first wave had zero HTTP responses and only network errors
                    if (httpResponses == 0 && networkErrors >= count)
                        break;
                }
            }

            if (ct.IsCancellationRequested)
            {
                return new ManifestCheckResult
                {
                    Ok = false,
                    LocalRevision = localRevision,
                    LatestRevision = bestRev,
                    Message = "Manifest check cancelled."
                };
            }

            if (httpResponses == 0 && networkErrors > 0)
            {
                return new ManifestCheckResult
                {
                    Ok = false,
                    LocalRevision = localRevision,
                    LatestRevision = localRevision,
                    Message = $"Could not reach CDN: {firstNetError ?? "network error"}"
                };
            }

            bool foundNewer = bestRev > localRevision && bestRev > 0;
            bool hasExt = false;
            long extSize = 0;
            if (foundNewer)
            {
                var extProbe = await ProbeHeadAsync("common-ext." + bestRev);
                hasExt = extProbe.exists;
                extSize = extProbe.size;
            }

            var revProbe = await ProbeLatestRevManifestAsync(source, bestRev > 0 ? bestRev : localRevision, ct);

            string dateStr = bestLastMod.HasValue ? $", {bestLastMod.Value.ToLocalTime():yyyy-MM-dd}" : string.Empty;
            string sizeStr = bestSize > 0 ? FormatSize(bestSize) : string.Empty;
            string metaStr = !string.IsNullOrEmpty(sizeStr) ? $" ({sizeStr}{dateStr})" : (!string.IsNullOrEmpty(dateStr) ? $" ({dateStr.TrimStart(',', ' ')})" : string.Empty);

            string summary;
            if (foundNewer)
            {
                summary = localRevision > 0
                    ? $"Update available: rev {bestRev}{metaStr} — local is rev {localRevision}."
                    : $"Latest manifest found: rev {bestRev}{metaStr} — no local manifest.";
            }
            else if (localRevision > 0)
            {
                summary = $"Manifest is up to date (rev {localRevision}).";
            }
            else
            {
                summary = "No manifest found on configured source.";
            }

            return new ManifestCheckResult
            {
                Ok = true,
                HasUpdate = foundNewer,
                LocalRevision = localRevision,
                LatestRevision = bestRev,
                CommonSizeBytes = bestSize,
                CommonExtSizeBytes = extSize,
                HasCommonExt = hasExt,
                RevRevision = revProbe.rev,
                RevSizeBytes = revProbe.size,
                HasRevManifest = revProbe.exists,
                LastModifiedUtc = bestLastMod,
                Message = summary
            };
        }

        private async Task<(bool ok, string message)> DownloadManifestInternalAsync(
            string source,
            string targetAssetDir,
            int targetRevision,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(targetAssetDir))
                return (false, "No target asset directory configured.");

            Directory.CreateDirectory(targetAssetDir);
            if (string.IsNullOrWhiteSpace(source))
                source = DefaultCdnBaseUrl;

            string commonName = "common." + targetRevision;
            string extName = "common-ext." + targetRevision;
            string commonDst = Path.Combine(targetAssetDir, commonName);
            string extDst = Path.Combine(targetAssetDir, extName);

            bool isLocal = IsLocalMirrorFolder(source);
            string mirrorDir = isLocal ? source.Trim().Trim('"') : null;

            // rev.<n> (master-table bundle etc.) lists jp/assets/scene bundles. It lives under
            // the internal CDN root ({host}/rev/pc/rev.<n>), not the plain {base}/rev.<n> layout;
            // its revision numbering is independent of common.<rev>, so probe downward from the
            // target common revision for the latest published rev manifest. A local mirror
            // folder simply carries its copy.
            string revName = null;
            if (isLocal)
            {
                string revFound = ManifestReader.FindLatestManifestFile(mirrorDir, "rev");
                if (!string.IsNullOrEmpty(revFound))
                    revName = Path.GetFileName(revFound);
            }
            else
            {
                var cdnRev = await ProbeLatestRevManifestAsync(source, targetRevision, ct);
                if (cdnRev.exists)
                    revName = "rev." + cdnRev.rev;
            }

            CompletedCount = 0;
            FailedCount = 0;
            TotalCount = revName != null ? 3 : 2;
            BytesDownloaded = 0;
            TotalBytes = 0;

            async Task<(bool ok, long bytes, string err)> FetchAndVerifyManifestAsync(string fileName, string dstPath, string urlOverride = null)
            {
                string tmpPath = dstPath + ".part";
                try
                {
                    byte[] raw;
                    if (isLocal)
                    {
                        string srcPath = Path.Combine(mirrorDir, fileName);
                        if (!File.Exists(srcPath))
                        {
                            string prefix = fileName.StartsWith("common-ext.", StringComparison.OrdinalIgnoreCase) ? "common-ext"
                                : fileName.StartsWith("rev.", StringComparison.OrdinalIgnoreCase) ? "rev" : "common";
                            string found = ManifestReader.FindLatestManifestFile(mirrorDir, prefix);
                            if (!string.IsNullOrEmpty(found) && string.Equals(Path.GetFileName(found), fileName, StringComparison.OrdinalIgnoreCase))
                                srcPath = found;
                        }
                        if (!File.Exists(srcPath))
                            return (false, 0, $"{fileName} not found in mirror folder.");
                        raw = File.ReadAllBytes(srcPath);
                    }
                    else
                    {
                        string url = urlOverride ?? BuildManifestUrl(source, fileName);
                        using (var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct))
                        {
                            if (!resp.IsSuccessStatusCode)
                                return (false, 0, $"HTTP {(int)resp.StatusCode} for {fileName}");
                            raw = await resp.Content.ReadAsByteArrayAsync();
                        }
                    }

                    if (raw == null || raw.Length == 0)
                        return (false, 0, $"{fileName} was empty.");

                    // Verify AES-256-CBC + GZip decryption before committing
                    string json = ManifestReader.DecryptToJson(raw);
                    if (string.IsNullOrWhiteSpace(json) || json.TrimStart()[0] != '{')
                        return (false, 0, $"{fileName} failed manifest JSON verification.");

                    File.WriteAllBytes(tmpPath, raw);
                    if (File.Exists(dstPath)) File.Delete(dstPath);
                    File.Move(tmpPath, dstPath);
                    BytesDownloaded += raw.Length;
                    return (true, raw.Length, null);
                }
                catch (OperationCanceledException)
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    return (false, 0, "Cancelled.");
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    return (false, 0, ex.Message);
                }
            }

            StatusMessage = $"Downloading {commonName}...";
            var commonRes = await FetchAndVerifyManifestAsync(commonName, commonDst);
            if (!commonRes.ok)
            {
                Interlocked.Increment(ref _failedCount);
                return (false, $"Failed to update {commonName}: {commonRes.err}");
            }
            CompletedCount = 1;

            StatusMessage = $"Downloading {extName}...";
            var extRes = await FetchAndVerifyManifestAsync(extName, extDst);
            CompletedCount = 2;

            string revText = string.Empty;
            if (revName != null)
            {
                StatusMessage = isLocal ? $"Copying {revName} from mirror..." : $"Downloading {revName}...";
                string revDst = Path.Combine(targetAssetDir, revName);
                string revUrl = isLocal ? null : BuildRevManifestUrl(source, revName);
                var revRes = await FetchAndVerifyManifestAsync(revName, revDst, revUrl);
                CompletedCount = 3;
                revText = revRes.ok ? $" + {revName}" : $" ({revName} fetch failed)";
            }

            string sizeText = FormatSize(BytesDownloaded);
            string summary = extRes.ok
                ? $"Updated manifest to rev {targetRevision} ({commonName} + {extName}{revText}, {sizeText})."
                : $"Updated manifest to rev {targetRevision} ({commonName}{revText}, {sizeText}; {extName} unavailable).";
            AgaDebugLog.Info("Downloader", summary);
            return (true, summary);
        }

        public Task StartBatchDownloadAsync(
            string source,
            string targetAssetDir,
            string revision,
            List<ManifestReader.ManifestEntry> entries,
            Action<bool, string> onFinished)
        {
            if (IsRunning || entries == null || entries.Count == 0)
            {
                onFinished?.Invoke(false, "Nothing to download.");
                return Task.CompletedTask;
            }

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            IsRunning = true;
            CompletedCount = 0;
            FailedCount = 0;
            TotalCount = entries.Count;
            BytesDownloaded = 0;
            TotalBytes = 0;
            for (int i = 0; i < entries.Count; i++) TotalBytes += entries[i].Size;
            StatusMessage = $"Downloading 0 / {TotalCount} missing assets...";

            return Task.Run(async () =>
            {
                try
                {
                    await DownloadListInternalAsync(source, targetAssetDir, revision, entries, ct);
                    bool cancelled = ct.IsCancellationRequested;
                    string summary = cancelled
                        ? $"Cancelled after {CompletedCount}/{TotalCount} files ({FailedCount} failed)."
                        : $"Downloaded {CompletedCount}/{TotalCount} files ({BytesDownloaded / (1024f * 1024f):F1} MB, {FailedCount} failed).";
                    StatusMessage = summary;
                    IsRunning = false;
                    onFinished?.Invoke(!cancelled && CompletedCount > 0, summary);
                }
                catch (Exception ex)
                {
                    StatusMessage = $"Download error: {ex.Message}";
                    IsRunning = false;
                    onFinished?.Invoke(false, StatusMessage);
                }
            });
        }

        /// <summary>
        /// Downloads ONLY missing assets belonging to a single actress (chr1_XXX, fce1_XXX, hir1_XXX,
        /// spa1_XXX, plus any gear/weapon prefixes owned by that actress).
        /// Uses cached remote stem map, local mirror header peek, or parallel 16 KB HTTP Range header peeks.
        /// </summary>
        public Task StartSingleActressDownloadAsync(
            string source,
            string targetAssetDir,
            string revision,
            string actressId,
            string actressName,
            HashSet<string> extraOwnedPrefixes,
            List<ManifestReader.ManifestEntry> missingPartsEntries,
            Action<bool, string> onFinished)
        {
            if (IsRunning || string.IsNullOrEmpty(actressId) || missingPartsEntries == null || missingPartsEntries.Count == 0)
            {
                onFinished?.Invoke(false, "No missing part bundles available to scan for this actress.");
                return Task.CompletedTask;
            }

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            IsRunning = true;
            CompletedCount = 0;
            FailedCount = 0;
            TotalCount = missingPartsEntries.Count;
            BytesDownloaded = 0;
            TotalBytes = 0;
            StatusMessage = $"Scanning missing bundles for {actressName} ({actressId})...";

            // Build match prefixes: ONLY prefixes where seg[1] is genuinely an actress ID
            // (chr1, fce1, hir1, spa1/spa, ver1) + exact owned gear/weapon/accessory stems passed in.
            // Do NOT add arm1/leg1/shw1/fiw1/acs1 with actressId because their seg[1] is a series ID, not an actress ID.
            var matchPrefixes = new List<string>
            {
                $"chr1_{actressId}_",
                $"fce1_{actressId}_",
                $"hir1_{actressId}_",
                $"spa1_{actressId}_",
                $"spa_{actressId}_",
                $"ver1_{actressId}_"
            };
            if (extraOwnedPrefixes != null)
            {
                foreach (string p in extraOwnedPrefixes)
                {
                    if (!string.IsNullOrEmpty(p) && !matchPrefixes.Contains(p))
                        matchPrefixes.Add(p);
                }
            }

            return Task.Run(async () =>
            {
                try
                {
                    EnsureRemoteMapLoaded();
                    bool isLocal = IsLocalMirrorFolder(source);
                    string mirrorDir = isLocal ? source.Trim().Trim('"') : null;

                    var matched = new ConcurrentBag<ManifestReader.ManifestEntry>();
                    int scanned = 0;
                    int mapDirty = 0;

                    using (var sem = new SemaphoreSlim(isLocal ? Environment.ProcessorCount : 12))
                    {
                        var tasks = new List<Task>(missingPartsEntries.Count);
                        for (int i = 0; i < missingPartsEntries.Count; i++)
                        {
                            if (ct.IsCancellationRequested) break;
                            var entry = missingPartsEntries[i];
                            try { await sem.WaitAsync(ct); } catch (OperationCanceledException) { break; }
                            tasks.Add(Task.Run(async () =>
                            {
                                try
                                {
                                    if (ct.IsCancellationRequested) return;
                                    string[] stems = null;
                                    if (!_remoteStemMap.TryGetValue(entry.FileName, out stems))
                                    {
                                        string[] paths = null;
                                        if (isLocal)
                                        {
                                            string localSrc = FindInMirrorFolder(mirrorDir, entry);
                                            if (localSrc != null)
                                                paths = UnityFsContainerPeeker.TryPeekContainerPaths(localSrc);
                                        }
                                        else
                                        {
                                            string url = BuildEntryUrl(source, entry, revision);
                                            paths = await PeekRemoteBundleHeaderAsync(url, entry.Size, ct);
                                        }

                                        if (paths != null && paths.Length > 0)
                                        {
                                            stems = ExtractStems(paths);
                                            _remoteStemMap[entry.FileName] = stems;
                                            Interlocked.Increment(ref mapDirty);
                                            SaveRemoteMapThrottled();
                                        }
                                    }

                                    if (stems != null && MatchesAnyPrefix(stems, matchPrefixes))
                                        matched.Add(entry);
                                }
                                catch { }
                                finally
                                {
                                    int done = Interlocked.Increment(ref scanned);
                                    CompletedCount = done;
                                    if ((done & 31) == 0 || done == missingPartsEntries.Count)
                                        StatusMessage = $"Scanning {actressName}: {done}/{missingPartsEntries.Count} headers ({matched.Count} found)...";
                                    sem.Release();
                                }
                            }));
                        }
                        await Task.WhenAll(tasks);
                    }

                    if (mapDirty > 0)
                        SaveRemoteMap();

                    if (ct.IsCancellationRequested)
                    {
                        StatusMessage = $"Scan cancelled for {actressName}.";
                        IsRunning = false;
                        onFinished?.Invoke(false, StatusMessage);
                        return;
                    }

                    var toDownload = new List<ManifestReader.ManifestEntry>(matched);
                    if (toDownload.Count == 0)
                    {
                        StatusMessage = $"No missing bundles found for {actressName} (all cached or source unreachable).";
                        IsRunning = false;
                        onFinished?.Invoke(false, StatusMessage);
                        return;
                    }

                    CompletedCount = 0;
                    FailedCount = 0;
                    TotalCount = toDownload.Count;
                    BytesDownloaded = 0;
                    TotalBytes = 0;
                    for (int i = 0; i < toDownload.Count; i++) TotalBytes += toDownload[i].Size;
                    StatusMessage = $"Downloading {toDownload.Count} assets for {actressName}...";

                    await DownloadListInternalAsync(source, targetAssetDir, revision, toDownload, ct);
                    string summary = ct.IsCancellationRequested
                        ? $"Cancelled {actressName} download ({CompletedCount}/{TotalCount})."
                        : $"Downloaded {CompletedCount}/{TotalCount} assets for {actressName} ({BytesDownloaded / (1024f * 1024f):F1} MB).";
                    StatusMessage = summary;
                    IsRunning = false;
                    onFinished?.Invoke(!ct.IsCancellationRequested && CompletedCount > 0, summary);
                }
                catch (Exception ex)
                {
                    StatusMessage = $"Actress download error: {ex.Message}";
                    IsRunning = false;
                    onFinished?.Invoke(false, StatusMessage);
                }
            });
        }

        /// <summary>
        /// Downloads ONLY missing stage bundles belonging to a single scene code (e.g. "3001", "1028", "1081").
        /// Prioritizes hd/home/stage, hd/home/dresser, and hd/photo/stage for fast header scanning,
        /// falling back to other stage directories only if no match is found.
        /// </summary>
        public Task StartSingleSceneDownloadAsync(
            string source,
            string targetAssetDir,
            string revision,
            string sceneCode,
            string sceneLabel,
            List<ManifestReader.ManifestEntry> missingStageEntries,
            Action<bool, string> onFinished)
        {
            if (IsRunning || string.IsNullOrWhiteSpace(sceneCode) || missingStageEntries == null || missingStageEntries.Count == 0)
            {
                onFinished?.Invoke(false, "No missing stage bundles available to scan for this scene.");
                return Task.CompletedTask;
            }

            string code = sceneCode.Trim();
            string label = string.IsNullOrWhiteSpace(sceneLabel) ? code : sceneLabel;

            // Split missing stages into fast primary Home/Dresser/Photo directories vs fallback directories
            var primaryCandidates = new List<ManifestReader.ManifestEntry>();
            var fallbackCandidates = new List<ManifestReader.ManifestEntry>();
            for (int i = 0; i < missingStageEntries.Count; i++)
            {
                var e = missingStageEntries[i];
                string d = (e.Directory ?? string.Empty).ToLowerInvariant();
                if (d == "hd/home/stage" || d == "hd/home/dresser" || d == "hd/photo/stage")
                    primaryCandidates.Add(e);
                else if (d != "hd/home/gimmick" && d != "hd/home/bg")
                    fallbackCandidates.Add(e);
            }

            if (primaryCandidates.Count == 0 && fallbackCandidates.Count == 0)
            {
                onFinished?.Invoke(false, $"No missing stage bundles found in manifest for {label} ({code}).");
                return Task.CompletedTask;
            }

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            IsRunning = true;
            CompletedCount = 0;
            FailedCount = 0;
            TotalCount = primaryCandidates.Count > 0 ? primaryCandidates.Count : fallbackCandidates.Count;
            BytesDownloaded = 0;
            TotalBytes = 0;
            StatusMessage = $"Scanning missing stages for {label} ({code})...";

            var matchPrefixes = new List<string>
            {
                $"hstg1_{code}_",
                $"dstg1_{code}_",
                $"pstg1_{code}_",
                $"hstg_{code}_",
                $"dstg_{code}_",
                $"pstg_{code}_",
                $"stg1_{code}_",
                $"stg0_{code}_",
                $"gch_stage_{code}"
            };

            return Task.Run(async () =>
            {
                try
                {
                    EnsureRemoteMapLoaded();
                    bool isLocal = IsLocalMirrorFolder(source);
                    string mirrorDir = isLocal ? source.Trim().Trim('"') : null;
                    int mapDirty = 0;

                    async Task<List<ManifestReader.ManifestEntry>> ScanPoolAsync(List<ManifestReader.ManifestEntry> pool, bool allowSegmentMatch)
                    {
                        var found = new ConcurrentBag<ManifestReader.ManifestEntry>();
                        int scanned = 0;
                        CompletedCount = 0;
                        TotalCount = pool.Count;

                        using (var sem = new SemaphoreSlim(isLocal ? Environment.ProcessorCount : 12))
                        {
                            var tasks = new List<Task>(pool.Count);
                            for (int i = 0; i < pool.Count; i++)
                            {
                                if (ct.IsCancellationRequested) break;
                                var entry = pool[i];
                                try { await sem.WaitAsync(ct); } catch (OperationCanceledException) { break; }
                                tasks.Add(Task.Run(async () =>
                                {
                                    try
                                    {
                                        if (ct.IsCancellationRequested) return;
                                        string[] stems = null;
                                        if (!_remoteStemMap.TryGetValue(entry.FileName, out stems))
                                        {
                                            string[] paths = null;
                                            if (isLocal)
                                            {
                                                string localSrc = FindInMirrorFolder(mirrorDir, entry);
                                                if (localSrc != null)
                                                    paths = UnityFsContainerPeeker.TryPeekContainerPaths(localSrc);
                                            }
                                            else
                                            {
                                                string url = BuildEntryUrl(source, entry, revision);
                                                paths = await PeekRemoteBundleHeaderAsync(url, entry.Size, ct);
                                            }

                                            if (paths != null && paths.Length > 0)
                                            {
                                                stems = ExtractStems(paths);
                                                _remoteStemMap[entry.FileName] = stems;
                                                Interlocked.Increment(ref mapDirty);
                                                SaveRemoteMapThrottled();
                                            }
                                        }

                                        if (stems != null && MatchesSceneCode(stems, matchPrefixes, code, allowSegmentMatch))
                                            found.Add(entry);
                                    }
                                    catch { }
                                    finally
                                    {
                                        int done = Interlocked.Increment(ref scanned);
                                        CompletedCount = done;
                                        if ((done & 15) == 0 || done == pool.Count)
                                            StatusMessage = $"Scanning {label} ({code}): {done}/{pool.Count} stages ({found.Count} found)...";
                                        sem.Release();
                                    }
                                }));
                            }
                            await Task.WhenAll(tasks);
                        }

                        return new List<ManifestReader.ManifestEntry>(found);
                    }

                    List<ManifestReader.ManifestEntry> toDownload = primaryCandidates.Count > 0
                        ? await ScanPoolAsync(primaryCandidates, allowSegmentMatch: true)
                        : new List<ManifestReader.ManifestEntry>();

                    if (!ct.IsCancellationRequested && toDownload.Count == 0 && fallbackCandidates.Count > 0)
                    {
                        StatusMessage = $"Not in Home/Dresser — scanning other stages for {label} ({code})...";
                        toDownload = await ScanPoolAsync(fallbackCandidates, allowSegmentMatch: false);
                    }

                    if (mapDirty > 0)
                        SaveRemoteMap();

                    if (ct.IsCancellationRequested)
                    {
                        StatusMessage = $"Cancelled scan for {label} ({code}).";
                        IsRunning = false;
                        onFinished?.Invoke(false, StatusMessage);
                        return;
                    }

                    if (toDownload.Count == 0)
                    {
                        StatusMessage = $"No missing bundles found for {label} ({code}) (not in manifest or source unreachable).";
                        IsRunning = false;
                        onFinished?.Invoke(false, StatusMessage);
                        return;
                    }

                    CompletedCount = 0;
                    FailedCount = 0;
                    TotalCount = toDownload.Count;
                    BytesDownloaded = 0;
                    TotalBytes = 0;
                    for (int i = 0; i < toDownload.Count; i++) TotalBytes += toDownload[i].Size;
                    StatusMessage = $"Downloading {toDownload.Count} bundle(s) for {label} ({code})...";

                    await DownloadListInternalAsync(source, targetAssetDir, revision, toDownload, ct);
                    string summary = ct.IsCancellationRequested
                        ? $"Cancelled {label} ({code}) download ({CompletedCount}/{TotalCount})."
                        : $"Downloaded {CompletedCount}/{TotalCount} bundle(s) for {label} ({code}) ({BytesDownloaded / (1024f * 1024f):F1} MB).";
                    StatusMessage = summary;
                    IsRunning = false;
                    onFinished?.Invoke(!ct.IsCancellationRequested && CompletedCount > 0, summary);
                }
                catch (Exception ex)
                {
                    StatusMessage = $"Scene download error: {ex.Message}";
                    IsRunning = false;
                    onFinished?.Invoke(false, StatusMessage);
                }
            });
        }

        private static bool MatchesSceneCode(string[] stems, List<string> prefixes, string code, bool allowSegmentMatch)
        {
            if (MatchesAnyPrefix(stems, prefixes))
                return true;

            for (int s = 0; s < stems.Length; s++)
            {
                string st = stems[s];
                if (string.IsNullOrEmpty(st)) continue;
                if (string.Equals(st, "hstg1_" + code, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(st, "dstg1_" + code, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(st, "pstg1_" + code, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (allowSegmentMatch)
                {
                    string[] segs = st.Split('_');
                    if (segs.Length >= 2 && string.Equals(segs[1], code, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        private async Task DownloadListInternalAsync(
            string source,
            string targetAssetDir,
            string revision,
            List<ManifestReader.ManifestEntry> entries,
            CancellationToken ct)
        {
            Directory.CreateDirectory(targetAssetDir);
            bool isLocal = IsLocalMirrorFolder(source);
            string mirrorDir = isLocal ? source.Trim().Trim('"') : null;

            using (var sem = new SemaphoreSlim(isLocal ? 4 : 6))
            {
                var tasks = new List<Task>(entries.Count);
                for (int i = 0; i < entries.Count; i++)
                {
                    if (ct.IsCancellationRequested) break;
                    var entry = entries[i];
                    try { await sem.WaitAsync(ct); } catch (OperationCanceledException) { break; }

                    tasks.Add(Task.Run(async () =>
                    {
                        string tmpPath = null;
                        try
                        {
                            if (ct.IsCancellationRequested) return;
                            string dstPath = Path.Combine(targetAssetDir, entry.FileName);
                            var dstInfo = new FileInfo(dstPath);
                            if (dstInfo.Exists && IsCachedFileCurrent(dstInfo.Length, entry))
                            {
                                Interlocked.Increment(ref _completedCount);
                                return;
                            }

                            tmpPath = dstPath + ".part";
                            if (isLocal)
                            {
                                string srcFile = FindInMirrorFolder(mirrorDir, entry);
                                if (srcFile == null)
                                {
                                    Interlocked.Increment(ref _failedCount);
                                    return;
                                }
                                File.Copy(srcFile, tmpPath, overwrite: true);
                                long sz = new FileInfo(tmpPath).Length;
                                if (sz <= 0)
                                    throw new IOException($"Mirror file is empty: {entry.FileName}");
                                if (File.Exists(dstPath)) File.Delete(dstPath);
                                File.Move(tmpPath, dstPath);
                                Interlocked.Add(ref _bytesDownloaded, sz);
                                Interlocked.Increment(ref _completedCount);
                            }
                            else
                            {
                                string url = BuildEntryUrl(source, entry, revision);
                                using (var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
                                {
                                    if (!resp.IsSuccessStatusCode)
                                    {
                                        Interlocked.Increment(ref _failedCount);
                                        return;
                                    }

                                    using (var srcStream = await resp.Content.ReadAsStreamAsync())
                                    using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                                    using (var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                                    using (stallCts.Token.Register(() => { try { resp.Dispose(); } catch { } }))
                                    {
                                        // Prepend exact 32-byte DMM CRC32 header for .unity3d bundles so DMM AGA client accepts them natively
                                        bool isUnity3d = entry.FileName.EndsWith(".unity3d", StringComparison.OrdinalIgnoreCase);
                                        byte[] buf = t_dlBuf ?? (t_dlBuf = new byte[65536]);
                                        long bodyBytes = 0;
                                        if (isUnity3d)
                                        {
                                            // Fill the 8-byte probe completely: a short first read must not hide an existing CRC32 prefix.
                                            int firstRead = 0;
                                            while (firstRead < 8)
                                            {
                                                int n = await ReadWithStallTimeoutAsync(srcStream, stallCts, buf, firstRead, 8 - firstRead, ct);
                                                if (n <= 0) break;
                                                firstRead += n;
                                            }
                                            bool alreadyHasCrc = firstRead >= 5 && buf[0] == 'C' && buf[1] == 'R' && buf[2] == 'C' && buf[3] == '3' && buf[4] == '2';
                                            if (!alreadyHasCrc && firstRead > 0)
                                            {
                                                byte[] crcHdr = BuildDmmCrcHeader(entry);
                                                await fs.WriteAsync(crcHdr, 0, crcHdr.Length, ct);
                                            }
                                            if (firstRead > 0)
                                                await fs.WriteAsync(buf, 0, firstRead, ct);
                                            bodyBytes = firstRead;
                                        }

                                        // Copy with a per-read stall timeout (reusing one linked CTS per file — zero per-chunk CTS alloc!)
                                        int read;
                                        while ((read = await ReadWithStallTimeoutAsync(srcStream, stallCts, buf, 0, buf.Length, ct)) > 0)
                                        {
                                            await fs.WriteAsync(buf, 0, read, ct);
                                            bodyBytes += read;
                                        }

                                        if (bodyBytes == 0)
                                            throw new IOException($"Empty response for {entry.FileName}.");
                                        long? expected = resp.Content.Headers.ContentLength;
                                        if (expected.HasValue && expected.Value > 0 && bodyBytes < expected.Value)
                                            throw new IOException($"Truncated download for {entry.FileName} ({bodyBytes}/{expected.Value} bytes).");

                                        Interlocked.Add(ref _bytesDownloaded, fs.Length);
                                    }
                                }

                                if (File.Exists(dstPath)) File.Delete(dstPath);
                                File.Move(tmpPath, dstPath);
                                Interlocked.Increment(ref _completedCount);
                            }

                            StatusMessage = $"Downloading {CompletedCount}/{TotalCount} ({BytesDownloaded / (1024f * 1024f):F1} / {TotalBytes / (1024f * 1024f):F1} MB)";
                        }
                        catch
                        {
                            Interlocked.Increment(ref _failedCount);
                            // Never leave a half-written .part behind on failure or cancel.
                            if (tmpPath != null)
                            {
                                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                            }
                        }
                        finally
                        {
                            sem.Release();
                        }
                    }));
                }

                await Task.WhenAll(tasks);
            }
        }

        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

        [ThreadStatic]
        private static byte[] t_dlBuf;

        // Reads with a per-read stall timeout reusing one linked CTS per download (zero per-chunk CTS allocation).
        private static async Task<int> ReadWithStallTimeoutAsync(Stream s, CancellationTokenSource stallCts, byte[] buf, int off, int count, CancellationToken ct)
        {
            stallCts.CancelAfter(StallTimeout);
            try
            {
                return await s.ReadAsync(buf, off, count, stallCts.Token);
            }
            catch (Exception) when (!ct.IsCancellationRequested && stallCts.IsCancellationRequested)
            {
                throw new TimeoutException($"No data received for {StallTimeout.TotalSeconds:F0} s.");
            }
            finally
            {
                if (!stallCts.IsCancellationRequested)
                    stallCts.CancelAfter(Timeout.InfiniteTimeSpan);
            }
        }

        private async Task<string[]> PeekRemoteBundleHeaderAsync(string url, long fullSize, CancellationToken ct)
        {
            // Adaptive minimal-bandwidth peeker with Streaming Partial LZ4 Prefix Decompression:
            // starts with 10 KB Range and fetches only exact delta/tail ranges as needed (~75-85% less bandwidth,
            // ~100% success including tail-BlocksInfo bundles, and capped reads if a server ignores Range with 200 OK).
            return await UnityFsContainerPeeker.TryPeekContainerPathsRemoteAsync(
                fullSize,
                async (startByte, endByte) =>
                {
                    int wantLen = (int)Math.Max(1L, endByte - startByte + 1L);
                    using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                    {
                        req.Headers.Range = new RangeHeaderValue(startByte, endByte);
                        using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct))
                        {
                            if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
                                return (null, 0L);

                            long totalLen = resp.Content.Headers.ContentRange?.Length
                                         ?? (resp.StatusCode == HttpStatusCode.OK ? (resp.Content.Headers.ContentLength ?? fullSize) : fullSize);

                            using (var stream = await resp.Content.ReadAsStreamAsync())
                            {
                                // If server ignored Range (200 OK) and we asked for offset > 0, skip startByte safely up to 256 KB
                                if (resp.StatusCode == HttpStatusCode.OK && startByte > 0)
                                {
                                    if (startByte > 262144) return (null, totalLen);
                                    byte[] skipBuf = new byte[8192];
                                    long toSkip = startByte;
                                    while (toSkip > 0)
                                    {
                                        int r = await stream.ReadAsync(skipBuf, 0, (int)Math.Min(skipBuf.Length, toSkip), ct);
                                        if (r <= 0) return (null, totalLen);
                                        toSkip -= r;
                                    }
                                }

                                byte[] buf = new byte[wantLen];
                                int filled = 0;
                                while (filled < wantLen)
                                {
                                    int r = await stream.ReadAsync(buf, filled, wantLen - filled, ct);
                                    if (r <= 0) break;
                                    filled += r;
                                }
                                if (filled == 0) return (null, totalLen);
                                if (filled < wantLen)
                                {
                                    var trimmed = new byte[filled];
                                    Buffer.BlockCopy(buf, 0, trimmed, 0, filled);
                                    return (trimmed, totalLen);
                                }
                                return (buf, totalLen);
                            }
                        }
                    }
                },
                initialProbeBytes: 10240);
        }

        private static string FindInMirrorFolder(string mirrorDir, ManifestReader.ManifestEntry entry)
        {
            string flat = Path.Combine(mirrorDir, entry.FileName);
            if (File.Exists(flat)) return flat;
            string nested = Path.Combine(mirrorDir, entry.Key.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(nested)) return nested;
            return null;
        }

        private static string[] ExtractStems(string[] paths)
        {
            var list = new List<string>(paths.Length);
            for (int i = 0; i < paths.Length; i++)
            {
                string stem = Path.GetFileNameWithoutExtension(paths[i]);
                if (!string.IsNullOrEmpty(stem) && !list.Contains(stem))
                    list.Add(stem.ToLowerInvariant());
            }
            return list.ToArray();
        }

        private static bool MatchesAnyPrefix(string[] stems, List<string> prefixes)
        {
            for (int s = 0; s < stems.Length; s++)
            {
                string st = stems[s];
                for (int p = 0; p < prefixes.Count; p++)
                {
                    if (st.StartsWith(prefixes[p], StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        private void EnsureRemoteMapLoaded()
        {
            if (_remoteMapLoaded) return;
            _remoteMapLoaded = true;

            // 1. Auto-import AGA Helper dict.json if present (instant 0ms lookup for 9,000+ models!)
            try
            {
                string exeDir = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string[] dictCandidates =
                {
                    Path.Combine(exeDir, "dict.json"),
                    Path.Combine(exeDir, "data", "dict.json"),
                    Path.Combine(Application.persistentDataPath, "dict.json")
                };
                for (int c = 0; c < dictCandidates.Length; c++)
                {
                    if (!File.Exists(dictCandidates[c])) continue;
                    string txt = File.ReadAllText(dictCandidates[c]);
                    var matches = System.Text.RegularExpressions.Regex.Matches(txt, "\"([^\"]+)\"\\s*:\\s*\"([0-9a-fA-F]{32})\"");
                    foreach (System.Text.RegularExpressions.Match m in matches)
                    {
                        string stem = m.Groups[1].Value.ToLowerInvariant();
                        string fn = m.Groups[2].Value.ToLowerInvariant() + ".unity3d";
                        _remoteStemMap.AddOrUpdate(fn, new[] { stem }, (_, prev) =>
                        {
                            for (int k = 0; k < prev.Length; k++)
                                if (prev[k] == stem) return prev;
                            var next = new string[prev.Length + 1];
                            Array.Copy(prev, next, prev.Length);
                            next[prev.Length] = stem;
                            return next;
                        });
                    }
                    break;
                }
            }
            catch { }

            // 2. Merge previously peeked remote headers cache (compact Deflate binary v2, migrating v1.json if present)
            try
            {
                if (TryLoadBinaryRemoteMap(RemoteMapCachePath))
                {
                    if (File.Exists(LegacyRemoteMapCachePath))
                        try { File.Delete(LegacyRemoteMapCachePath); } catch { }
                    return;
                }

                if (!File.Exists(LegacyRemoteMapCachePath)) return;
                var file = JsonUtility.FromJson<RemoteMapFile>(File.ReadAllText(LegacyRemoteMapCachePath));
                if (file?.entries == null) return;
                for (int i = 0; i < file.entries.Count; i++)
                {
                    var e = file.entries[i];
                    if (e != null && !string.IsNullOrEmpty(e.fileName) && e.stems != null)
                        _remoteStemMap.TryAdd(e.fileName, e.stems);
                }
                SaveRemoteMap();
                try { File.Delete(LegacyRemoteMapCachePath); } catch { }
            }
            catch { }
        }

        private bool TryLoadBinaryRemoteMap(string path)
        {
            if (!File.Exists(path)) return false;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32768))
                using (var hdr = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true))
                {
                    if (hdr.ReadUInt32() != RemoteMapMagic || hdr.ReadInt32() != RemoteMapVersion)
                        return false;
                    using (var def = new DeflateStream(fs, CompressionMode.Decompress, leaveOpen: true))
                    using (var br = new BinaryReader(new BufferedStream(def, 32768), Encoding.UTF8, leaveOpen: false))
                    {
                        int count = br.ReadInt32();
                        for (int i = 0; i < count; i++)
                        {
                            string fn = br.ReadString();
                            int sc = br.ReadInt32();
                            var stems = sc > 0 ? new string[sc] : Array.Empty<string>();
                            for (int j = 0; j < sc; j++) stems[j] = br.ReadString();
                            if (!string.IsNullOrEmpty(fn))
                                _remoteStemMap.TryAdd(fn, stems);
                        }
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void SaveRemoteMapThrottled()
        {
            long now = DateTime.UtcNow.Ticks;
            long prev = Interlocked.Read(ref _lastRemoteMapSaveUtcTicks);
            // Save at most once every 10 seconds during bulk scans (eliminates 99% of redundant disk rewrites!)
            if (now - prev < TimeSpan.TicksPerSecond * 10)
                return;
            if (Interlocked.CompareExchange(ref _lastRemoteMapSaveUtcTicks, now, prev) == prev)
                SaveRemoteMap();
        }

        internal static void SaveBinaryRemoteMap(string path, IEnumerable<KeyValuePair<string, string[]>> entries)
        {
            string tmpPath = path + ".tmp";
            var snapshot = new List<KeyValuePair<string, string[]>>(4096);
            foreach (var kv in entries)
                snapshot.Add(kv);

            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 32768))
            {
                using (var hdr = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true))
                {
                    hdr.Write(RemoteMapMagic);
                    hdr.Write(RemoteMapVersion);
                }
                using (var def = new DeflateStream(fs, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                using (var bw = new BinaryWriter(new BufferedStream(def, 32768), Encoding.UTF8, leaveOpen: false))
                {
                    bw.Write(snapshot.Count);
                    for (int i = 0; i < snapshot.Count; i++)
                    {
                        var kv = snapshot[i];
                        bw.Write(kv.Key ?? string.Empty);
                        var stems = kv.Value;
                        int sc = stems?.Length ?? 0;
                        bw.Write(sc);
                        for (int j = 0; j < sc; j++)
                            bw.Write(stems[j] ?? string.Empty);
                    }
                }
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmpPath, path);
        }

        private void SaveRemoteMap()
        {
            lock (_remoteMapSaveLock)
            {
                try
                {
                    Interlocked.Exchange(ref _lastRemoteMapSaveUtcTicks, DateTime.UtcNow.Ticks);
                    SaveBinaryRemoteMap(RemoteMapCachePath, _remoteStemMap);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            Cancel();
            _http?.Dispose();
        }
    }
}
