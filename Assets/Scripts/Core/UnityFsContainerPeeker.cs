using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AgaViewer.Core
{
    /// <summary>
    /// Ultra-fast, thread-safe pure-C# UnityFS AssetBundle container peeker.
    /// Reads ONLY the UnityFS header, LZ4 BlocksInfo, and the specific LZ4 block(s) containing
    /// the SerializedFile header + AssetBundle (ClassID 142) m_Container table — skipping all
    /// mesh/texture/audio payloads and avoiding Unity main-thread AssetBundle.LoadFromStream overhead.
    /// Safe to run concurrently across all CPU cores via Parallel.For / Task.Run.
    /// Returns null on unsupported formats (e.g. LZMA) so caller can fall back to Unity's loader.
    /// </summary>
    public static class UnityFsContainerPeeker
    {
        private struct StorageBlock
        {
            public uint UncompressedSize;
            public uint CompressedSize;
            public ushort Flags;
            public long UncompressedStart;
            public long CompressedStart;
        }

        public static string[] TryPeekContainerPaths(string fullPath)
        {
            return TryPeekContainerPaths(fullPath, out _);
        }

        public static string[] TryPeekContainerPaths(string fullPath, out bool isDummyModel)
        {
            isDummyModel = false;
            if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
                return Array.Empty<string>();

            try
            {
                using (var stream = new AssetBundleEncStream(fullPath))
                {
                    return TryPeekFromStream(stream, detectDummy: true, out isDummyModel);
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Peeks m_Container asset paths directly from an in-memory header prefix (e.g. HTTP Range 0..16383)
        /// using the full file size from common.&lt;rev&gt; for exact AssetBundleEncStream XOR seed matching.
        /// </summary>
        public static string[] TryPeekContainerPathsFromPrefix(byte[] prefixBytes, long fullFileSize)
        {
            if (prefixBytes == null || prefixBytes.Length < 64)
                return null;

            try
            {
                using (var ms = new MemoryStream(prefixBytes, writable: false))
                using (var stream = new AssetBundleEncStream(ms, forceEncrypted: null, overrideFullLength: fullFileSize))
                {
                    return TryPeekFromStream(stream, detectDummy: false, out _);
                }
            }
            catch
            {
                return null;
            }
        }

        public static bool IsDummyAssetName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.Trim().ToLowerInvariant();
            if (n.Length < 4) return false;

            if (n.Contains("dummy") || n.Contains("dammy"))
            {
                // Ignore benign helper/rig/shadow utility names if they appear on a real model
                if (n.Contains("shadow") || n.Contains("bone") || n.Contains("loc") ||
                    n.Contains("node") || n.Contains("null") || n.Contains("mask") ||
                    n.Contains("alpha") || n.Contains("black") || n.Contains("white"))
                    return false;
                return true;
            }

            // Known COLOPL/AGA placeholder body/model IDs (including *_999_* mannequin textures/materials/meshes)
            if (n.StartsWith("chr0_000", StringComparison.Ordinal) ||
                n.StartsWith("chr1_000", StringComparison.Ordinal) ||
                n.StartsWith("chr1_999", StringComparison.Ordinal) ||
                n.StartsWith("fce1_999", StringComparison.Ordinal) ||
                n.StartsWith("hir1_999", StringComparison.Ordinal) ||
                n.StartsWith("arm1_999", StringComparison.Ordinal) ||
                n.StartsWith("leg1_999", StringComparison.Ordinal) ||
                n.StartsWith("shw1_999", StringComparison.Ordinal) ||
                n.StartsWith("fiw1_999", StringComparison.Ordinal) ||
                n.StartsWith("spa1_999", StringComparison.Ordinal) ||
                n.StartsWith("spa2_999", StringComparison.Ordinal) ||
                n.StartsWith("acs1_999", StringComparison.Ordinal) ||
                n.Contains("_999_01") ||
                n.Contains("skilltest") ||
                n.Contains("dummymodel") || n.Contains("dummy_model"))
                return true;

            return false;
        }

        private static string[] TryPeekFromStream(Stream stream, bool detectDummy, out bool isDummyModel)
        {
            isDummyModel = false;
            long streamLen = stream.Length;
            if (streamLen < 64) return null;

            byte[] headBuf = new byte[Math.Min(512, (int)streamLen)];
            stream.Seek(0, SeekOrigin.Begin);
            if (!ReadExact(stream, headBuf, 0, headBuf.Length)) return null;

            // Signature must be "UnityFS\0"
            if (headBuf[0] != 'U' || headBuf[1] != 'n' || headBuf[2] != 'i' || headBuf[3] != 't' ||
                headBuf[4] != 'y' || headBuf[5] != 'F' || headBuf[6] != 'S' || headBuf[7] != 0)
                return null;

            int pos = 8;
            uint bundleVer = ReadUInt32BE(headBuf, pos); pos += 4;
            pos = SkipNullTerm(headBuf, pos); if (pos < 0) return null; // unityVersion
            pos = SkipNullTerm(headBuf, pos); if (pos < 0) return null; // unityRevision
            if (pos + 20 > headBuf.Length) return null;

            // long totalSize = ReadInt64BE(headBuf, pos);
            pos += 8;
            uint csize = ReadUInt32BE(headBuf, pos); pos += 4;
            uint usize = ReadUInt32BE(headBuf, pos); pos += 4;
            uint flags = ReadUInt32BE(headBuf, pos); pos += 4;

            if (bundleVer >= 7)
                pos = (pos + 15) & ~15;

            if (csize == 0 || usize == 0 || usize > 8 * 1024 * 1024)
                return null;

            int comp = (int)(flags & 0x3Fu);
            bool atEnd = (flags & 0x80u) != 0;
            long biPos = atEnd ? (streamLen - csize) : pos;
            if (biPos < 0 || biPos + csize > streamLen) return null;

            byte[] biRaw = new byte[csize];
            stream.Seek(biPos, SeekOrigin.Begin);
            if (!ReadExact(stream, biRaw, 0, (int)csize)) return null;

            byte[] bi;
            if (comp == 0)
                bi = biRaw;
            else if (comp == 2 || comp == 3)
                bi = Lz4DecompressBlock(biRaw, (int)usize);
            else
                return null; // LZMA -> fallback to Unity

            if (bi == null) return null;

            long dataStart = atEnd ? pos : (pos + csize);
            if ((flags & 0x200u) != 0)
                dataStart = (dataStart + 15L) & ~15L;

            // Parse BlocksInfo: 16-byte hash, blockCount, blocks[], nodeCount, nodes[]
            int bp = 16;
            if (bp + 4 > bi.Length) return null;
            int bcount = ReadInt32BE(bi, bp); bp += 4;
            if (bcount <= 0 || bcount > 65536 || bp + bcount * 10 + 4 > bi.Length) return null;

            var blocks = new StorageBlock[bcount];
            long uAcc = 0;
            long cAcc = dataStart;
            for (int i = 0; i < bcount; i++)
            {
                uint bu = ReadUInt32BE(bi, bp); bp += 4;
                uint bc = ReadUInt32BE(bi, bp); bp += 4;
                ushort bf = ReadUInt16BE(bi, bp); bp += 2;
                blocks[i] = new StorageBlock
                {
                    UncompressedSize = bu,
                    CompressedSize = bc,
                    Flags = bf,
                    UncompressedStart = uAcc,
                    CompressedStart = cAcc
                };
                uAcc += bu;
                cAcc += bc;
            }

            int ncount = ReadInt32BE(bi, bp); bp += 4;
            long cabOff = 0, cabSize = 0;
            for (int i = 0; i < ncount; i++)
            {
                if (bp + 20 > bi.Length) break;
                long noff = ReadInt64BE(bi, bp); bp += 8;
                long nsize = ReadInt64BE(bi, bp); bp += 8;
                uint nflags = ReadUInt32BE(bi, bp); bp += 4;
                int z = Array.IndexOf(bi, (byte)0, bp);
                if (z < 0) return null;
                string nname = Encoding.UTF8.GetString(bi, bp, z - bp);
                bp = z + 1;
                if ((nflags & 4u) != 0 &&
                    !nname.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) &&
                    !nname.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
                {
                    cabOff = noff;
                    cabSize = nsize;
                    break;
                }
            }

            if (cabSize <= 20) return Array.Empty<string>();

            var blockCache = new Dictionary<int, byte[]>(4);

            byte[] ReadCab(long off, int len)
            {
                if (off < 0 || len <= 0 || off + len > cabSize) return null;
                long absS = cabOff + off;
                long absE = absS + len;
                byte[] outBuf = new byte[len];
                int dst = 0;

                for (int i = 0; i < blocks.Length; i++)
                {
                    var b = blocks[i];
                    long bs = b.UncompressedStart;
                    long be = bs + b.UncompressedSize;
                    if (be <= absS) continue;
                    if (bs >= absE) break;

                    if (!blockCache.TryGetValue(i, out byte[] dec))
                    {
                        int bcomp = b.Flags & 0x3F;
                        if (b.CompressedStart + b.CompressedSize > streamLen) return null;
                        byte[] rawB = new byte[b.CompressedSize];
                        stream.Seek(b.CompressedStart, SeekOrigin.Begin);
                        if (!ReadExact(stream, rawB, 0, (int)b.CompressedSize)) return null;

                        if (bcomp == 0) dec = rawB;
                        else if (bcomp == 2 || bcomp == 3) dec = Lz4DecompressBlock(rawB, (int)b.UncompressedSize);
                        else return null;

                        if (dec == null) return null;
                        blockCache[i] = dec;
                    }

                    int s0 = (int)(Math.Max(absS, bs) - bs);
                    int s1 = (int)(Math.Min(absE, be) - bs);
                    int copyLen = s1 - s0;
                    Buffer.BlockCopy(dec, s0, outBuf, dst, copyLen);
                    dst += copyLen;
                }
                return dst == len ? outBuf : null;
            }

            // Parse SerializedFile header
            int initRead = (int)Math.Min(cabSize, 4096L);
            byte[] hdr = ReadCab(0, initRead);
            if (hdr == null || hdr.Length < 20) return null;

            uint metaSize = ReadUInt32BE(hdr, 0);
            uint sfVer = ReadUInt32BE(hdr, 8);
            long dataOff = ReadUInt32BE(hdr, 12);
            bool littleEndian = hdr[16] == 0;
            int hp = 20;
            if (sfVer >= 22)
            {
                if (hdr.Length < 48) return null;
                metaSize = ReadUInt32BE(hdr, hp); hp += 4;
                hp += 8; // fileSize
                dataOff = ReadInt64BE(hdr, hp); hp += 8;
                hp += 8; // unknown
            }

            int need = hp + (int)metaSize + 64;
            if (need > 16 * 1024 * 1024) return null;
            if (need > hdr.Length)
            {
                hdr = ReadCab(0, (int)Math.Min(cabSize, (long)need));
                if (hdr == null) return null;
            }

            hp = SkipNullTerm(hdr, hp); if (hp < 0) return null; // unityVersion
            if (hp + 9 > hdr.Length) return null;
            hp += 4; // targetPlatform
            bool enableTt = hdr[hp++] != 0;
            int typeCount = ReadInt32(hdr, hp, littleEndian); hp += 4;
            if (typeCount < 0 || typeCount > 65536) return null;

            int[] typeClassIds = new int[typeCount];
            for (int i = 0; i < typeCount; i++)
            {
                if (hp + 23 > hdr.Length) return null;
                int cid = ReadInt32(hdr, hp, littleEndian); hp += 4;
                typeClassIds[i] = cid;
                hp += 3; // isStripped (1) + scriptTypeIndex (2)
                if (cid == 114) hp += 16; // scriptID
                hp += 16; // oldTypeHash
                if (enableTt)
                {
                    if (hp + 8 > hdr.Length) return null;
                    int ncnt = ReadInt32(hdr, hp, littleEndian); hp += 4;
                    int sblen = ReadInt32(hdr, hp, littleEndian); hp += 4;
                    int nodeSz = sfVer >= 19 ? 32 : 24;
                    hp += ncnt * nodeSz + sblen;
                    // Type dependencies (format 21+) are only serialized together with a type tree.
                    if (sfVer >= 21)
                    {
                        if (hp + 4 > hdr.Length) return null;
                        int depCnt = ReadInt32(hdr, hp, littleEndian); hp += 4;
                        if (depCnt < 0 || depCnt > 65536) return null;
                        hp += depCnt * 4;
                    }
                }
            }

            if (hp + 4 > hdr.Length) return null;
            int objCount = ReadInt32(hdr, hp, littleEndian); hp += 4;
            if (objCount < 0 || objCount > 500000) return null;

            long abOff = -1;
            int abSize = 0;
            List<(long off, int size)> namedCheckObjs = detectDummy ? new List<(long, int)>(16) : null;
            for (int i = 0; i < objCount; i++)
            {
                hp = (hp + 3) & ~3;
                long bstart;
                int bsize, tidx;
                if (sfVer >= 22)
                {
                    if (hp + 24 > hdr.Length) return null;
                    hp += 8; // pathID
                    bstart = ReadInt64(hdr, hp, littleEndian); hp += 8;
                    bsize = ReadInt32(hdr, hp, littleEndian); hp += 4;
                    tidx = ReadInt32(hdr, hp, littleEndian); hp += 4;
                }
                else
                {
                    if (hp + 20 > hdr.Length) return null;
                    hp += 8; // pathID
                    bstart = ReadUInt32(hdr, hp, littleEndian); hp += 4;
                    bsize = ReadInt32(hdr, hp, littleEndian); hp += 4;
                    tidx = ReadInt32(hdr, hp, littleEndian); hp += 4;
                }

                if (tidx >= 0 && tidx < typeClassIds.Length)
                {
                    int cid = typeClassIds[tidx];
                    if (cid == 142 && abOff < 0)
                    {
                        abOff = dataOff + bstart;
                        abSize = bsize;
                        if (!detectDummy) break;
                    }
                    else if (detectDummy && (cid == 21 || cid == 28 || cid == 43) && bsize >= 8 && namedCheckObjs.Count < 64)
                    {
                        // ClassID 21 = Material, 28 = Texture2D, 43 = Mesh (all start with m_Name string)
                        namedCheckObjs.Add((dataOff + bstart, bsize));
                    }
                }
            }

            if (abOff < 0 || abSize <= 0 || abSize > 8 * 1024 * 1024)
                return Array.Empty<string>();

            byte[] ab = ReadCab(abOff, abSize);
            if (ab == null) return null;

            // Parse AssetBundle (ClassID 142): m_Name, m_PreloadTable, m_Container
            int ap = 0;
            if (ap + 4 > ab.Length) return null;
            int nameLen = ReadInt32(ab, ap, littleEndian); ap += 4;
            if (nameLen < 0 || ap + nameLen > ab.Length) return null;
            ap += nameLen;
            ap = (ap + 3) & ~3;

            if (ap + 4 > ab.Length) return null;
            int preloadCnt = ReadInt32(ab, ap, littleEndian); ap += 4;
            if (preloadCnt < 0 || ap + preloadCnt * 12 > ab.Length) return null;
            ap += preloadCnt * 12;

            if (ap + 4 > ab.Length) return null;
            int contCnt = ReadInt32(ab, ap, littleEndian); ap += 4;
            if (contCnt < 0 || contCnt > 100000) return null;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>(contCnt);
            for (int i = 0; i < contCnt; i++)
            {
                if (ap + 4 > ab.Length) break;
                int slen = ReadInt32(ab, ap, littleEndian); ap += 4;
                if (slen < 0 || ap + slen > ab.Length) return null;
                string s = Encoding.UTF8.GetString(ab, ap, slen);
                ap += slen;
                ap = (ap + 3) & ~3;
                ap += 20; // AssetInfo: preloadIndex(4) + preloadSize(4) + PPtr(12)
                if (!string.IsNullOrEmpty(s) && seen.Add(s))
                    list.Add(s);
            }

            if (detectDummy && namedCheckObjs != null && namedCheckObjs.Count > 0)
            {
                bool isPartPrefabBundle = false;
                for (int i = 0; i < list.Count; i++)
                {
                    string p = list[i];
                    if (p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) &&
                        p.IndexOf("avatar/parts", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        isPartPrefabBundle = true;
                        break;
                    }
                }

                if (isPartPrefabBundle)
                {
                    for (int i = 0; i < namedCheckObjs.Count; i++)
                    {
                        var (oOff, oSz) = namedCheckObjs[i];
                        int readLen = Math.Min(oSz, 96);
                        byte[] head = ReadCab(oOff, readLen);
                        if (head == null || head.Length < 8) continue;
                        int nlen = ReadInt32(head, 0, littleEndian);
                        if (nlen <= 0 || nlen > head.Length - 4) continue;
                        string objName = Encoding.UTF8.GetString(head, 4, nlen);
                        if (IsDummyAssetName(objName))
                        {
                            isDummyModel = true;
                            break;
                        }
                    }
                }
            }

            return list.ToArray();
        }

        private static byte[] Lz4DecompressBlock(byte[] src, int uncompressedSize)
        {
            byte[] dst = new byte[uncompressedSize];
            int ip = 0, op = 0, slen = src.Length;
            while (ip < slen)
            {
                int token = src[ip++];
                int litLen = token >> 4;
                if (litLen == 15)
                {
                    while (ip < slen)
                    {
                        int b = src[ip++];
                        litLen += b;
                        if (b != 255) break;
                    }
                }
                if (litLen > 0)
                {
                    if (ip + litLen > slen || op + litLen > uncompressedSize) return null;
                    Buffer.BlockCopy(src, ip, dst, op, litLen);
                    ip += litLen;
                    op += litLen;
                }
                if (ip >= slen || op >= uncompressedSize) break;
                if (ip + 2 > slen) return null;
                int offset = src[ip] | (src[ip + 1] << 8);
                ip += 2;
                if (offset <= 0 || offset > op) return null;

                int matchLen = (token & 0x0F) + 4;
                if ((token & 0x0F) == 15)
                {
                    while (ip < slen)
                    {
                        int b = src[ip++];
                        matchLen += b;
                        if (b != 255) break;
                    }
                }
                if (op + matchLen > uncompressedSize) return null;
                int mpos = op - offset;
                for (int k = 0; k < matchLen; k++)
                    dst[op++] = dst[mpos++];
            }
            return dst;
        }

        private static bool ReadExact(Stream s, byte[] buf, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buf, offset + total, count - total);
                if (n <= 0) return false;
                total += n;
            }
            return true;
        }

        private static int SkipNullTerm(byte[] buf, int pos)
        {
            int z = Array.IndexOf(buf, (byte)0, pos);
            return z < 0 ? -1 : z + 1;
        }

        private static ushort ReadUInt16BE(byte[] b, int o) =>
            (ushort)((b[o] << 8) | b[o + 1]);

        private static uint ReadUInt32BE(byte[] b, int o) =>
            ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];

        private static int ReadInt32BE(byte[] b, int o) => (int)ReadUInt32BE(b, o);

        private static long ReadInt64BE(byte[] b, int o) =>
            ((long)ReadUInt32BE(b, o) << 32) | ReadUInt32BE(b, o + 4);

        private static uint ReadUInt32(byte[] b, int o, bool le) => le
            ? (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24))
            : ReadUInt32BE(b, o);

        private static int ReadInt32(byte[] b, int o, bool le) => (int)ReadUInt32(b, o, le);

        private static long ReadInt64(byte[] b, int o, bool le) => le
            ? ((long)ReadUInt32(b, o + 4, true) << 32) | ReadUInt32(b, o, true)
            : ReadInt64BE(b, o);
    }
}
