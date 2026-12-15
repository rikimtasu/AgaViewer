using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace AgaViewer.Core
{
    /// <summary>
    /// Ultra-fast, thread-safe, near-zero-allocation pure-C# UnityFS AssetBundle container peeker.
    /// Uses thread-local reusable scratch buffers, single-syscall prefix reads, fast BlockCopy LZ4,
    /// and exact minimal-byte Range fetching for remote CDN bundles (supporting both inline and
    /// tail-stored BlocksInfo).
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

        private sealed class PeekScratch
        {
            public byte[] FileBuf = new byte[65536];
            public byte[] BiRaw = new byte[16384];
            public byte[] Bi = new byte[32768];
            public byte[] CompBlock = new byte[65536];
            public byte[] CacheBuf0 = new byte[131072];
            public byte[] CacheBuf1 = new byte[131072];
            public int CacheIdx0 = -1;
            public int CacheIdx1 = -1;
            public int CacheLen0;
            public int CacheLen1;
            public int CacheNextSlot;
            public byte[] Hdr = new byte[16384];
            public byte[] Ab = new byte[16384];
            public byte[] DummyHead = new byte[128];
            public StorageBlock[] Blocks = new StorageBlock[64];
            public int[] TypeClassIds = new int[64];
            public readonly HashSet<string> Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly List<string> ResultList = new List<string>(32);
            public readonly List<(long off, int size)> NamedObjs = new List<(long, int)>(32);

            public void ResetBlockCache()
            {
                CacheIdx0 = -1;
                CacheIdx1 = -1;
                CacheLen0 = 0;
                CacheLen1 = 0;
                CacheNextSlot = 0;
            }

            public static byte[] EnsureCapacity(ref byte[] buf, int needed)
            {
                if (buf == null || buf.Length < needed)
                {
                    int cap = buf != null && buf.Length > 0 ? buf.Length : 4096;
                    while (cap < needed) cap *= 2;
                    buf = new byte[cap];
                }
                return buf;
            }
        }

        [ThreadStatic]
        private static PeekScratch t_scratch;

        private static PeekScratch GetScratch() => t_scratch ?? (t_scratch = new PeekScratch());

        public static string[] TryPeekContainerPaths(string fullPath)
        {
            return TryPeekContainerPaths(fullPath, out _);
        }

        public static string[] TryPeekContainerPaths(string fullPath, out bool isDummyModel)
        {
            isDummyModel = false;
            if (string.IsNullOrEmpty(fullPath))
                return Array.Empty<string>();

            try
            {
                // Minimal 4 KB FileStream buffer (avoids 64 KB buffer allocation per bundle) + single prefix read
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096))
                {
                    long rawFileLen = fs.Length;
                    if (rawFileLen < 64) return null;

                    var scratch = GetScratch();
                    int prefixLen = (int)Math.Min(rawFileLen, 32768L);
                    byte[] fileBuf = PeekScratch.EnsureCapacity(ref scratch.FileBuf, prefixLen);
                    int got = ReadUpTo(fs, fileBuf, 0, prefixLen);
                    if (got < 64) return null;

                    AssetBundleEncStream.DetectHeader(fileBuf, got, rawFileLen, null, out int dataOffset, out bool encrypted, out uint seed);
                    long streamLen = rawFileLen - dataOffset;
                    if (streamLen < 64) return null;

                    int prefValid = got - dataOffset;
                    if (prefValid < 64) return null;

                    // Decrypt [8..136) in-place inside our single prefix read
                    if (encrypted)
                        AssetBundleEncStream.ApplyCipher(fileBuf, dataOffset, prefValid, 0, seed);

                    var reader = new LocalBundleReader(fs, fileBuf, dataOffset, prefValid, streamLen, encrypted, seed);
                    return TryPeekCore(ref reader, scratch, detectDummy: true, out isDummyModel);
                }
            }
            catch (FileNotFoundException)
            {
                return Array.Empty<string>();
            }
            catch (DirectoryNotFoundException)
            {
                return Array.Empty<string>();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Fast, allocation-free UnityFS + LZ4 block integrity validator.
        /// Verifies the UnityFS header, BlocksInfo table, directory bounds, and every LZ4/raw storage
        /// block's token stream and uncompressed length without decompressing payload bytes.
        /// Catches truncated or mid-file corrupted bundles BEFORE passing them to Unity's native
        /// AssetBundle loader (which otherwise triggers a fatal C++ PersistentManager crash).
        /// </summary>
        public static bool ValidateBundleIntegrity(string fullPath, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(fullPath))
            {
                error = "empty path";
                return false;
            }

            try
            {
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536))
                {
                    long rawFileLen = fs.Length;
                    if (rawFileLen < 64)
                    {
                        error = $"file too small ({rawFileLen} B)";
                        return false;
                    }

                    var scratch = GetScratch();
                    int prefixLen = (int)Math.Min(rawFileLen, 4096L);
                    byte[] fileBuf = PeekScratch.EnsureCapacity(ref scratch.FileBuf, prefixLen);
                    int got = ReadUpTo(fs, fileBuf, 0, prefixLen);
                    if (got < 64)
                    {
                        error = "short header read";
                        return false;
                    }

                    AssetBundleEncStream.DetectHeader(fileBuf, got, rawFileLen, null, out int dataOffset, out bool encrypted, out uint seed);
                    long streamLen = rawFileLen - dataOffset;
                    int prefValid = got - dataOffset;
                    if (streamLen < 64 || prefValid < 64)
                    {
                        error = "header shorter than 64 B";
                        return false;
                    }

                    if (encrypted)
                        AssetBundleEncStream.ApplyCipher(fileBuf, dataOffset, prefValid, 0, seed);

                    int hOff = dataOffset;
                    // Allow legacy non-UnityFS bundles (UnityRaw/UnityWeb) without false positives
                    if (fileBuf[hOff] == 'U' && fileBuf[hOff + 1] == 'n' && fileBuf[hOff + 2] == 'i' &&
                        fileBuf[hOff + 3] == 't' && fileBuf[hOff + 4] == 'y')
                    {
                        if (fileBuf[hOff + 5] != 'F' || fileBuf[hOff + 6] != 'S' || fileBuf[hOff + 7] != 0)
                            return true;
                    }
                    else
                    {
                        error = "invalid UnityFS magic";
                        return false;
                    }

                    int headEnd = hOff + Math.Min(512, prefValid);
                    int pos = hOff + 8;
                    uint bundleVer = ReadUInt32BE(fileBuf, pos); pos += 4;
                    pos = SkipNullTerm(fileBuf, pos, headEnd);
                    if (pos < 0) { error = "unterminated player version"; return false; }
                    pos = SkipNullTerm(fileBuf, pos, headEnd);
                    if (pos < 0) { error = "unterminated engine version"; return false; }
                    if (pos + 20 > headEnd) { error = "truncated UnityFS header"; return false; }

                    long declaredBundleSize = ReadInt64BE(fileBuf, pos); pos += 8;
                    uint csize = ReadUInt32BE(fileBuf, pos); pos += 4;
                    uint usize = ReadUInt32BE(fileBuf, pos); pos += 4;
                    uint flags = ReadUInt32BE(fileBuf, pos); pos += 4;

                    if (declaredBundleSize <= 0 || declaredBundleSize > streamLen)
                    {
                        error = $"truncated bundle ({streamLen}/{declaredBundleSize} B)";
                        return false;
                    }

                    int relPos = pos - hOff;
                    if (bundleVer >= 7)
                        relPos = (relPos + 15) & ~15;

                    if (csize == 0 || usize == 0 || usize > 16u * 1024u * 1024u)
                    {
                        error = $"invalid BlocksInfo size (c={csize}, u={usize})";
                        return false;
                    }

                    int biComp = (int)(flags & 0x3Fu);
                    bool atEnd = (flags & 0x80u) != 0;
                    long biPos = atEnd ? (streamLen - csize) : relPos;
                    if (biPos < 0 || biPos + csize > streamLen)
                    {
                        error = "BlocksInfo out of file bounds";
                        return false;
                    }

                    var reader = new LocalBundleReader(fs, fileBuf, dataOffset, prefValid, streamLen, encrypted, seed);
                    byte[] biRaw;
                    int biRawOff;
                    if (biPos + csize <= prefValid)
                    {
                        biRaw = fileBuf;
                        biRawOff = dataOffset + (int)biPos;
                    }
                    else
                    {
                        biRaw = PeekScratch.EnsureCapacity(ref scratch.BiRaw, (int)csize);
                        biRawOff = 0;
                        if (!reader.ReadInto(biPos, biRaw, 0, (int)csize))
                        {
                            error = "failed reading BlocksInfo";
                            return false;
                        }
                    }

                    byte[] bi;
                    int biLen = (int)usize;
                    if (biComp == 0)
                    {
                        if (csize != usize) { error = "uncompressed BlocksInfo size mismatch"; return false; }
                        if (biRawOff == 0) bi = biRaw;
                        else
                        {
                            bi = PeekScratch.EnsureCapacity(ref scratch.Bi, biLen);
                            Buffer.BlockCopy(biRaw, biRawOff, bi, 0, biLen);
                        }
                    }
                    else if (biComp == 2 || biComp == 3)
                    {
                        if (!ValidateLz4Block(biRaw, biRawOff, (int)csize, biLen))
                        {
                            error = "corrupt BlocksInfo LZ4 stream";
                            return false;
                        }
                        bi = PeekScratch.EnsureCapacity(ref scratch.Bi, biLen);
                        if (!Lz4DecompressBlock(biRaw, biRawOff, (int)csize, bi, biLen))
                        {
                            error = "corrupt BlocksInfo LZ4 decode";
                            return false;
                        }
                    }
                    else
                    {
                        return true; // LZMA or unknown BlocksInfo compression
                    }

                    long dataStart = atEnd ? relPos : (relPos + csize);
                    if ((flags & 0x200u) != 0)
                        dataStart = (dataStart + 15L) & ~15L;

                    int bp = 16;
                    if (bp + 4 > biLen) { error = "truncated BlocksInfo block count"; return false; }
                    int bcount = ReadInt32BE(bi, bp); bp += 4;
                    if (bcount <= 0 || bcount > 65536 || bp + bcount * 10 + 4 > biLen)
                    {
                        error = $"invalid block count ({bcount})";
                        return false;
                    }

                    if (scratch.Blocks.Length < bcount)
                        scratch.Blocks = new StorageBlock[Math.Max(bcount, scratch.Blocks.Length * 2)];
                    StorageBlock[] blocks = scratch.Blocks;

                    long totalUncomp = 0;
                    long totalCompEnd = dataStart;
                    for (int i = 0; i < bcount; i++)
                    {
                        uint bu = ReadUInt32BE(bi, bp); bp += 4;
                        uint bc = ReadUInt32BE(bi, bp); bp += 4;
                        ushort bf = ReadUInt16BE(bi, bp); bp += 2;
                        if (bu == 0 || bc == 0)
                        {
                            error = $"block {i} has zero size";
                            return false;
                        }
                        blocks[i] = new StorageBlock
                        {
                            UncompressedSize = bu,
                            CompressedSize = bc,
                            Flags = bf,
                            UncompressedStart = totalUncomp,
                            CompressedStart = totalCompEnd
                        };
                        totalUncomp += bu;
                        totalCompEnd += bc;
                    }

                    long dataLimit = atEnd ? biPos : streamLen;
                    if (totalCompEnd > dataLimit)
                    {
                        error = $"storage blocks exceed file length ({totalCompEnd} > {dataLimit})";
                        return false;
                    }

                    int ncount = ReadInt32BE(bi, bp); bp += 4;
                    if (ncount < 0 || ncount > 4096)
                    {
                        error = $"invalid directory node count ({ncount})";
                        return false;
                    }
                    for (int i = 0; i < ncount; i++)
                    {
                        if (bp + 20 > biLen) { error = "truncated directory table"; return false; }
                        long nodeOff = ReadInt64BE(bi, bp); bp += 8;
                        long nodeSz = ReadInt64BE(bi, bp); bp += 8;
                        bp += 4; // nodeFlags
                        bp = SkipNullTerm(bi, bp, biLen);
                        if (bp < 0) { error = "unterminated directory node name"; return false; }
                        if (nodeOff < 0 || nodeSz < 0 || nodeOff > totalUncomp || nodeSz > totalUncomp - nodeOff)
                        {
                            error = $"directory node {i} out of uncompressed bounds";
                            return false;
                        }
                    }

                    // Sequentially verify every LZ4 / raw storage block without allocating or copying output
                    fs.Seek(dataOffset + dataStart, SeekOrigin.Begin);
                    for (int i = 0; i < bcount; i++)
                    {
                        int bc = (int)blocks[i].CompressedSize;
                        int bu = (int)blocks[i].UncompressedSize;
                        int bct = blocks[i].Flags & 0x3F;
                        long bStreamPos = blocks[i].CompressedStart;

                        if (bct == 0)
                        {
                            if (bc != bu)
                            {
                                error = $"raw block {i} size mismatch ({bc} != {bu})";
                                return false;
                            }
                            fs.Seek(bc, SeekOrigin.Current);
                        }
                        else if (bct == 2 || bct == 3)
                        {
                            byte[] blkBuf = PeekScratch.EnsureCapacity(ref scratch.CompBlock, bc);
                            if (ReadUpTo(fs, blkBuf, 0, bc) < bc)
                            {
                                error = $"block {i} truncated on disk";
                                return false;
                            }
                            if (encrypted && bStreamPos < AssetBundleEncStream.EncEndPos)
                                AssetBundleEncStream.ApplyCipher(blkBuf, 0, bc, bStreamPos, seed);
                            if (!ValidateLz4Block(blkBuf, 0, bc, bu))
                            {
                                error = $"corrupt LZ4 data in block {i}/{bcount}";
                                return false;
                            }
                        }
                        else
                        {
                            // LZMA or other codec: advance past block
                            fs.Seek(bc, SeekOrigin.Current);
                        }
                    }

                    return true;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool ValidateLz4Block(byte[] src, int srcOffset, int srcLen, int uncompressedSize)
        {
            int ip = srcOffset;
            int srcEnd = srcOffset + srcLen;
            int op = 0;

            while (ip < srcEnd)
            {
                int token = src[ip++];
                int litLen = token >> 4;
                if (litLen == 15)
                {
                    while (true)
                    {
                        if (ip >= srcEnd) return false;
                        int b = src[ip++];
                        litLen += b;
                        if (b != 255) break;
                    }
                }
                if (litLen > srcEnd - ip || litLen > uncompressedSize - op)
                    return false;
                ip += litLen;
                op += litLen;

                if (ip >= srcEnd)
                    break;

                if (ip + 2 > srcEnd)
                    return false;
                int offset = src[ip] | (src[ip + 1] << 8);
                ip += 2;
                if (offset <= 0 || offset > op)
                    return false;

                int matchLen = (token & 0x0F) + 4;
                if ((token & 0x0F) == 15)
                {
                    while (true)
                    {
                        if (ip >= srcEnd) return false;
                        int b = src[ip++];
                        matchLen += b;
                        if (b != 255) break;
                    }
                }
                if (matchLen > uncompressedSize - op)
                    return false;
                op += matchLen;
            }

            return ip == srcEnd && op == uncompressedSize;
        }

        /// <summary>
        /// Adaptive minimal-bandwidth remote UnityFS peeker with Streaming Partial LZ4 Prefix Decompression!
        /// Starts with a small initial Range (default 16 KB) to read UnityFS header, BlocksInfo, AND
        /// prefix-decompress the start of Block 0 — resolving most bundles in ONE single 16 KB request
        /// instead of blindly downloading 128-384 KB! Supports both inline and tail-stored (atEnd) BlocksInfo.
        /// </summary>
        public static async Task<string[]> TryPeekContainerPathsRemoteAsync(
            long fullFileSize,
            Func<long, long, Task<(byte[] data, long totalSize)>> fetchRangeAsync,
            int initialProbeBytes = 10240)
        {
            if (fetchRangeAsync == null) return null;

            try
            {
                long firstEnd = fullFileSize > 0 ? Math.Min(initialProbeBytes - 1, fullFileSize - 1) : (initialProbeBytes - 1);
                if (firstEnd < 63) return null;

                var first = await fetchRangeAsync(0, firstEnd).ConfigureAwait(false);
                if (first.data == null || first.data.Length < 64) return null;

                long rawTotal = first.totalSize > 0 ? first.totalSize : (fullFileSize > 0 ? fullFileSize : first.data.Length);
                var segs = new RemoteSegmentStore(rawTotal, fetchRangeAsync);
                segs.AddSegment(0, first.data);

                AssetBundleEncStream.DetectHeader(first.data, first.data.Length, rawTotal, null, out int dataOffset, out bool encrypted, out uint seed);
                segs.Configure(dataOffset, encrypted, seed);

                long streamLen = rawTotal - dataOffset;
                if (streamLen < 64) return null;

                int headLen = (int)Math.Min(512L, streamLen);
                byte[] headBuf = await segs.ReadExactAsync(0, headLen).ConfigureAwait(false);
                if (headBuf == null) return null;

                if (headBuf[0] != 'U' || headBuf[1] != 'n' || headBuf[2] != 'i' || headBuf[3] != 't' ||
                    headBuf[4] != 'y' || headBuf[5] != 'F' || headBuf[6] != 'S' || headBuf[7] != 0)
                    return null;

                int pos = 8;
                uint bundleVer = ReadUInt32BE(headBuf, pos); pos += 4;
                pos = SkipNullTerm(headBuf, pos, headLen); if (pos < 0) return null;
                pos = SkipNullTerm(headBuf, pos, headLen); if (pos < 0) return null;
                if (pos + 20 > headLen) return null;

                pos += 8; // totalSize
                uint csize = ReadUInt32BE(headBuf, pos); pos += 4;
                uint usize = ReadUInt32BE(headBuf, pos); pos += 4;
                uint flags = ReadUInt32BE(headBuf, pos); pos += 4;

                if (bundleVer >= 7) pos = (pos + 15) & ~15;
                if (csize == 0 || usize == 0 || usize > 8 * 1024 * 1024) return null;

                int comp = (int)(flags & 0x3Fu);
                bool atEnd = (flags & 0x80u) != 0;
                long biPos = atEnd ? (streamLen - csize) : pos;
                if (biPos < 0 || biPos + csize > streamLen) return null;

                byte[] biRaw = await segs.ReadExactAsync(biPos, (int)csize).ConfigureAwait(false);
                if (biRaw == null) return null;

                byte[] bi;
                if (comp == 0) bi = biRaw;
                else if (comp == 2 || comp == 3)
                {
                    bi = new byte[usize];
                    if (!Lz4DecompressBlock(biRaw, 0, (int)csize, bi, (int)usize)) return null;
                }
                else return null;

                long dataStart = atEnd ? pos : (pos + csize);
                if ((flags & 0x200u) != 0) dataStart = (dataStart + 15L) & ~15L;

                int bp = 16;
                if (bp + 4 > bi.Length) return null;
                int bcount = ReadInt32BE(bi, bp); bp += 4;
                if (bcount <= 0 || bcount > 65536 || bp + bcount * 10 + 4 > bi.Length) return null;

                var blocks = new StorageBlock[bcount];
                long uAcc = 0, cAcc = dataStart;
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
                    if ((nflags & 4u) != 0 && !EndsWithAsciiIgnoreCase(bi, bp, z - bp, ".resS") && !EndsWithAsciiIgnoreCase(bi, bp, z - bp, ".resource"))
                    {
                        cabOff = noff;
                        cabSize = nsize;
                        break;
                    }
                    bp = z + 1;
                }

                if (cabSize <= 20) return Array.Empty<string>();

                // Cache stores (decompressed buffer, validDecompressedLength) per block so partial prefix decodes are reused!
                var blockCache = new Dictionary<int, (byte[] buf, int validLen)>(4);

                async Task<byte[]> ReadCabAsync(long off, int len)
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

                        int s0 = (int)(Math.Max(absS, bs) - bs);
                        int s1 = (int)(Math.Min(absE, be) - bs);

                        if (!blockCache.TryGetValue(i, out var cached) || cached.validLen < s1)
                        {
                            int bcomp = b.Flags & 0x3F;
                            if (b.CompressedStart + b.CompressedSize > streamLen) return null;
                            int uSize = (int)b.UncompressedSize;
                            int cSize = (int)b.CompressedSize;

                            if (bcomp == 0)
                            {
                                // Uncompressed block: fetch ONLY up to s1!
                                byte[] rawB = await segs.ReadExactAsync(b.CompressedStart, s1).ConfigureAwait(false);
                                if (rawB == null) return null;
                                cached = (rawB, s1);
                                blockCache[i] = cached;
                            }
                            else if (bcomp == 2 || bcomp == 3)
                            {
                                byte[] decBuf = cached.buf ?? new byte[uSize];
                                int produced = 0;
                                bool satisfied = false;

                                // Step 1: Try partial LZ4 prefix decompression using ALREADY-FETCHED bytes (0 extra HTTP requests!)
                                int availComp = segs.GetAvailableContiguousLength(b.CompressedStart, cSize);
                                if (availComp > 0)
                                {
                                    byte[] partialRaw = segs.TryReadCached(b.CompressedStart, availComp);
                                    if (partialRaw != null)
                                    {
                                        satisfied = Lz4DecompressPrefix(partialRaw, 0, availComp, decBuf, uSize, s1, out produced);
                                    }
                                }

                                // Step 2: If more compressed bytes are needed, estimate minimal fetch window first (when s1 << uSize),
                                // falling back to full block only if required.
                                if (!satisfied)
                                {
                                    int wantComp;
                                    if (s1 < (uSize >> 1))
                                    {
                                        // Use actual observed compression ratio from the partial prefix!
                                        int est;
                                        if (produced > 512 && availComp > 256)
                                        {
                                            double ratio = (double)availComp / produced;
                                            est = (int)(s1 * ratio * 1.25) + 2048;
                                            if (est <= availComp + 1024) est = availComp + 4096;
                                        }
                                        else
                                        {
                                            est = Math.Max(availComp + 8192, (s1 >> 1) + 4096);
                                        }
                                        wantComp = Math.Min(cSize, est);
                                    }
                                    else
                                    {
                                        wantComp = cSize;
                                    }

                                    byte[] rawB = await segs.ReadExactAsync(b.CompressedStart, wantComp).ConfigureAwait(false);
                                    if (rawB == null) return null;
                                    satisfied = Lz4DecompressPrefix(rawB, 0, wantComp, decBuf, uSize, s1, out produced);

                                    if (!satisfied && wantComp < cSize)
                                    {
                                        rawB = await segs.ReadExactAsync(b.CompressedStart, cSize).ConfigureAwait(false);
                                        if (rawB == null) return null;
                                        satisfied = Lz4DecompressPrefix(rawB, 0, cSize, decBuf, uSize, s1, out produced);
                                    }
                                }

                                if (!satisfied) return null;
                                cached = (decBuf, Math.Max(cached.validLen, produced));
                                blockCache[i] = cached;
                            }
                            else return null;
                        }

                        int copyLen = s1 - s0;
                        Buffer.BlockCopy(cached.buf, s0, outBuf, dst, copyLen);
                        dst += copyLen;
                    }
                    return dst == len ? outBuf : null;
                }

                // Read SerializedFile header (4 KB initially)
                int initRead = (int)Math.Min(cabSize, 4096L);
                byte[] hdr = await ReadCabAsync(0, initRead).ConfigureAwait(false);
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
                    hp += 8;
                    dataOff = ReadInt64BE(hdr, hp); hp += 8;
                    hp += 8;
                }

                int need = hp + (int)metaSize + 64;
                if (need > 16 * 1024 * 1024) return null;
                if (need > hdr.Length)
                {
                    hdr = await ReadCabAsync(0, (int)Math.Min(cabSize, (long)need)).ConfigureAwait(false);
                    if (hdr == null) return null;
                }

                if (!TryFindAssetBundleObject(hdr, hdr.Length, hp, sfVer, dataOff, littleEndian, null, out long abOff, out int abSize))
                    return null;

                if (abOff < 0 || abSize <= 0 || abSize > 8 * 1024 * 1024)
                    return Array.Empty<string>();

                byte[] ab = await ReadCabAsync(abOff, abSize).ConfigureAwait(false);
                if (ab == null) return null;

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var list = new List<string>(16);
                if (!ParseAssetBundleContainer(ab, ab.Length, littleEndian, seen, list))
                    return null;
                return list.ToArray();
            }
            catch
            {
                return null;
            }
        }

        private sealed class RemoteSegmentStore
        {
            private readonly long _rawTotal;
            private readonly Func<long, long, Task<(byte[] data, long totalSize)>> _fetch;
            private readonly List<(long rawStart, byte[] data)> _segments = new List<(long, byte[])>(4);
            private int _dataOffset;
            private bool _encrypted;
            private uint _seed;

            public RemoteSegmentStore(long rawTotal, Func<long, long, Task<(byte[] data, long totalSize)>> fetch)
            {
                _rawTotal = rawTotal;
                _fetch = fetch;
            }

            public void Configure(int dataOffset, bool encrypted, uint seed)
            {
                _dataOffset = dataOffset;
                _encrypted = encrypted;
                _seed = seed;
            }

            public void AddSegment(long rawStart, byte[] data)
            {
                if (data != null && data.Length > 0)
                    _segments.Add((rawStart, data));
            }

            public int GetAvailableContiguousLength(long streamPos, int maxCount)
            {
                long rawStart = streamPos + _dataOffset;
                long cur = rawStart;
                long limit = rawStart + maxCount;
                while (cur < limit)
                {
                    long next = cur;
                    for (int i = 0; i < _segments.Count; i++)
                    {
                        var seg = _segments[i];
                        long segEnd = seg.rawStart + seg.data.Length;
                        if (cur >= seg.rawStart && segEnd > next)
                            next = segEnd;
                    }
                    if (next == cur) break;
                    cur = next;
                }
                return (int)Math.Min(maxCount, cur - rawStart);
            }

            public byte[] TryReadCached(long streamPos, int count)
            {
                if (count <= 0) return Array.Empty<byte>();
                long rawStart = streamPos + _dataOffset;
                byte[] dst = new byte[count];
                int filled = 0;
                long curRaw = rawStart;
                while (filled < count)
                {
                    bool found = false;
                    for (int i = 0; i < _segments.Count; i++)
                    {
                        var seg = _segments[i];
                        long segEnd = seg.rawStart + seg.data.Length;
                        if (curRaw >= seg.rawStart && curRaw < segEnd)
                        {
                            int take = (int)Math.Min(count - filled, segEnd - curRaw);
                            Buffer.BlockCopy(seg.data, (int)(curRaw - seg.rawStart), dst, filled, take);
                            filled += take;
                            curRaw += take;
                            found = true;
                            break;
                        }
                    }
                    if (!found) return null;
                }
                if (_encrypted && streamPos < AssetBundleEncStream.EncEndPos)
                    AssetBundleEncStream.ApplyCipher(dst, 0, count, streamPos, _seed);
                return dst;
            }

            public async Task<bool> EnsureRangeAsync(long streamStart, long streamEnd)
            {
                long rawS = streamStart + _dataOffset;
                long rawE = streamEnd + _dataOffset;
                if (rawS < 0 || rawE >= _rawTotal || rawE < rawS) return false;
                if (GetAvailableContiguousLength(streamStart, (int)(streamEnd - streamStart + 1)) >= (int)(streamEnd - streamStart + 1))
                    return true;

                // Trim already-fetched leading prefix across all cached segments so we NEVER re-download bytes!
                long reqS = rawS;
                while (reqS <= rawE)
                {
                    long advanced = reqS;
                    for (int i = 0; i < _segments.Count; i++)
                    {
                        var seg = _segments[i];
                        long segEnd = seg.rawStart + seg.data.Length;
                        if (reqS >= seg.rawStart && segEnd > advanced)
                            advanced = segEnd;
                    }
                    if (advanced == reqS) break;
                    reqS = advanced;
                }
                if (reqS > rawE) return true;

                var fetched = await _fetch(reqS, rawE).ConfigureAwait(false);
                if (fetched.data == null || fetched.data.Length == 0) return false;
                _segments.Add((reqS, fetched.data));
                return true;
            }

            public async Task<byte[]> ReadExactAsync(long streamPos, int count)
            {
                if (count <= 0) return Array.Empty<byte>();
                if (!await EnsureRangeAsync(streamPos, streamPos + count - 1).ConfigureAwait(false))
                    return null;

                long rawStart = streamPos + _dataOffset;
                byte[] dst = new byte[count];
                int filled = 0;
                long curRaw = rawStart;

                while (filled < count)
                {
                    bool found = false;
                    for (int i = 0; i < _segments.Count; i++)
                    {
                        var seg = _segments[i];
                        long segEnd = seg.rawStart + seg.data.Length;
                        if (curRaw >= seg.rawStart && curRaw < segEnd)
                        {
                            int take = (int)Math.Min(count - filled, segEnd - curRaw);
                            Buffer.BlockCopy(seg.data, (int)(curRaw - seg.rawStart), dst, filled, take);
                            filled += take;
                            curRaw += take;
                            found = true;
                            break;
                        }
                    }
                    if (!found) return null;
                }

                if (_encrypted && streamPos < AssetBundleEncStream.EncEndPos)
                    AssetBundleEncStream.ApplyCipher(dst, 0, count, streamPos, _seed);

                return dst;
            }
        }

        public static bool IsDummyAssetName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;

            // Trim whitespace without allocating a new string
            int start = 0;
            int end = name.Length;
            while (start < end && char.IsWhiteSpace(name[start])) start++;
            while (end > start && char.IsWhiteSpace(name[end - 1])) end--;
            int len = end - start;
            if (len < 4) return false;

            if (ContainsIgnoreCase(name, start, len, "dummy") || ContainsIgnoreCase(name, start, len, "dammy"))
            {
                if (ContainsIgnoreCase(name, start, len, "shadow") ||
                    ContainsIgnoreCase(name, start, len, "bone") ||
                    ContainsIgnoreCase(name, start, len, "loc") ||
                    ContainsIgnoreCase(name, start, len, "node") ||
                    ContainsIgnoreCase(name, start, len, "null") ||
                    ContainsIgnoreCase(name, start, len, "mask") ||
                    ContainsIgnoreCase(name, start, len, "alpha") ||
                    ContainsIgnoreCase(name, start, len, "black") ||
                    ContainsIgnoreCase(name, start, len, "white"))
                    return false;
                return true;
            }

            if (StartsWithIgnoreCase(name, start, len, "chr0_000") ||
                StartsWithIgnoreCase(name, start, len, "chr1_000") ||
                StartsWithIgnoreCase(name, start, len, "chr1_999") ||
                StartsWithIgnoreCase(name, start, len, "fce1_999") ||
                StartsWithIgnoreCase(name, start, len, "hir1_999") ||
                StartsWithIgnoreCase(name, start, len, "arm1_999") ||
                StartsWithIgnoreCase(name, start, len, "leg1_999") ||
                StartsWithIgnoreCase(name, start, len, "shw1_999") ||
                StartsWithIgnoreCase(name, start, len, "fiw1_999") ||
                StartsWithIgnoreCase(name, start, len, "spa1_999") ||
                StartsWithIgnoreCase(name, start, len, "spa2_999") ||
                StartsWithIgnoreCase(name, start, len, "acs1_999") ||
                ContainsIgnoreCase(name, start, len, "_999_01") ||
                ContainsIgnoreCase(name, start, len, "skilltest") ||
                ContainsIgnoreCase(name, start, len, "dummymodel") ||
                ContainsIgnoreCase(name, start, len, "dummy_model"))
                return true;

            return false;
        }

        private static bool StartsWithIgnoreCase(string s, int start, int len, string prefix)
        {
            return len >= prefix.Length && string.Compare(s, start, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) == 0;
        }

        private static bool ContainsIgnoreCase(string s, int start, int len, string needle)
        {
            return s.IndexOf(needle, start, len, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private struct LocalBundleReader
        {
            private readonly FileStream _fs;
            public readonly byte[] PrefixBuf;
            public readonly int PrefixOffset;
            public readonly int PrefixValidLen;
            public readonly long StreamLen;
            private readonly bool _encrypted;
            private readonly uint _seed;

            public LocalBundleReader(FileStream fs, byte[] prefixBuf, int prefixOffset, int prefixValidLen, long streamLen, bool encrypted, uint seed)
            {
                _fs = fs;
                PrefixBuf = prefixBuf;
                PrefixOffset = prefixOffset;
                PrefixValidLen = prefixValidLen;
                StreamLen = streamLen;
                _encrypted = encrypted;
                _seed = seed;
            }

            public bool ReadInto(long streamPos, byte[] dst, int dstOffset, int count)
            {
                if (streamPos < 0 || count < 0 || streamPos + count > StreamLen)
                    return false;
                if (count == 0) return true;

                // Fast path: fully served from single in-memory prefix read (ZERO syscalls!)
                if (streamPos + count <= PrefixValidLen)
                {
                    Buffer.BlockCopy(PrefixBuf, PrefixOffset + (int)streamPos, dst, dstOffset, count);
                    return true;
                }

                if (_fs == null)
                    return false;

                int copied = 0;
                if (streamPos < PrefixValidLen)
                {
                    int fromPrefix = (int)(PrefixValidLen - streamPos);
                    if (fromPrefix > count) fromPrefix = count;
                    Buffer.BlockCopy(PrefixBuf, PrefixOffset + (int)streamPos, dst, dstOffset, fromPrefix);
                    copied = fromPrefix;
                }

                int rem = count - copied;
                if (rem > 0)
                {
                    long nextPos = streamPos + copied;
                    _fs.Seek(PrefixOffset + nextPos, SeekOrigin.Begin);
                    int got = ReadUpTo(_fs, dst, dstOffset + copied, rem);
                    if (got < rem) return false;
                    if (_encrypted && nextPos < AssetBundleEncStream.EncEndPos)
                        AssetBundleEncStream.ApplyCipher(dst, dstOffset + copied, rem, nextPos, _seed);
                }
                return true;
            }
        }

        private static string[] TryPeekCore(ref LocalBundleReader reader, PeekScratch scratch, bool detectDummy, out bool isDummyModel)
        {
            isDummyModel = false;
            long streamLen = reader.StreamLen;
            if (streamLen < 64) return null;

            // Header lives directly at reader.PrefixBuf[reader.PrefixOffset..] — ZERO copy!
            byte[] headBuf = reader.PrefixBuf;
            int hOff = reader.PrefixOffset;
            int headEnd = hOff + Math.Min(512, reader.PrefixValidLen);

            if (headBuf[hOff] != 'U' || headBuf[hOff + 1] != 'n' || headBuf[hOff + 2] != 'i' || headBuf[hOff + 3] != 't' ||
                headBuf[hOff + 4] != 'y' || headBuf[hOff + 5] != 'F' || headBuf[hOff + 6] != 'S' || headBuf[hOff + 7] != 0)
                return null;

            int pos = hOff + 8;
            uint bundleVer = ReadUInt32BE(headBuf, pos); pos += 4;
            pos = SkipNullTerm(headBuf, pos, headEnd); if (pos < 0) return null;
            pos = SkipNullTerm(headBuf, pos, headEnd); if (pos < 0) return null;
            if (pos + 20 > headEnd) return null;

            pos += 8; // totalSize
            uint csize = ReadUInt32BE(headBuf, pos); pos += 4;
            uint usize = ReadUInt32BE(headBuf, pos); pos += 4;
            uint flags = ReadUInt32BE(headBuf, pos); pos += 4;

            int relPos = pos - hOff;
            if (bundleVer >= 7)
                relPos = (relPos + 15) & ~15;

            if (csize == 0 || usize == 0 || usize > 8 * 1024 * 1024)
                return null;

            int comp = (int)(flags & 0x3Fu);
            bool atEnd = (flags & 0x80u) != 0;
            long biPos = atEnd ? (streamLen - csize) : relPos;
            if (biPos < 0 || biPos + csize > streamLen) return null;

            byte[] biRaw;
            int biRawOff;
            if (biPos + csize <= reader.PrefixValidLen)
            {
                biRaw = reader.PrefixBuf;
                biRawOff = reader.PrefixOffset + (int)biPos;
            }
            else
            {
                biRaw = PeekScratch.EnsureCapacity(ref scratch.BiRaw, (int)csize);
                biRawOff = 0;
                if (!reader.ReadInto(biPos, biRaw, 0, (int)csize)) return null;
            }

            byte[] bi;
            int biLen = (int)usize;
            if (comp == 0)
            {
                if (biRawOff == 0) bi = biRaw;
                else
                {
                    bi = PeekScratch.EnsureCapacity(ref scratch.Bi, biLen);
                    Buffer.BlockCopy(biRaw, biRawOff, bi, 0, biLen);
                }
            }
            else if (comp == 2 || comp == 3)
            {
                bi = PeekScratch.EnsureCapacity(ref scratch.Bi, biLen);
                if (!Lz4DecompressBlock(biRaw, biRawOff, (int)csize, bi, biLen))
                    return null;
            }
            else
            {
                return null; // LZMA -> fallback to Unity
            }

            long dataStart = atEnd ? relPos : (relPos + csize);
            if ((flags & 0x200u) != 0)
                dataStart = (dataStart + 15L) & ~15L;

            int bp = 16;
            if (bp + 4 > biLen) return null;
            int bcount = ReadInt32BE(bi, bp); bp += 4;
            if (bcount <= 0 || bcount > 65536 || bp + bcount * 10 + 4 > biLen) return null;

            if (scratch.Blocks.Length < bcount)
                scratch.Blocks = new StorageBlock[Math.Max(bcount, scratch.Blocks.Length * 2)];
            StorageBlock[] blocks = scratch.Blocks;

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
                if (bp + 20 > biLen) break;
                long noff = ReadInt64BE(bi, bp); bp += 8;
                long nsize = ReadInt64BE(bi, bp); bp += 8;
                uint nflags = ReadUInt32BE(bi, bp); bp += 4;
                int z = Array.IndexOf(bi, (byte)0, bp, biLen - bp);
                if (z < 0) return null;
                int nlen = z - bp;
                if ((nflags & 4u) != 0 &&
                    !EndsWithAsciiIgnoreCase(bi, bp, nlen, ".resS") &&
                    !EndsWithAsciiIgnoreCase(bi, bp, nlen, ".resource"))
                {
                    cabOff = noff;
                    cabSize = nsize;
                    break;
                }
                bp = z + 1;
            }

            if (cabSize <= 20) return Array.Empty<string>();

            scratch.ResetBlockCache();

            // Parse SerializedFile header into scratch.Hdr
            int initRead = (int)Math.Min(cabSize, 4096L);
            byte[] hdr = PeekScratch.EnsureCapacity(ref scratch.Hdr, initRead);
            if (!ReadCabInto(ref reader, scratch, blocks, bcount, cabOff, cabSize, 0, hdr, initRead))
                return null;
            if (initRead < 20) return null;

            uint metaSize = ReadUInt32BE(hdr, 0);
            uint sfVer = ReadUInt32BE(hdr, 8);
            long dataOff = ReadUInt32BE(hdr, 12);
            bool littleEndian = hdr[16] == 0;
            int hp = 20;
            if (sfVer >= 22)
            {
                if (initRead < 48) return null;
                metaSize = ReadUInt32BE(hdr, hp); hp += 4;
                hp += 8;
                dataOff = ReadInt64BE(hdr, hp); hp += 8;
                hp += 8;
            }

            int hdrLen = initRead;
            int need = hp + (int)metaSize + 64;
            if (need > 16 * 1024 * 1024) return null;
            if (need > hdrLen)
            {
                hdrLen = (int)Math.Min(cabSize, (long)need);
                hdr = PeekScratch.EnsureCapacity(ref scratch.Hdr, hdrLen);
                if (!ReadCabInto(ref reader, scratch, blocks, bcount, cabOff, cabSize, 0, hdr, hdrLen))
                    return null;
            }

            var namedObjs = detectDummy ? scratch.NamedObjs : null;
            namedObjs?.Clear();

            if (!TryFindAssetBundleObject(hdr, hdrLen, hp, sfVer, dataOff, littleEndian, namedObjs, out long abOff, out int abSize, scratch))
                return null;

            if (abOff < 0 || abSize <= 0 || abSize > 8 * 1024 * 1024)
                return Array.Empty<string>();

            byte[] ab = PeekScratch.EnsureCapacity(ref scratch.Ab, abSize);
            if (!ReadCabInto(ref reader, scratch, blocks, bcount, cabOff, cabSize, abOff, ab, abSize))
                return null;

            scratch.Seen.Clear();
            scratch.ResultList.Clear();
            if (!ParseAssetBundleContainer(ab, abSize, littleEndian, scratch.Seen, scratch.ResultList))
                return null;

            if (detectDummy && namedObjs != null && namedObjs.Count > 0)
            {
                bool isPartPrefabBundle = false;
                var list = scratch.ResultList;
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
                    byte[] dummyHead = scratch.DummyHead;
                    for (int i = 0; i < namedObjs.Count; i++)
                    {
                        var (oOff, oSz) = namedObjs[i];
                        int readLen = Math.Min(oSz, 96);
                        if (readLen < 8) continue;
                        if (!ReadCabInto(ref reader, scratch, blocks, bcount, cabOff, cabSize, oOff, dummyHead, readLen))
                            continue;
                        int nlen = ReadInt32(dummyHead, 0, littleEndian);
                        if (nlen <= 0 || nlen > readLen - 4) continue;
                        string objName = Encoding.UTF8.GetString(dummyHead, 4, nlen);
                        if (IsDummyAssetName(objName))
                        {
                            isDummyModel = true;
                            break;
                        }
                    }
                }
            }

            return scratch.ResultList.Count == 0 ? Array.Empty<string>() : scratch.ResultList.ToArray();
        }

        private static bool ReadCabInto(
            ref LocalBundleReader reader,
            PeekScratch scratch,
            StorageBlock[] blocks,
            int bcount,
            long cabOff,
            long cabSize,
            long off,
            byte[] outBuf,
            int len)
        {
            if (off < 0 || len <= 0 || off + len > cabSize) return false;
            long absS = cabOff + off;
            long absE = absS + len;
            int dst = 0;

            for (int i = 0; i < bcount; i++)
            {
                var b = blocks[i];
                long bs = b.UncompressedStart;
                long be = bs + b.UncompressedSize;
                if (be <= absS) continue;
                if (bs >= absE) break;

                int s0 = (int)(Math.Max(absS, bs) - bs);
                int s1 = (int)(Math.Min(absE, be) - bs);

                byte[] dec;
                if (scratch.CacheIdx0 == i && scratch.CacheLen0 >= s1)
                {
                    dec = scratch.CacheBuf0;
                }
                else if (scratch.CacheIdx1 == i && scratch.CacheLen1 >= s1)
                {
                    dec = scratch.CacheBuf1;
                }
                else
                {
                    int bcomp = b.Flags & 0x3F;
                    if (b.CompressedStart + b.CompressedSize > reader.StreamLen) return false;

                    int uSize = (int)b.UncompressedSize;
                    int cSize = (int)b.CompressedSize;
                    byte[] slotBuf;
                    int slotNum;
                    if (scratch.CacheIdx0 == i)
                    {
                        slotNum = 0;
                        slotBuf = PeekScratch.EnsureCapacity(ref scratch.CacheBuf0, uSize);
                    }
                    else if (scratch.CacheIdx1 == i)
                    {
                        slotNum = 1;
                        slotBuf = PeekScratch.EnsureCapacity(ref scratch.CacheBuf1, uSize);
                    }
                    else if (scratch.CacheNextSlot == 0)
                    {
                        slotNum = 0;
                        slotBuf = PeekScratch.EnsureCapacity(ref scratch.CacheBuf0, uSize);
                        scratch.CacheIdx0 = i;
                        scratch.CacheLen0 = 0;
                        scratch.CacheNextSlot = 1;
                    }
                    else
                    {
                        slotNum = 1;
                        slotBuf = PeekScratch.EnsureCapacity(ref scratch.CacheBuf1, uSize);
                        scratch.CacheIdx1 = i;
                        scratch.CacheLen1 = 0;
                        scratch.CacheNextSlot = 0;
                    }

                    int validProduced;
                    if (bcomp == 0)
                    {
                        if (!reader.ReadInto(b.CompressedStart, slotBuf, 0, s1)) return false;
                        validProduced = s1;
                    }
                    else if (bcomp == 2 || bcomp == 3)
                    {
                        // Fast path: Partial LZ4 prefix decompression straight from our 32 KB prefix read!
                        // Avoids both a 2nd disk read AND decompressing the unused tail of 128 KB blocks!
                        bool satisfied = false;
                        validProduced = 0;
                        if (b.CompressedStart < reader.PrefixValidLen)
                        {
                            int availInPrefix = (int)Math.Min((long)cSize, reader.PrefixValidLen - b.CompressedStart);
                            int prefixOff = reader.PrefixOffset + (int)b.CompressedStart;
                            // Decode generously up to max(s1, min(uSize, 32768)) if it fits in prefix, so next ReadCab hits cache!
                            int goal = s1;
                            satisfied = Lz4DecompressPrefix(reader.PrefixBuf, prefixOff, availInPrefix, slotBuf, uSize, goal, out validProduced);
                        }

                        if (!satisfied)
                        {
                            byte[] srcBuf = PeekScratch.EnsureCapacity(ref scratch.CompBlock, cSize);
                            if (!reader.ReadInto(b.CompressedStart, srcBuf, 0, cSize)) return false;
                            if (!Lz4DecompressPrefix(srcBuf, 0, cSize, slotBuf, uSize, s1, out validProduced)) return false;
                        }
                    }
                    else
                    {
                        return false;
                    }

                    if (slotNum == 0) scratch.CacheLen0 = validProduced;
                    else scratch.CacheLen1 = validProduced;
                    dec = slotBuf;
                }

                int copyLen = s1 - s0;
                Buffer.BlockCopy(dec, s0, outBuf, dst, copyLen);
                dst += copyLen;
            }
            return dst == len;
        }

        private static bool TryFindAssetBundleObject(
            byte[] hdr,
            int hdrLen,
            int hp,
            uint sfVer,
            long dataOff,
            bool littleEndian,
            List<(long off, int size)> namedCheckObjs,
            out long abOff,
            out int abSize,
            PeekScratch scratch = null)
        {
            abOff = -1;
            abSize = 0;

            hp = SkipNullTerm(hdr, hp, hdrLen); if (hp < 0) return false;
            if (hp + 9 > hdrLen) return false;
            hp += 4; // targetPlatform
            bool enableTt = hdr[hp++] != 0;
            int typeCount = ReadInt32(hdr, hp, littleEndian); hp += 4;
            if (typeCount < 0 || typeCount > 65536) return false;

            int[] typeClassIds;
            if (scratch != null)
            {
                if (scratch.TypeClassIds.Length < typeCount)
                    scratch.TypeClassIds = new int[Math.Max(typeCount, scratch.TypeClassIds.Length * 2)];
                typeClassIds = scratch.TypeClassIds;
            }
            else
            {
                typeClassIds = new int[typeCount];
            }

            for (int i = 0; i < typeCount; i++)
            {
                if (hp + 23 > hdrLen) return false;
                int cid = ReadInt32(hdr, hp, littleEndian); hp += 4;
                typeClassIds[i] = cid;
                hp += 3;
                if (cid == 114) hp += 16;
                hp += 16;
                if (enableTt)
                {
                    if (hp + 8 > hdrLen) return false;
                    int ncnt = ReadInt32(hdr, hp, littleEndian); hp += 4;
                    int sblen = ReadInt32(hdr, hp, littleEndian); hp += 4;
                    int nodeSz = sfVer >= 19 ? 32 : 24;
                    hp += ncnt * nodeSz + sblen;
                    if (sfVer >= 21)
                    {
                        if (hp + 4 > hdrLen) return false;
                        int depCnt = ReadInt32(hdr, hp, littleEndian); hp += 4;
                        if (depCnt < 0 || depCnt > 65536) return false;
                        hp += depCnt * 4;
                    }
                }
            }

            if (hp + 4 > hdrLen) return false;
            int objCount = ReadInt32(hdr, hp, littleEndian); hp += 4;
            if (objCount < 0 || objCount > 500000) return false;

            bool detectDummy = namedCheckObjs != null;
            for (int i = 0; i < objCount; i++)
            {
                hp = (hp + 3) & ~3;
                long bstart;
                int bsize, tidx;
                if (sfVer >= 22)
                {
                    if (hp + 24 > hdrLen) return false;
                    hp += 8;
                    bstart = ReadInt64(hdr, hp, littleEndian); hp += 8;
                    bsize = ReadInt32(hdr, hp, littleEndian); hp += 4;
                    tidx = ReadInt32(hdr, hp, littleEndian); hp += 4;
                }
                else
                {
                    if (hp + 20 > hdrLen) return false;
                    hp += 8;
                    bstart = ReadUInt32(hdr, hp, littleEndian); hp += 4;
                    bsize = ReadInt32(hdr, hp, littleEndian); hp += 4;
                    tidx = ReadInt32(hdr, hp, littleEndian); hp += 4;
                }

                if ((uint)tidx < (uint)typeCount)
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
                        namedCheckObjs.Add((dataOff + bstart, bsize));
                    }
                }
            }

            return true;
        }

        private static bool ParseAssetBundleContainer(
            byte[] ab,
            int abLen,
            bool littleEndian,
            HashSet<string> seen,
            List<string> list)
        {
            int ap = 0;
            if (ap + 4 > abLen) return false;
            int nameLen = ReadInt32(ab, ap, littleEndian); ap += 4;
            if (nameLen < 0 || ap + nameLen > abLen) return false;
            ap += nameLen;
            ap = (ap + 3) & ~3;

            if (ap + 4 > abLen) return false;
            int preloadCnt = ReadInt32(ab, ap, littleEndian); ap += 4;
            if (preloadCnt < 0 || ap + preloadCnt * 12 > abLen) return false;
            ap += preloadCnt * 12;

            if (ap + 4 > abLen) return false;
            int contCnt = ReadInt32(ab, ap, littleEndian); ap += 4;
            if (contCnt < 0 || contCnt > 100000) return false;

            for (int i = 0; i < contCnt; i++)
            {
                if (ap + 4 > abLen) break;
                int slen = ReadInt32(ab, ap, littleEndian); ap += 4;
                if (slen < 0 || ap + slen > abLen) return false;
                if (slen > 0)
                {
                    string s = Encoding.UTF8.GetString(ab, ap, slen);
                    if (seen.Add(s))
                        list.Add(s);
                }
                ap += slen;
                ap = (ap + 3) & ~3;
                ap += 20;
            }
            return true;
        }

        /// <summary>
        /// Streaming prefix LZ4 block decompressor: decodes tokens left-to-right and stops as soon as
        /// targetUncomp bytes have been produced (or when compressed input runs out).
        /// Returns true iff producedUncomp >= targetUncomp.
        /// </summary>
        private static bool Lz4DecompressPrefix(
            byte[] src,
            int srcOffset,
            int srcLen,
            byte[] dst,
            int fullUncompressedSize,
            int targetUncomp,
            out int producedUncomp)
        {
            int ip = srcOffset;
            int srcEnd = srcOffset + srcLen;
            int op = 0;
            int limit = targetUncomp < fullUncompressedSize ? targetUncomp : fullUncompressedSize;

            while (ip < srcEnd && op < limit)
            {
                int token = src[ip++];
                int litLen = token >> 4;
                if (litLen == 15)
                {
                    while (true)
                    {
                        if (ip >= srcEnd) { producedUncomp = op; return op >= limit; }
                        int b = src[ip++];
                        litLen += b;
                        if (b != 255) break;
                    }
                }
                if (litLen > 0)
                {
                    int avail = srcEnd - ip;
                    if (avail < litLen)
                    {
                        // Even a partial literal might finish targetUncomp!
                        if (op + avail >= limit && op + avail <= fullUncompressedSize)
                        {
                            int take = limit - op;
                            Buffer.BlockCopy(src, ip, dst, op, take);
                            producedUncomp = op + take;
                            return true;
                        }
                        producedUncomp = op;
                        return false;
                    }
                    if (op + litLen > fullUncompressedSize) { producedUncomp = op; return false; }
                    Buffer.BlockCopy(src, ip, dst, op, litLen);
                    ip += litLen;
                    op += litLen;
                }
                if (op >= limit || ip >= srcEnd) break;
                if (ip + 2 > srcEnd) { producedUncomp = op; return false; }
                int offset = src[ip] | (src[ip + 1] << 8);
                ip += 2;
                if (offset <= 0 || offset > op) { producedUncomp = op; return false; }

                int matchLen = (token & 0x0F) + 4;
                if ((token & 0x0F) == 15)
                {
                    while (true)
                    {
                        if (ip >= srcEnd) { producedUncomp = op; return false; }
                        int b = src[ip++];
                        matchLen += b;
                        if (b != 255) break;
                    }
                }
                if (op + matchLen > fullUncompressedSize) { producedUncomp = op; return false; }
                int mpos = op - offset;
                if (offset >= matchLen)
                {
                    Buffer.BlockCopy(dst, mpos, dst, op, matchLen);
                    op += matchLen;
                }
                else if (offset == 1)
                {
                    byte fill = dst[mpos];
                    int mEnd = op + matchLen;
                    while (op < mEnd) dst[op++] = fill;
                }
                else
                {
                    int copied = offset;
                    Buffer.BlockCopy(dst, mpos, dst, op, copied);
                    op += copied;
                    int rem = matchLen - copied;
                    while (rem > 0)
                    {
                        int chunk = copied < rem ? copied : rem;
                        Buffer.BlockCopy(dst, mpos, dst, op, chunk);
                        op += chunk;
                        copied += chunk;
                        rem -= chunk;
                    }
                }
            }

            producedUncomp = op;
            return op >= limit;
        }

        private static bool Lz4DecompressBlock(byte[] src, int srcOffset, int srcLen, byte[] dst, int uncompressedSize)
        {
            int ip = srcOffset;
            int srcEnd = srcOffset + srcLen;
            int op = 0;

            while (ip < srcEnd)
            {
                int token = src[ip++];
                int litLen = token >> 4;
                if (litLen == 15)
                {
                    while (ip < srcEnd)
                    {
                        int b = src[ip++];
                        litLen += b;
                        if (b != 255) break;
                    }
                }
                if (litLen > 0)
                {
                    if (ip + litLen > srcEnd || op + litLen > uncompressedSize) return false;
                    Buffer.BlockCopy(src, ip, dst, op, litLen);
                    ip += litLen;
                    op += litLen;
                }
                if (ip >= srcEnd || op >= uncompressedSize) break;
                if (ip + 2 > srcEnd) return false;
                int offset = src[ip] | (src[ip + 1] << 8);
                ip += 2;
                if (offset <= 0 || offset > op) return false;

                int matchLen = (token & 0x0F) + 4;
                if ((token & 0x0F) == 15)
                {
                    while (ip < srcEnd)
                    {
                        int b = src[ip++];
                        matchLen += b;
                        if (b != 255) break;
                    }
                }
                if (op + matchLen > uncompressedSize) return false;
                int mpos = op - offset;
                if (offset >= matchLen)
                {
                    Buffer.BlockCopy(dst, mpos, dst, op, matchLen);
                    op += matchLen;
                }
                else if (offset == 1)
                {
                    byte fill = dst[mpos];
                    int mEnd = op + matchLen;
                    while (op < mEnd) dst[op++] = fill;
                }
                else
                {
                    int copied = offset;
                    Buffer.BlockCopy(dst, mpos, dst, op, copied);
                    op += copied;
                    int rem = matchLen - copied;
                    while (rem > 0)
                    {
                        int chunk = copied < rem ? copied : rem;
                        Buffer.BlockCopy(dst, mpos, dst, op, chunk);
                        op += chunk;
                        copied += chunk;
                        rem -= chunk;
                    }
                }
            }
            return op == uncompressedSize;
        }

        private static bool EndsWithAsciiIgnoreCase(byte[] buf, int start, int len, string suffix)
        {
            if (len < suffix.Length) return false;
            int off = start + len - suffix.Length;
            for (int i = 0; i < suffix.Length; i++)
            {
                byte b = buf[off + i];
                char c = suffix[i];
                if (b == c) continue;
                if ((b | 0x20) != (c | 0x20)) return false;
                if ((uint)((b | 0x20) - 'a') > ('z' - 'a')) return false;
            }
            return true;
        }

        private static int ReadUpTo(Stream s, byte[] buf, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buf, offset + total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private static int SkipNullTerm(byte[] buf, int pos, int limit)
        {
            int z = Array.IndexOf(buf, (byte)0, pos, limit - pos);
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
