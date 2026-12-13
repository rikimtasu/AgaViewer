using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace AgaViewer.Core
{
    /// <summary>
    /// Decrypts and parses Alice Gear Aegis manifest files (common.&lt;rev&gt;, common-ext.&lt;rev&gt;, rev.&lt;rev&gt;)
    /// using AES-256-CBC + GZip matching IO.ManifestHelper.
    /// Streams directly from AES -> GZip -> zero-regex UTF-8 byte parser with directory interning
    /// and zero-allocation filename hash prefiltering.
    /// </summary>
    public static class ManifestReader
    {
        private static readonly byte[] ManifestKey =
        {
            0x10, 0x70, 0xAB, 0x1B, 0x43, 0x87, 0x4F, 0xC0,
            0xA1, 0x9E, 0xC4, 0x1D, 0x62, 0x94, 0x14, 0x32,
            0xC5, 0x3A, 0xA7, 0xDB, 0x48, 0x3F, 0x57, 0x89,
            0x68, 0x15, 0x7A, 0xF2, 0x40, 0x8F, 0x11, 0x4D
        };

        private static readonly byte[] ManifestIv =
        {
            0xFA, 0x47, 0x1B, 0xBA, 0x9A, 0xFA, 0xE0, 0xD8,
            0x7C, 0x49, 0x9B, 0xB0, 0xA8, 0xA8, 0xC9, 0x61
        };

        public struct ManifestEntry
        {
            public string Key;
            public string Directory;
            public string FileName;
            public string Hash;
            public long Size;
            public int EncType;
            public uint Crc;
            public int DownloadFlag;
        }

        private static readonly object ManifestScanCacheLock = new object();
        private static string _cachedScanDir;
        private static long _cachedScanDirTicks;
        private static string _cachedCommonPath;
        private static string _cachedCommonExtPath;
        private static string _cachedRevPath;

        private sealed class ParsedManifestCacheEntry
        {
            public string FullPath;
            public long Length;
            public long LastWriteTicks;
            public WeakReference<List<ManifestEntry>> EntriesRef;
        }

        private static readonly object ParsedCacheLock = new object();
        private static readonly Dictionary<string, ParsedManifestCacheEntry> ParsedCache =
            new Dictionary<string, ParsedManifestCacheEntry>(StringComparer.OrdinalIgnoreCase);

        public static string ExtractRevision(string manifestPath)
        {
            if (string.IsNullOrEmpty(manifestPath)) return string.Empty;
            string name = Path.GetFileName(manifestPath);
            int dot = name.LastIndexOf('.');
            return (dot >= 0 && dot < name.Length - 1) ? name.Substring(dot + 1) : string.Empty;
        }

        /// <summary>
        /// Finds common.&lt;rev&gt;, common-ext.&lt;rev&gt;, and rev.&lt;rev&gt; in a single pass with directory-mtime caching.
        /// </summary>
        public static void FindLatestManifestFiles(
            string assetDir,
            out string commonPath,
            out string commonExtPath,
            out string revPath)
        {
            commonPath = null;
            commonExtPath = null;
            revPath = null;
            if (string.IsNullOrEmpty(assetDir) || !Directory.Exists(assetDir))
                return;

            long dirTicks = 0;
            try { dirTicks = Directory.GetLastWriteTimeUtc(assetDir).Ticks; } catch { }

            lock (ManifestScanCacheLock)
            {
                if (dirTicks != 0 &&
                    _cachedScanDirTicks == dirTicks &&
                    string.Equals(_cachedScanDir, assetDir, StringComparison.OrdinalIgnoreCase))
                {
                    commonPath = _cachedCommonPath;
                    commonExtPath = _cachedCommonExtPath;
                    revPath = _cachedRevPath;
                    return;
                }
            }

            int bestCommon = -1, bestExt = -1, bestRev = -1;
            string cPath = null, cePath = null, rPath = null;
            try
            {
                // Single pass over root directory checking all 3 prefixes at once
                AssetBundleManager.EnumerateTopLevelFileNames(assetDir, (fileName, fullPath) =>
                {
                    if (fileName.Length < 5) return;
                    char c0 = fileName[0];
                    if (c0 == 'c' || c0 == 'C')
                    {
                        if (TryParseManifestRevisionName(fileName, "common", out int r) && r > bestCommon)
                        {
                            bestCommon = r;
                            cPath = fullPath;
                        }
                        else if (TryParseManifestRevisionName(fileName, "common-ext", out int re) && re > bestExt)
                        {
                            bestExt = re;
                            cePath = fullPath;
                        }
                    }
                    else if (c0 == 'r' || c0 == 'R')
                    {
                        if (TryParseManifestRevisionName(fileName, "rev", out int rr) && rr > bestRev)
                        {
                            bestRev = rr;
                            rPath = fullPath;
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                AgaDebugLog.Warn("Manifest", $"Top-level manifest search warning in {assetDir}: {ex.Message}");
            }

            // Fallback recursive scan only for prefixes not found in root
            commonPath = cPath ?? FindLatestManifestFileRecursive(assetDir, "common");
            commonExtPath = cePath ?? FindLatestManifestFileRecursive(assetDir, "common-ext");
            revPath = rPath ?? FindLatestManifestFileRecursive(assetDir, "rev");

            lock (ManifestScanCacheLock)
            {
                _cachedScanDir = assetDir;
                _cachedScanDirTicks = dirTicks;
                _cachedCommonPath = commonPath;
                _cachedCommonExtPath = commonExtPath;
                _cachedRevPath = revPath;
            }
        }

        public static string FindLatestManifestFile(string assetDir, string prefix)
        {
            if (string.IsNullOrEmpty(assetDir) || !Directory.Exists(assetDir))
                return null;

            if (string.Equals(prefix, "common", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prefix, "common-ext", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prefix, "rev", StringComparison.OrdinalIgnoreCase))
            {
                FindLatestManifestFiles(assetDir, out string c, out string ce, out string r);
                if (string.Equals(prefix, "common", StringComparison.OrdinalIgnoreCase)) return c;
                if (string.Equals(prefix, "common-ext", StringComparison.OrdinalIgnoreCase)) return ce;
                return r;
            }

            string pattern = prefix + ".*";
            string bestFile = null;
            int bestRev = -1;
            try
            {
                foreach (string file in Directory.EnumerateFiles(assetDir, pattern, SearchOption.TopDirectoryOnly))
                {
                    if (TryParseManifestRevision(file, prefix, out int rev) && rev > bestRev)
                    {
                        bestRev = rev;
                        bestFile = file;
                    }
                }
                if (bestFile != null)
                    return bestFile;
            }
            catch { }

            return FindLatestManifestFileRecursive(assetDir, prefix);
        }

        private static string FindLatestManifestFileRecursive(string assetDir, string prefix)
        {
            string pattern = prefix + ".*";
            string bestFile = null;
            int bestRev = -1;
            try
            {
                foreach (string file in Directory.EnumerateFiles(assetDir, pattern, SearchOption.AllDirectories))
                {
                    if (TryParseManifestRevision(file, prefix, out int rev) && rev > bestRev)
                    {
                        bestRev = rev;
                        bestFile = file;
                    }
                }
            }
            catch (Exception ex)
            {
                AgaDebugLog.Warn("Manifest", $"Recursive manifest search warning in {assetDir}: {ex.Message}");
            }
            return bestFile;
        }

        internal static bool TryParseManifestRevision(string filePath, string prefix, out int rev)
        {
            return TryParseManifestRevisionName(Path.GetFileName(filePath), prefix, out rev);
        }

        internal static bool TryParseManifestRevisionName(string name, string prefix, out int rev)
        {
            rev = -1;
            if (string.IsNullOrEmpty(name) || name.Length <= prefix.Length + 1)
                return false;
            if (name[prefix.Length] != '.' || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;

            int val = 0;
            for (int i = prefix.Length + 1; i < name.Length; i++)
            {
                char c = name[i];
                if (c < '0' || c > '9') return false;
                val = val * 10 + (c - '0');
            }
            rev = val;
            return true;
        }

        public static string DecryptToJson(string filePath)
        {
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536))
            using (var plain = OpenDecodedStream(fs, leaveOpen: true))
            using (var sr = new StreamReader(plain, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true))
            {
                return sr.ReadToEnd();
            }
        }

        public static string DecryptToJson(byte[] encrypted)
        {
            if (encrypted == null || encrypted.Length == 0)
                return string.Empty;

            if (encrypted.Length > 2)
            {
                int start = (encrypted.Length >= 3 && encrypted[0] == 0xEF && encrypted[1] == 0xBB && encrypted[2] == 0xBF) ? 3 : 0;
                if (start < encrypted.Length && encrypted[start] == '{')
                    return Encoding.UTF8.GetString(encrypted, start, encrypted.Length - start);
                if (encrypted[0] == 0x1F && encrypted[1] == 0x8B)
                {
                    using (var ms = new MemoryStream(encrypted, writable: false))
                    using (var gz = new GZipStream(ms, CompressionMode.Decompress))
                    using (var sr = new StreamReader(gz, Encoding.UTF8, true, 65536))
                        return sr.ReadToEnd();
                }
            }

            using (var ms = new MemoryStream(encrypted, writable: false))
            using (var plain = OpenDecodedStream(ms, leaveOpen: true))
            using (var sr = new StreamReader(plain, Encoding.UTF8, true, 65536, leaveOpen: true))
            {
                return sr.ReadToEnd();
            }
        }

        public static List<ManifestEntry> ParseCachedEntries(string manifestPath, string assetDir)
        {
            var localFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in Directory.EnumerateFiles(assetDir, "*", SearchOption.AllDirectories))
            {
                localFiles.Add(Path.GetFileName(f));
            }
            return ParseEntriesFromFile(manifestPath, localFiles, includeCached: true, includeMissing: false);
        }

        public static List<ManifestEntry> ParseCachedEntries(string manifestPath, AssetBundleManager bundles)
        {
            var discovered = bundles.DiscoveredBundles;
            var localFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < discovered.Count; i++)
                localFiles.Add(discovered[i].FileName);
            return ParseEntriesFromFile(manifestPath, localFiles, includeCached: true, includeMissing: false);
        }

        public static List<ManifestEntry> ParseCachedEntriesFromBytes(byte[] encryptedManifest, HashSet<string> localFiles)
        {
            if (encryptedManifest == null || encryptedManifest.Length == 0)
                return new List<ManifestEntry>();
            using (var ms = new MemoryStream(encryptedManifest, writable: false))
                return ParseEntriesFromEncodedStream(ms, localFiles, includeCached: true, includeMissing: false);
        }

        public static List<ManifestEntry> ParseMissingEntries(string manifestPath, string assetDir)
        {
            var localFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(assetDir) && Directory.Exists(assetDir))
            {
                var rootDi = new DirectoryInfo(assetDir);
                foreach (FileInfo fi in rootDi.EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (fi.Length > 0)
                            localFiles.Add(fi.Name);
                    }
                    catch { }
                }
            }
            return ParseEntriesFromFile(manifestPath, localFiles, includeCached: false, includeMissing: true);
        }

        public static List<ManifestEntry> ParseAllEntries(string manifestPath)
        {
            var cached = ParseAllEntriesReadOnly(manifestPath);
            return cached.Count > 0 ? new List<ManifestEntry>(cached) : new List<ManifestEntry>();
        }

        /// <summary>
        /// Read-only cached view of all entries in a manifest file, keyed by (path, length, mtime)
        /// via WeakReference so repeated catalog/downloader scans avoid re-decrypting 5 MB AES+GZip
        /// manifests while still allowing GC to reclaim memory under pressure.
        /// </summary>
        public static IReadOnlyList<ManifestEntry> ParseAllEntriesReadOnly(string manifestPath)
        {
            if (string.IsNullOrEmpty(manifestPath) || !File.Exists(manifestPath))
                return Array.Empty<ManifestEntry>();

            var fi = new FileInfo(manifestPath);
            long len = fi.Length;
            long ticks = fi.LastWriteTimeUtc.Ticks;

            lock (ParsedCacheLock)
            {
                if (ParsedCache.TryGetValue(manifestPath, out var entry) &&
                    entry.Length == len &&
                    entry.LastWriteTicks == ticks &&
                    entry.EntriesRef.TryGetTarget(out var cachedList))
                {
                    return cachedList;
                }
            }

            var parsed = ParseEntriesFromFile(manifestPath, null, includeCached: true, includeMissing: true);
            lock (ParsedCacheLock)
            {
                ParsedCache[manifestPath] = new ParsedManifestCacheEntry
                {
                    FullPath = manifestPath,
                    Length = len,
                    LastWriteTicks = ticks,
                    EntriesRef = new WeakReference<List<ManifestEntry>>(parsed)
                };
            }
            return parsed;
        }

        public static List<ManifestEntry> ParseCachedEntriesFromJson(string json, HashSet<string> localFiles)
        {
            return ParseEntriesFromJson(json, localFiles, includeCached: true, includeMissing: false);
        }

        private static List<ManifestEntry> ParseEntriesFromFile(
            string manifestPath,
            HashSet<string> localFiles,
            bool includeCached,
            bool includeMissing)
        {
            if (string.IsNullOrEmpty(manifestPath) || !File.Exists(manifestPath))
                return new List<ManifestEntry>();

            // Fast path: if all entries for this exact (path, size, mtime) are already warm in ParsedCache,
            // filter in RAM (~2 ms) instead of re-decrypting & decompressing 5 MB of AES+GZip (~120 ms)!
            if (localFiles != null)
            {
                try
                {
                    var fi = new FileInfo(manifestPath);
                    long len = fi.Length;
                    long ticks = fi.LastWriteTimeUtc.Ticks;
                    List<ManifestEntry> cachedAll = null;
                    lock (ParsedCacheLock)
                    {
                        if (ParsedCache.TryGetValue(manifestPath, out var entry) &&
                            entry.Length == len &&
                            entry.LastWriteTicks == ticks)
                        {
                            entry.EntriesRef.TryGetTarget(out cachedAll);
                        }
                    }
                    if (cachedAll != null)
                    {
                        int estCap = includeCached && !includeMissing ? Math.Min(localFiles.Count, cachedAll.Count) : 4096;
                        var filtered = new List<ManifestEntry>(estCap);
                        for (int i = 0; i < cachedAll.Count; i++)
                        {
                            var e = cachedAll[i];
                            bool exists = localFiles.Contains(e.FileName);
                            if ((exists && includeCached) || (!exists && includeMissing))
                                filtered.Add(e);
                        }
                        return filtered;
                    }
                }
                catch { }
            }

            using (var fs = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536))
            {
                return ParseEntriesFromEncodedStream(fs, localFiles, includeCached, includeMissing);
            }
        }

        private static List<ManifestEntry> ParseEntriesFromEncodedStream(
            Stream source,
            HashSet<string> localFiles,
            bool includeCached,
            bool includeMissing)
        {
            if (source == null || (source.CanSeek && source.Length == 0))
                return new List<ManifestEntry>();

            using (var plain = OpenDecodedStream(source, leaveOpen: true))
            {
                return ParseEntriesFromUtf8Stream(plain, localFiles, includeCached, includeMissing);
            }
        }

        private sealed class DecodedStreamWrapper : Stream
        {
            private readonly Stream _inner;
            private readonly IDisposable _d1;
            private readonly IDisposable _d2;
            private readonly IDisposable _d3;

            public DecodedStreamWrapper(Stream inner, IDisposable d1 = null, IDisposable d2 = null, IDisposable d3 = null)
            {
                _inner = inner;
                _d1 = d1;
                _d2 = d2;
                _d3 = d3;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner?.Dispose();
                    _d1?.Dispose();
                    _d2?.Dispose();
                    _d3?.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        private static Stream OpenDecodedStream(Stream source, bool leaveOpen)
        {
            byte[] sniff = new byte[4];
            int n = source.Read(sniff, 0, sniff.Length);
            if (n <= 0)
                return new MemoryStream(Array.Empty<byte>(), writable: false);

            // Rewind seekable stream to inspect format cleanly
            if (source.CanSeek)
                source.Position = 0;

            if (n >= 1)
            {
                int start = (n >= 3 && sniff[0] == 0xEF && sniff[1] == 0xBB && sniff[2] == 0xBF) ? 3 : 0;
                if (start < n && sniff[start] == '{')
                {
                    if (source.CanSeek && start > 0)
                        source.Position = start;
                    return leaveOpen ? (Stream)new DecodedStreamWrapper(new NonClosingStream(source)) : source;
                }
                if (n >= 2 && sniff[0] == 0x1F && sniff[1] == 0x8B)
                {
                    return new GZipStream(source, CompressionMode.Decompress, leaveOpen: leaveOpen);
                }
            }

            // Standard AGA manifest: AES-256-CBC -> GZip -> UTF-8 JSON (streamed directly, zero full-file intermediate copies)
            var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.KeySize = 256;
            aes.BlockSize = 128;
            aes.Key = ManifestKey;
            aes.IV = ManifestIv;
            var dec = aes.CreateDecryptor();
            var cryptoStream = new CryptoStream(source, dec, CryptoStreamMode.Read, leaveOpen: leaveOpen);
            var bufferedCrypto = new BufferedStream(cryptoStream, 131072);
            var gzipStream = new GZipStream(bufferedCrypto, CompressionMode.Decompress, leaveOpen: false);
            return new DecodedStreamWrapper(gzipStream, bufferedCrypto, cryptoStream, new CompositeDisposable(dec, aes));
        }

        private sealed class CompositeDisposable : IDisposable
        {
            private readonly IDisposable _a;
            private readonly IDisposable _b;
            public CompositeDisposable(IDisposable a, IDisposable b) { _a = a; _b = b; }
            public void Dispose() { _a?.Dispose(); _b?.Dispose(); }
        }

        private sealed class NonClosingStream : Stream
        {
            private readonly Stream _inner;
            public NonClosingStream(Stream inner) => _inner = inner;
            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => _inner.Position = value; }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        // Case-insensitive ASCII FNV-1a 64-bit hash for zero-allocation filename prefiltering & directory interning.
        private static ulong HashAsciiIgnoreCase(byte[] buf, int start, int len)
        {
            ulong h = 14695981039346656037UL;
            int end = start + len;
            for (int i = start; i < end; i++)
            {
                byte b = buf[i];
                if ((uint)(b - 'A') <= ('Z' - 'A')) b = (byte)(b + 32);
                h = (h ^ b) * 1099511628211UL;
            }
            return h;
        }

        private static ulong HashAsciiIgnoreCase(string s)
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((uint)(c - 'A') <= ('Z' - 'A')) c = (char)(c + 32);
                h = (h ^ (byte)c) * 1099511628211UL;
            }
            return h;
        }

        private static ulong HashBytesExact(byte[] buf, int start, int len)
        {
            ulong h = 14695981039346656037UL;
            int end = start + len;
            for (int i = start; i < end; i++)
                h = (h ^ buf[i]) * 1099511628211UL;
            return h;
        }

        // Interns repeated directory paths directly from raw UTF-8 bytes without allocating strings on cache hits.
        private sealed class Utf8StringInterner
        {
            private struct Slot
            {
                public ulong Hash;
                public byte[] Bytes;
                public string Value;
            }

            private readonly Dictionary<ulong, Slot> _map = new Dictionary<ulong, Slot>(128);

            public string GetOrAdd(byte[] buf, int start, int len)
            {
                if (len <= 0) return string.Empty;
                ulong h = HashBytesExact(buf, start, len);
                if (_map.TryGetValue(h, out Slot slot) && slot.Bytes.Length == len)
                {
                    bool eq = true;
                    byte[] sb = slot.Bytes;
                    for (int i = 0; i < len; i++)
                    {
                        if (sb[i] != buf[start + i]) { eq = false; break; }
                    }
                    if (eq) return slot.Value;
                }

                string val = Encoding.UTF8.GetString(buf, start, len);
                if (!_map.ContainsKey(h))
                {
                    var copy = new byte[len];
                    Buffer.BlockCopy(buf, start, copy, 0, len);
                    _map[h] = new Slot { Hash = h, Bytes = copy, Value = val };
                }
                return val;
            }
        }

        // Streaming buffered UTF-8 reader over a Stream with zero-copy sliding window.
        private struct Utf8ChunkReader
        {
            private readonly Stream _stream;
            public byte[] Buf;
            public int Pos;
            public int Len;
            public bool Eof;

            public Utf8ChunkReader(Stream stream, int initialSize = 65536)
            {
                _stream = stream;
                Buf = new byte[initialSize];
                Pos = 0;
                Len = 0;
                Eof = false;
            }

            public bool Ensure(int needed)
            {
                if (Len - Pos >= needed) return true;
                if (Eof) return Len - Pos > 0;
                CompactAndFill(needed);
                return Len - Pos >= needed;
            }

            public bool EnsureAny()
            {
                if (Pos < Len) return true;
                if (Eof) return false;
                CompactAndFill(1);
                return Pos < Len;
            }

            public void CompactAndFill(int minAvail)
            {
                int rem = Len - Pos;
                if (rem > 0 && Pos > 0)
                    Buffer.BlockCopy(Buf, Pos, Buf, 0, rem);
                Pos = 0;
                Len = rem;

                if (minAvail > Buf.Length)
                {
                    int nextCap = Buf.Length * 2;
                    while (nextCap < minAvail) nextCap *= 2;
                    var grown = new byte[nextCap];
                    if (rem > 0) Buffer.BlockCopy(Buf, 0, grown, 0, rem);
                    Buf = grown;
                }

                while (Len < minAvail && !Eof)
                {
                    int r = _stream.Read(Buf, Len, Buf.Length - Len);
                    if (r <= 0) { Eof = true; break; }
                    Len += r;
                }
            }

            public void SkipWhitespace()
            {
                while (true)
                {
                    byte[] b = Buf;
                    int p = Pos;
                    int l = Len;
                    while (p < l && b[p] <= 0x20) p++;
                    Pos = p;
                    if (p < l || Eof) return;
                    CompactAndFill(1);
                }
            }

            // Ensures the complete current JSON string starting at quotePos (pointing at '"') is contiguous in Buf,
            // returning start/len of its interior bytes (excluding quotes) and advancing Pos past closing '"'.
            public bool ReadQuotedSpan(out int strStart, out int strLen)
            {
                strStart = 0;
                strLen = 0;
                if (!EnsureAny() || Buf[Pos] != '"') return false;
                Pos++; // skip opening '"'
                int rel = 0;
                while (true)
                {
                    int scanStart = Pos + rel;
                    int q = Array.IndexOf(Buf, (byte)'"', scanStart, Len - scanStart);
                    if (q >= 0)
                    {
                        strStart = Pos;
                        strLen = q - Pos;
                        Pos = q + 1;
                        return true;
                    }
                    if (Eof) return false;
                    rel = Len - Pos;
                    CompactAndFill(rel + 4096);
                }
            }

            // Ensures the complete flat JSON object body {...} (Pos positioned right after '{') is contiguous in Buf.
            public bool ReadFlatObjectBody(out int bodyStart, out int bodyLen)
            {
                bodyStart = 0;
                bodyLen = 0;
                int rel = 0;
                while (true)
                {
                    int scanStart = Pos + rel;
                    int close = Array.IndexOf(Buf, (byte)'}', scanStart, Len - scanStart);
                    if (close >= 0)
                    {
                        bodyStart = Pos;
                        bodyLen = close - Pos;
                        Pos = close + 1;
                        return true;
                    }
                    if (Eof) return false;
                    rel = Len - Pos;
                    CompactAndFill(rel + 4096);
                }
            }
        }

        private static List<ManifestEntry> ParseEntriesFromUtf8Stream(
            Stream utf8Stream,
            HashSet<string> localFiles,
            bool includeCached,
            bool includeMissing)
        {
            int initialCap = (includeCached && !includeMissing && localFiles != null)
                ? Math.Min(Math.Max(localFiles.Count, 256), 65536)
                : 4096;
            var results = new List<ManifestEntry>(initialCap);

            // Build zero-allocation 64-bit ASCII hash prefilter when filtering by localFiles
            HashSet<ulong> localHashes = null;
            bool filterOnlyCached = includeCached && !includeMissing;
            bool filterOnlyMissing = !includeCached && includeMissing;
            bool canFastPrefilter = localFiles != null && (filterOnlyCached || filterOnlyMissing);
            if (canFastPrefilter)
            {
                localHashes = new HashSet<ulong>();
                foreach (string fn in localFiles)
                {
                    if (!string.IsNullOrEmpty(fn))
                        localHashes.Add(HashAsciiIgnoreCase(fn));
                }
            }

            var dirInterner = new Utf8StringInterner();
            var reader = new Utf8ChunkReader(utf8Stream, 65536);

            // Skip optional UTF-8 BOM
            if (reader.Ensure(3) && reader.Buf[0] == 0xEF && reader.Buf[1] == 0xBB && reader.Buf[2] == 0xBF)
                reader.Pos = 3;

            while (true)
            {
                // Scan forward to next '"' that begins an entry key
                if (!reader.EnsureAny()) break;
                int q = Array.IndexOf(reader.Buf, (byte)'"', reader.Pos, reader.Len - reader.Pos);
                if (q < 0)
                {
                    reader.Pos = reader.Len;
                    if (reader.Eof) break;
                    reader.CompactAndFill(1);
                    continue;
                }
                reader.Pos = q;

                if (!reader.ReadQuotedSpan(out int keyStart, out int keyLen))
                    break;

                // Keep key bytes safe across SkipWhitespace/peek by copying only if needed?
                // Wait: SkipWhitespace may compact Buf and invalidate keyStart!
                // So compact only if fewer than 16 bytes remain after key before checking ':' + '{'.
                // Even simpler: check inline if remaining >= 2, else save key slice.
                int savedKeyEnd = keyStart + keyLen;
                int probe = reader.Pos;
                while (probe < reader.Len && reader.Buf[probe] <= 0x20) probe++;
                if (probe + 1 >= reader.Len && !reader.Eof)
                {
                    // Compact while keeping keyStart..Len intact by temporarily rewinding Pos to keyStart
                    int keyOffsetFromPos = reader.Pos - keyStart;
                    reader.Pos = keyStart;
                    reader.CompactAndFill(keyOffsetFromPos + 64);
                    keyStart = 0;
                    reader.Pos = keyOffsetFromPos;
                    probe = reader.Pos;
                    while (probe < reader.Len && reader.Buf[probe] <= 0x20) probe++;
                }

                if (probe >= reader.Len || reader.Buf[probe] != ':')
                {
                    reader.Pos = probe;
                    continue;
                }
                probe++;
                while (probe < reader.Len && reader.Buf[probe] <= 0x20) probe++;
                if (probe >= reader.Len && !reader.Eof)
                {
                    int keyOffsetFromPos = probe - keyStart;
                    reader.Pos = keyStart;
                    reader.CompactAndFill(keyOffsetFromPos + 64);
                    keyStart = 0;
                    probe = keyOffsetFromPos;
                    while (probe < reader.Len && reader.Buf[probe] <= 0x20) probe++;
                }

                if (probe >= reader.Len || reader.Buf[probe] != '{')
                {
                    reader.Pos = probe;
                    continue;
                }

                // Move past '{' while keeping keyStart valid until body is read!
                int bodyRelOffset = (probe + 1) - keyStart;
                reader.Pos = keyStart;
                // Find closing '}' starting at keyStart + bodyRelOffset without invalidating keyStart
                int closeIdx = -1;
                int scanFrom = bodyRelOffset;
                while (true)
                {
                    int found = Array.IndexOf(reader.Buf, (byte)'}', reader.Pos + scanFrom, reader.Len - (reader.Pos + scanFrom));
                    if (found >= 0)
                    {
                        closeIdx = found;
                        break;
                    }
                    if (reader.Eof) break;
                    scanFrom = reader.Len - reader.Pos;
                    reader.CompactAndFill(scanFrom + 4096);
                }

                if (closeIdx < 0)
                    break;

                keyStart = reader.Pos;
                int bodyStart = keyStart + bodyRelOffset;
                int bodyLen = closeIdx - bodyStart;
                reader.Pos = closeIdx + 1;

                byte[] buf = reader.Buf;
                // Find last '/' in raw key bytes
                int slashIdx = -1;
                for (int i = keyStart + keyLen - 1; i >= keyStart; i--)
                {
                    if (buf[i] == '/') { slashIdx = i; break; }
                }

                int fnStart = slashIdx >= 0 ? slashIdx + 1 : keyStart;
                int fnLen = (keyStart + keyLen) - fnStart;

                bool keep;
                string fileName = null;
                if (includeCached && includeMissing)
                {
                    keep = true;
                }
                else if (localFiles == null)
                {
                    keep = includeMissing;
                }
                else
                {
                    // Fast zero-alloc hash prefilter for ASCII filenames
                    bool isAscii = true;
                    for (int i = fnStart; i < fnStart + fnLen; i++)
                    {
                        if (buf[i] >= 0x80) { isAscii = false; break; }
                    }

                    if (isAscii && localHashes != null)
                    {
                        ulong fnHash = HashAsciiIgnoreCase(buf, fnStart, fnLen);
                        if (!localHashes.Contains(fnHash))
                        {
                            // Guaranteed NOT in localFiles (zero string allocations!)
                            if (filterOnlyCached) continue;
                            keep = true; // filterOnlyMissing -> definitely missing
                        }
                        else
                        {
                            fileName = Encoding.UTF8.GetString(buf, fnStart, fnLen);
                            bool exists = localFiles.Contains(fileName);
                            keep = (exists && includeCached) || (!exists && includeMissing);
                        }
                    }
                    else
                    {
                        fileName = Encoding.UTF8.GetString(buf, fnStart, fnLen);
                        bool exists = localFiles.Contains(fileName);
                        keep = (exists && includeCached) || (!exists && includeMissing);
                    }
                }

                if (!keep) continue;

                if (fileName == null)
                    fileName = Encoding.UTF8.GetString(buf, fnStart, fnLen);
                string dir = slashIdx >= 0 ? dirInterner.GetOrAdd(buf, keyStart, slashIdx - keyStart) : string.Empty;
                string key = slashIdx >= 0 ? string.Concat(dir, "/", fileName) : fileName;

                ParseBodyFieldsUtf8(buf, bodyStart, bodyLen, out string hash, out long size, out int encType, out uint crc, out int downloadFlag);

                results.Add(new ManifestEntry
                {
                    Key = key,
                    Directory = dir,
                    FileName = fileName,
                    Hash = hash,
                    Size = size,
                    EncType = encType,
                    Crc = crc,
                    DownloadFlag = downloadFlag
                });
            }

            return results;
        }

        private static void ParseBodyFieldsUtf8(
            byte[] buf, int start, int len,
            out string hash, out long size, out int encType, out uint crc, out int downloadFlag)
        {
            hash = string.Empty;
            size = 0;
            encType = 0;
            crc = 0;
            downloadFlag = 0;

            int p = start;
            int end = start + len;
            while (p < end)
            {
                // Find field name opening quote
                while (p < end && buf[p] != '"') p++;
                if (p >= end) break;
                int nameStart = ++p;
                while (p < end && buf[p] != '"') p++;
                if (p >= end) break;
                int nameLen = p - nameStart;
                p++; // skip closing quote

                // Skip to ':'
                while (p < end && buf[p] != ':') p++;
                if (p >= end) break;
                p++; // skip ':'
                while (p < end && buf[p] <= 0x20) p++;
                if (p >= end) break;

                // Match field by length + first byte (size, enc, hash, crc, download)
                byte first = buf[nameStart];
                if (nameLen == 4 && first == 's' && buf[nameStart + 1] == 'i' && buf[nameStart + 2] == 'z' && buf[nameStart + 3] == 'e')
                {
                    size = ParseInt64Utf8(buf, ref p, end);
                }
                else if (nameLen == 3 && first == 'e' && buf[nameStart + 1] == 'n' && buf[nameStart + 2] == 'c')
                {
                    encType = (int)ParseInt64Utf8(buf, ref p, end);
                }
                else if (nameLen == 4 && first == 'h' && buf[nameStart + 1] == 'a' && buf[nameStart + 2] == 's' && buf[nameStart + 3] == 'h')
                {
                    if (buf[p] == '"')
                    {
                        int vStart = ++p;
                        while (p < end && buf[p] != '"') p++;
                        int vLen = p - vStart;
                        if (vLen > 0)
                            hash = Encoding.UTF8.GetString(buf, vStart, vLen);
                        if (p < end) p++;
                    }
                }
                else if (nameLen == 3 && first == 'c' && buf[nameStart + 1] == 'r' && buf[nameStart + 2] == 'c')
                {
                    crc = ParseUInt32Utf8(buf, ref p, end);
                }
                else if (nameLen == 8 && first == 'd' &&
                         buf[nameStart + 1] == 'o' && buf[nameStart + 2] == 'w' && buf[nameStart + 3] == 'n' &&
                         buf[nameStart + 4] == 'l' && buf[nameStart + 5] == 'o' && buf[nameStart + 6] == 'a' && buf[nameStart + 7] == 'd')
                {
                    downloadFlag = (int)ParseInt64Utf8(buf, ref p, end);
                }
                else
                {
                    // Skip unknown value (string or primitive)
                    if (buf[p] == '"')
                    {
                        p++;
                        while (p < end && buf[p] != '"') p++;
                        if (p < end) p++;
                    }
                    else
                    {
                        while (p < end && buf[p] != ',' && buf[p] != '}') p++;
                    }
                }
            }
        }

        private static long ParseInt64Utf8(byte[] buf, ref int p, int end)
        {
            long val = 0;
            while (p < end)
            {
                uint d = (uint)(buf[p] - '0');
                if (d > 9u) break;
                val = val * 10L + d;
                p++;
            }
            return val;
        }

        private static uint ParseUInt32Utf8(byte[] buf, ref int p, int end)
        {
            uint val = 0;
            while (p < end)
            {
                uint d = (uint)(buf[p] - '0');
                if (d > 9u) break;
                val = val * 10u + d;
                p++;
            }
            return val;
        }

        private static List<ManifestEntry> ParseEntriesFromJson(string json, HashSet<string> localFiles, bool includeCached, bool includeMissing)
        {
            if (string.IsNullOrEmpty(json))
                return new List<ManifestEntry>();

            var results = new List<ManifestEntry>(4096);
            var dirIntern = new Dictionary<string, string>(64, StringComparer.Ordinal);
            int len = json.Length;
            int p = 0;

            while (p < len)
            {
                int q = json.IndexOf('"', p);
                if (q < 0) break;
                int keyStart = q + 1;
                int qEnd = json.IndexOf('"', keyStart);
                if (qEnd < 0) break;
                p = qEnd + 1;

                while (p < len && json[p] <= ' ') p++;
                if (p >= len || json[p] != ':') continue;
                p++;
                while (p < len && json[p] <= ' ') p++;
                if (p >= len || json[p] != '{') continue;
                int bodyStart = p + 1;
                int bodyEnd = json.IndexOf('}', bodyStart);
                if (bodyEnd < 0) break;
                p = bodyEnd + 1;

                int slash = -1;
                for (int i = qEnd - 1; i >= keyStart; i--)
                {
                    if (json[i] == '/') { slash = i; break; }
                }

                string fileName = slash >= 0
                    ? json.Substring(slash + 1, qEnd - (slash + 1))
                    : json.Substring(keyStart, qEnd - keyStart);

                bool exists = localFiles != null && localFiles.Contains(fileName);
                if (!((exists && includeCached) || (!exists && includeMissing)))
                    continue;

                string dir = string.Empty;
                if (slash >= 0)
                {
                    string rawDir = json.Substring(keyStart, slash - keyStart);
                    if (!dirIntern.TryGetValue(rawDir, out dir))
                    {
                        dirIntern[rawDir] = rawDir;
                        dir = rawDir;
                    }
                }
                string key = slash >= 0 ? string.Concat(dir, "/", fileName) : fileName;

                ParseBodyFieldsChar(json, bodyStart, bodyEnd, out string hash, out long size, out int encType, out uint crc, out int dlFlag);

                results.Add(new ManifestEntry
                {
                    Key = key,
                    Directory = dir,
                    FileName = fileName,
                    Hash = hash,
                    Size = size,
                    EncType = encType,
                    Crc = crc,
                    DownloadFlag = dlFlag
                });
            }

            return results;
        }

        private static void ParseBodyFieldsChar(
            string s, int start, int end,
            out string hash, out long size, out int encType, out uint crc, out int downloadFlag)
        {
            hash = string.Empty;
            size = 0;
            encType = 0;
            crc = 0;
            downloadFlag = 0;

            int p = start;
            while (p < end)
            {
                while (p < end && s[p] != '"') p++;
                if (p >= end) break;
                int ns = ++p;
                while (p < end && s[p] != '"') p++;
                if (p >= end) break;
                int nl = p - ns;
                p++;
                while (p < end && s[p] != ':') p++;
                if (p >= end) break;
                p++;
                while (p < end && s[p] <= ' ') p++;
                if (p >= end) break;

                char first = s[ns];
                if (nl == 4 && first == 's' && s[ns + 1] == 'i' && s[ns + 2] == 'z' && s[ns + 3] == 'e')
                    size = ParseInt64Char(s, ref p, end);
                else if (nl == 3 && first == 'e' && s[ns + 1] == 'n' && s[ns + 2] == 'c')
                    encType = (int)ParseInt64Char(s, ref p, end);
                else if (nl == 4 && first == 'h' && s[ns + 1] == 'a' && s[ns + 2] == 's' && s[ns + 3] == 'h')
                {
                    if (s[p] == '"')
                    {
                        int vs = ++p;
                        while (p < end && s[p] != '"') p++;
                        if (p > vs) hash = s.Substring(vs, p - vs);
                        if (p < end) p++;
                    }
                }
                else if (nl == 3 && first == 'c' && s[ns + 1] == 'r' && s[ns + 2] == 'c')
                    crc = ParseUInt32Char(s, ref p, end);
                else if (nl == 8 && first == 'd' && string.CompareOrdinal(s, ns, "download", 0, 8) == 0)
                    downloadFlag = (int)ParseInt64Char(s, ref p, end);
                else if (s[p] == '"')
                {
                    p++;
                    while (p < end && s[p] != '"') p++;
                    if (p < end) p++;
                }
                else
                {
                    while (p < end && s[p] != ',' && s[p] != '}') p++;
                }
            }
        }

        private static long ParseInt64Char(string s, ref int p, int end)
        {
            long val = 0;
            while (p < end)
            {
                uint d = (uint)(s[p] - '0');
                if (d > 9u) break;
                val = val * 10L + d;
                p++;
            }
            return val;
        }

        private static uint ParseUInt32Char(string s, ref int p, int end)
        {
            uint val = 0;
            while (p < end)
            {
                uint d = (uint)(s[p] - '0');
                if (d > 9u) break;
                val = val * 10u + d;
                p++;
            }
            return val;
        }
    }
}
