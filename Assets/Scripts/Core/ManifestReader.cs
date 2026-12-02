using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgaViewer.Core
{
    /// <summary>
    /// Decrypts and parses Alice Gear Aegis manifest files (common.<rev>, common-ext.<rev>, rev.<rev>)
    /// using AES-256-CBC + GZip matching IO.ManifestHelper.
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

        // Fast streaming regex for flat manifest entries: "key": { ... }
        private static readonly Regex EntryRegex = new Regex(
            "\"([^\"]+)\"\\s*:\\s*\\{([^}]*)\\}",
            RegexOptions.Compiled);

        private static readonly Regex SizeRegex = new Regex("\"size\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex EncRegex = new Regex("\"enc\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex HashRegex = new Regex("\"hash\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);

        public struct ManifestEntry
        {
            public string Key;
            public string Directory;
            public string FileName;
            public string Hash;
            public long Size;
            public int EncType;
        }

        public static string FindLatestManifestFile(string assetDir, string prefix)
        {
            if (string.IsNullOrEmpty(assetDir) || !Directory.Exists(assetDir))
                return null;

            string bestFile = null;
            int bestRev = -1;

            // Check root plus AGA Helper v0.625 subfolders (e.g. server_data/, pc/)
            var searchDirs = new List<string> { assetDir };
            string serverData = Path.Combine(assetDir, "server_data");
            if (Directory.Exists(serverData)) searchDirs.Add(serverData);
            string pcDir = Path.Combine(assetDir, "pc");
            if (Directory.Exists(pcDir)) searchDirs.Add(pcDir);
            string serverPc = Path.Combine(serverData, "pc");
            if (Directory.Exists(serverPc)) searchDirs.Add(serverPc);

            foreach (string dir in searchDirs)
            {
                try
                {
                    foreach (string file in Directory.GetFiles(dir, prefix + ".*"))
                    {
                        string name = Path.GetFileName(file);
                        if (!name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase))
                            continue;
                        string ext = name.Substring(prefix.Length + 1);
                        if (int.TryParse(ext, out int rev) && rev > bestRev)
                        {
                            bestRev = rev;
                            bestFile = file;
                        }
                    }
                }
                catch { }
            }
            return bestFile;
        }

        public static string DecryptToJson(string filePath)
        {
            return DecryptToJson(File.ReadAllBytes(filePath));
        }

        public static string DecryptToJson(byte[] encrypted)
        {
            // Support already-decrypted plain JSON manifests (e.g. saved by AGA Helper / custom tools)
            if (encrypted != null && encrypted.Length > 2)
            {
                int start = (encrypted.Length >= 3 && encrypted[0] == 0xEF && encrypted[1] == 0xBB && encrypted[2] == 0xBF) ? 3 : 0;
                if (encrypted[start] == '{')
                    return Encoding.UTF8.GetString(encrypted, start, encrypted.Length - start);
                // Plain GZip without AES wrapper
                if (encrypted[0] == 0x1F && encrypted[1] == 0x8B)
                {
                    using (var ms = new MemoryStream(encrypted))
                    using (var gz = new GZipStream(ms, CompressionMode.Decompress))
                    using (var sr = new StreamReader(gz, Encoding.UTF8))
                        return sr.ReadToEnd();
                }
            }

            byte[] gzBytes;

            using (var aes = Aes.Create())
            {
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.KeySize = 256;
                aes.BlockSize = 128;
                aes.Key = ManifestKey;
                aes.IV = ManifestIv;

                using (var dec = aes.CreateDecryptor())
                {
                    gzBytes = dec.TransformFinalBlock(encrypted, 0, encrypted.Length);
                }
            }

            using (var ms = new MemoryStream(gzBytes))
            using (var gz = new GZipStream(ms, CompressionMode.Decompress))
            using (var sr = new StreamReader(gz, Encoding.UTF8))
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
            return ParseCachedEntriesFromJson(DecryptToJson(manifestPath), localFiles);
        }

        public static List<ManifestEntry> ParseCachedEntries(string manifestPath, AssetBundleManager bundles)
        {
            var localFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in bundles.DiscoveredBundles)
                localFiles.Add(b.FileName);
            return ParseCachedEntriesFromJson(DecryptToJson(manifestPath), localFiles);
        }

        public static List<ManifestEntry> ParseCachedEntriesFromBytes(byte[] encryptedManifest, HashSet<string> localFiles)
        {
            return ParseCachedEntriesFromJson(DecryptToJson(encryptedManifest), localFiles);
        }

        public static List<ManifestEntry> ParseCachedEntriesFromJson(string json, HashSet<string> localFiles)
        {
            var results = new List<ManifestEntry>(4096);
            Match m = EntryRegex.Match(json);
            while (m.Success)
            {
                string key = m.Groups[1].Value;
                int slash = key.LastIndexOf('/');
                string fileName = slash >= 0 ? key.Substring(slash + 1) : key;

                if (localFiles.Contains(fileName))
                {
                    string body = m.Groups[2].Value;
                    var sm = SizeRegex.Match(body);
                    var em = EncRegex.Match(body);
                    var hm = HashRegex.Match(body);

                    results.Add(new ManifestEntry
                    {
                        Key = key,
                        Directory = slash >= 0 ? key.Substring(0, slash) : string.Empty,
                        FileName = fileName,
                        Hash = hm.Success ? hm.Groups[1].Value : string.Empty,
                        Size = sm.Success && long.TryParse(sm.Groups[1].Value, out long sz) ? sz : 0,
                        EncType = em.Success && int.TryParse(em.Groups[1].Value, out int enc) ? enc : 0
                    });
                }

                m = m.NextMatch();
            }

            return results;
        }
    }
}
