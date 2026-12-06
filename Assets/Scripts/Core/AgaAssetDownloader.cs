using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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
        private const string CdnUrlPrefKey = "AgaDownloaderCdnUrl";
        private static readonly string RemoteMapCachePath = Path.Combine(Application.persistentDataPath, "aga_remote_bundle_map_v1.json");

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
        public int CompletedCount { get; private set; }
        public int FailedCount { get; private set; }
        public int TotalCount { get; private set; }
        public long BytesDownloaded { get; private set; }
        public long TotalBytes { get; private set; }
        public float Progress => TotalCount > 0 ? Mathf.Clamp01((float)(CompletedCount + FailedCount) / TotalCount) : 0f;

        public AgaAssetDownloader()
        {
            try { ServicePointManager.DefaultConnectionLimit = 16; } catch { }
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
#if !UNITY_EDITOR
            try
            {
                string exeDir = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string cfg = Path.Combine(exeDir, "cdn_url.txt");
                File.WriteAllText(cfg, clean);
            }
            catch { }
#endif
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

        public static MissingScanSummary ScanMissingAssets(string assetDir)
        {
            var summary = new MissingScanSummary();
            if (string.IsNullOrEmpty(assetDir) || !Directory.Exists(assetDir))
                return summary;

            string commonPath = ManifestReader.FindLatestManifestFile(assetDir, "common");
            string extPath = ManifestReader.FindLatestManifestFile(assetDir, "common-ext");
            summary.CommonManifestName = commonPath != null ? Path.GetFileName(commonPath) : string.Empty;
            summary.CommonExtManifestName = extPath != null ? Path.GetFileName(extPath) : string.Empty;
            summary.Revision = ManifestReader.ExtractRevision(commonPath ?? extPath);

            // Run directory scan (using DirectoryInfo so Win32 FindNextFile gives lengths with zero extra stat syscalls)
            // and both manifest decrypt/parse passes concurrently across CPU cores.
            var localSizes = new Dictionary<string, long>(32768, StringComparer.OrdinalIgnoreCase);
            List<ManifestReader.ManifestEntry> commonEntries = null;
            List<ManifestReader.ManifestEntry> extEntries = null;

            Parallel.Invoke(
                () =>
                {
                    try
                    {
                        var rootDi = new DirectoryInfo(assetDir);
                        foreach (FileInfo fi in rootDi.EnumerateFiles("*", SearchOption.AllDirectories))
                        {
                            try
                            {
                                long len = fi.Length;
                                if (len > 0)
                                    localSizes[fi.Name] = len;
                            }
                            catch { }
                        }
                    }
                    catch { }
                },
                () =>
                {
                    if (!string.IsNullOrEmpty(commonPath))
                    {
                        try { commonEntries = ManifestReader.ParseAllEntries(commonPath); } catch { }
                    }
                },
                () =>
                {
                    if (!string.IsNullOrEmpty(extPath))
                    {
                        try { extEntries = ManifestReader.ParseAllEntries(extPath); } catch { }
                    }
                });

            var allEntries = new List<ManifestReader.ManifestEntry>((commonEntries?.Count ?? 0) + (extEntries?.Count ?? 0));
            if (commonEntries != null) allEntries.AddRange(commonEntries);
            if (extEntries != null) allEntries.AddRange(extEntries);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < allEntries.Count; i++)
            {
                var e = allEntries[i];
                if (string.IsNullOrEmpty(e.FileName) || !seen.Add(e.FileName))
                    continue;

                bool isCached = localSizes.TryGetValue(e.FileName, out long diskSize);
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
            string baseClean = src.TrimEnd('/');
            string keyClean = entry.Key.TrimStart('/');
            string h = string.IsNullOrEmpty(entry.Hash) ? "0" : entry.Hash;

            if (entry.EncType == 1)
                return $"{baseClean}/{keyClean}.{h}.e?h={h}";

            string verToken = (h == "0" && entry.Crc != 0) ? entry.Crc.ToString() : h;
            return $"{baseClean}/{keyClean}.{verToken}?h={h}";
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
                            await sem.WaitAsync(ct);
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
                                            int dirtyNow = Interlocked.Increment(ref mapDirty);
                                            if (dirtyNow % 250 == 0)
                                                SaveRemoteMap();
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
                            }, ct));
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
                    await sem.WaitAsync(ct);

                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            if (ct.IsCancellationRequested) return;
                            string dstPath = Path.Combine(targetAssetDir, entry.FileName);
                            if (File.Exists(dstPath) && new FileInfo(dstPath).Length > 0)
                            {
                                CompletedCount++;
                                return;
                            }

                            string tmpPath = dstPath + ".part";
                            if (isLocal)
                            {
                                string srcFile = FindInMirrorFolder(mirrorDir, entry);
                                if (srcFile == null)
                                {
                                    FailedCount++;
                                    return;
                                }
                                File.Copy(srcFile, tmpPath, overwrite: true);
                                long sz = new FileInfo(tmpPath).Length;
                                if (File.Exists(dstPath)) File.Delete(dstPath);
                                File.Move(tmpPath, dstPath);
                                BytesDownloaded += sz;
                                CompletedCount++;
                            }
                            else
                            {
                                string url = BuildEntryUrl(source, entry, revision);
                                using (var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
                                {
                                    if (!resp.IsSuccessStatusCode)
                                    {
                                        FailedCount++;
                                        return;
                                    }

                                    using (var srcStream = await resp.Content.ReadAsStreamAsync())
                                    using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                                    {
                                        // Prepend exact 32-byte DMM CRC32 header for .unity3d bundles so DMM AGA client accepts them natively
                                        bool isUnity3d = entry.FileName.EndsWith(".unity3d", StringComparison.OrdinalIgnoreCase);
                                        if (isUnity3d)
                                        {
                                            byte[] first = new byte[8];
                                            int firstRead = await srcStream.ReadAsync(first, 0, first.Length, ct);
                                            bool alreadyHasCrc = firstRead >= 5 && first[0] == 'C' && first[1] == 'R' && first[2] == 'C' && first[3] == '3' && first[4] == '2';
                                            if (!alreadyHasCrc && firstRead > 0)
                                            {
                                                byte[] crcHdr = BuildDmmCrcHeader(entry);
                                                await fs.WriteAsync(crcHdr, 0, crcHdr.Length, ct);
                                            }
                                            if (firstRead > 0)
                                                await fs.WriteAsync(first, 0, firstRead, ct);
                                        }

                                        await srcStream.CopyToAsync(fs, 65536, ct);
                                        BytesDownloaded += fs.Length;
                                    }
                                }

                                if (File.Exists(dstPath)) File.Delete(dstPath);
                                File.Move(tmpPath, dstPath);
                                CompletedCount++;
                            }

                            StatusMessage = $"Downloading {CompletedCount}/{TotalCount} ({BytesDownloaded / (1024f * 1024f):F1} / {TotalBytes / (1024f * 1024f):F1} MB)";
                        }
                        catch
                        {
                            FailedCount++;
                        }
                        finally
                        {
                            sem.Release();
                        }
                    }, ct));
                }

                await Task.WhenAll(tasks);
            }
        }

        private async Task<string[]> PeekRemoteBundleHeaderAsync(string url, long fullSize, CancellationToken ct)
        {
            // First block (blocks[0] containing AssetBundle m_Container) on chr1/fce1/hir1/arm1/leg1 is typically 24..110 KB.
            // Request 128 KB first; if still truncated on an unusually large bundle, retry up to 256 KB.
            long[] rangeEnds = { 131071, 262143 };
            for (int attempt = 0; attempt < rangeEnds.Length; attempt++)
            {
                long endByte = fullSize > 0 ? Math.Min(rangeEnds[attempt], fullSize - 1) : rangeEnds[attempt];
                if (attempt > 0 && fullSize > 0 && fullSize <= rangeEnds[attempt - 1] + 1)
                    break;

                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Headers.Range = new RangeHeaderValue(0, endByte);
                    using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct))
                    {
                        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
                            return null;

                        byte[] prefix = await resp.Content.ReadAsByteArrayAsync();
                        long effectiveSize = resp.Content.Headers.ContentRange?.Length ?? (fullSize > 0 ? fullSize : prefix.Length);
                        string[] paths = UnityFsContainerPeeker.TryPeekContainerPathsFromPrefix(prefix, effectiveSize);
                        if (paths != null && paths.Length > 0)
                            return paths;
                    }
                }
            }
            return null;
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

            // 2. Merge previously peeked remote headers cache
            try
            {
                if (!File.Exists(RemoteMapCachePath)) return;
                var file = JsonUtility.FromJson<RemoteMapFile>(File.ReadAllText(RemoteMapCachePath));
                if (file?.entries == null) return;
                for (int i = 0; i < file.entries.Count; i++)
                {
                    var e = file.entries[i];
                    if (e != null && !string.IsNullOrEmpty(e.fileName) && e.stems != null)
                        _remoteStemMap.TryAdd(e.fileName, e.stems);
                }
            }
            catch { }
        }

        private void SaveRemoteMap()
        {
            try
            {
                var file = new RemoteMapFile();
                foreach (var kv in _remoteStemMap)
                {
                    file.entries.Add(new RemoteMapEntry { fileName = kv.Key, stems = kv.Value });
                }
                File.WriteAllText(RemoteMapCachePath, JsonUtility.ToJson(file));
            }
            catch { }
        }

        public void Dispose()
        {
            Cancel();
            _http?.Dispose();
        }
    }
}
