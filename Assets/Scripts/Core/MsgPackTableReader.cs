using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace AgaViewer.Core
{
    /// <summary>
    /// Zero-dependency pure C# reader for COLOPL's MsgPack + Zlib + LZ4-chunked string-pool
    /// master tables (*.json.bytes inside jp/assets/scene/8d486d399eabc125aecef8eef47f3161.unity3d).
    /// Uses zero-copy row slices into rawBytes, zero-box header parsing, zero-allocation CRC32,
    /// fast LZ4 match copying, and pre-cached boxed primitives.
    /// </summary>
    public sealed class MsgPackTableReader
    {
        private static readonly uint[] Crc32Table = BuildCrc32Table();
        private static readonly object BoxedTrue = true;
        private static readonly object BoxedFalse = false;
        private static readonly object[] BoxedSmallInts = BuildBoxedSmallInts();
        private static readonly object[] BoxedSmallUInts = BuildBoxedSmallUInts();

        [ThreadStatic]
        private static byte[] t_crcScratch;
        [ThreadStatic]
        private static byte[] t_lz4Scratch;

        [StructLayout(LayoutKind.Explicit)]
        private struct Float32Union
        {
            [FieldOffset(0)] public uint Bits;
            [FieldOffset(0)] public float Value;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct Float64Union
        {
            [FieldOffset(0)] public ulong Bits;
            [FieldOffset(0)] public double Value;
        }

        private readonly byte[] _rawBytes;
        private readonly int _keysOff;
        private readonly int _keysLen;
        private string[] _rowKeys;
        private readonly string[] _colNames;
        private readonly uint[] _rowHashes;
        private readonly uint[] _colHashes;
        private readonly int[] _rowOffsets;
        private readonly int[] _rowLengths;
        private readonly byte[] _stringPool;
        private readonly Dictionary<string, int> _colNameToIndex;

        // Direct-mapped 4096-slot cache for decoded string-pool entries (eliminates repeated UTF-8 decoding & string allocs)
        private const int PoolCacheSize = 4096;
        private const int PoolCacheMask = PoolCacheSize - 1;
        private int[] _poolCacheOffsets;
        private string[] _poolCacheStrings;

        public IReadOnlyList<string> RowKeys
        {
            get
            {
                if (_rowKeys == null)
                    _rowKeys = ReadLengthPrefixedStrings(DecompressZlib(_rawBytes, _keysOff, _keysLen, out int decLen), decLen);
                return _rowKeys;
            }
        }
        public IReadOnlyList<string> ColumnNames => _colNames;
        public int RowCount => _rowHashes.Length;

        private MsgPackTableReader(
            byte[] rawBytes,
            int keysOff,
            int keysLen,
            string[] colNames,
            uint[] rowHashes,
            uint[] colHashes,
            int[] rowOffsets,
            int[] rowLengths,
            byte[] stringPool)
        {
            _rawBytes = rawBytes;
            _keysOff = keysOff;
            _keysLen = keysLen;
            _colNames = colNames;
            _rowHashes = rowHashes;
            _colHashes = colHashes;
            _rowOffsets = rowOffsets;
            _rowLengths = rowLengths;
            _stringPool = stringPool;

            _colNameToIndex = new Dictionary<string, int>(colNames.Length, StringComparer.Ordinal);
            for (int i = 0; i < colNames.Length; i++)
            {
                string cn = colNames[i];
                if (string.IsNullOrEmpty(cn)) continue;
                uint ch = ComputeCrc32(cn);
                int cIdx = Array.BinarySearch(_colHashes, ch);
                if (cIdx >= 0)
                    _colNameToIndex[cn] = cIdx;
            }
        }

        private static object[] BuildBoxedSmallInts()
        {
            // Covers [-32 .. 255] -> index = val + 32
            var arr = new object[288];
            for (int i = -32; i <= 255; i++)
                arr[i + 32] = i;
            return arr;
        }

        private static object[] BuildBoxedSmallUInts()
        {
            var arr = new object[256];
            for (int i = 0; i < 256; i++)
                arr[i] = (uint)i;
            return arr;
        }

        public static uint ComputeCrc32(string text)
        {
            if (string.IsNullOrEmpty(text))
                return 0;

            uint[] table = Crc32Table;
            uint crc = 0xFFFFFFFFu;
            int len = text.Length;

            // Fast zero-allocation ASCII path (99.9%+ of table keys & column names)
            int i = 0;
            for (; i < len; i++)
            {
                char ch = text[i];
                if (ch >= 0x80) break;
                crc = (crc >> 8) ^ table[(crc ^ (byte)ch) & 0xFF];
            }

            if (i == len)
                return ~crc;

            // Non-ASCII fallback using thread-local reusable buffer (zero allocation)
            int maxBytes = Encoding.UTF8.GetMaxByteCount(len - i);
            byte[] scratch = t_crcScratch;
            if (scratch == null || scratch.Length < maxBytes)
            {
                scratch = new byte[Math.Max(256, maxBytes)];
                t_crcScratch = scratch;
            }
            int byteCount = Encoding.UTF8.GetBytes(text, i, len - i, scratch, 0);
            for (int j = 0; j < byteCount; j++)
                crc = (crc >> 8) ^ table[(crc ^ scratch[j]) & 0xFF];
            return ~crc;
        }

        private static uint[] BuildCrc32Table()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                table[i] = c;
            }
            return table;
        }

        public static MsgPackTableReader Parse(byte[] rawBytes)
        {
            if (rawBytes == null || rawBytes.Length == 0)
                throw new InvalidDataException("Empty MsgPackTable payload.");

            int pos = 0;
            int rootCount = ReadArrayHeader(rawBytes, ref pos);
            if (rootCount < 6)
                throw new InvalidDataException("Unexpected MsgPackTable root layout.");

            // [0] keysZlib (bin slice)
            ReadBinSlice(rawBytes, ref pos, out int keysOff, out int keysLen);
            // [1] colsZlib (bin slice)
            ReadBinSlice(rawBytes, ref pos, out int colsOff, out int colsLen);
            // [2] rowHashes (direct uint[] — zero boxing!)
            uint[] rowHashes = ReadUIntArrayDirect(rawBytes, ref pos);
            // [3] colHashes (direct uint[] — zero boxing!)
            uint[] colHashes = ReadUIntArrayDirect(rawBytes, ref pos);

            // [4] rowPayloads (record (offset, length) slices directly into rawBytes — zero 400k byte[] copies!)
            int payloadCount = ReadArrayHeader(rawBytes, ref pos);
            var rowOffsets = new int[payloadCount];
            var rowLengths = new int[payloadCount];
            for (int i = 0; i < payloadCount; i++)
            {
                ReadBinSlice(rawBytes, ref pos, out int ro, out int rl);
                rowOffsets[i] = ro;
                rowLengths[i] = rl;
            }

            // [5] poolBlob (bin slice)
            ReadBinSlice(rawBytes, ref pos, out int poolOff, out int poolLen);

            // RowKeys are decoded lazily on first access so lookup-only message tables skip decompressing 300k+ key strings!
            string[] colNames = ReadLengthPrefixedStrings(DecompressZlib(rawBytes, colsOff, colsLen, out int colsDecLen), colsDecLen);
            byte[] stringPool = DecompressStringPool(rawBytes, poolOff, poolLen);

            return new MsgPackTableReader(rawBytes, keysOff, keysLen, colNames, rowHashes, colHashes, rowOffsets, rowLengths, stringPool);
        }

        public bool TryGetRow(string rowKey, out Dictionary<string, object> row)
        {
            row = null;
            uint h = ComputeCrc32(rowKey);
            int rIdx = Array.BinarySearch(_rowHashes, h);
            if (rIdx < 0 || rIdx >= _rowOffsets.Length)
                return false;

            object[] cells = DecodeRow(rIdx);
            if (cells == null)
                return false;

            row = new Dictionary<string, object>(_colNameToIndex.Count, StringComparer.Ordinal);
            foreach (var kv in _colNameToIndex)
            {
                if (kv.Value < cells.Length)
                    row[kv.Key] = cells[kv.Value];
            }
            return true;
        }

        public string GetString(string rowKey, string colName, string fallback = "")
        {
            uint rh = ComputeCrc32(rowKey);
            int rIdx = Array.BinarySearch(_rowHashes, rh);
            if (rIdx < 0 || rIdx >= _rowOffsets.Length)
                return fallback;

            int cIdx = GetColumnIndex(colName);
            if (cIdx < 0)
                return fallback;

            return ReadCellStringDirect(rIdx, cIdx, fallback);
        }

        public int GetColumnIndex(string colName)
        {
            if (string.IsNullOrEmpty(colName)) return -1;
            if (_colNameToIndex.TryGetValue(colName, out int cached))
                return cached;
            uint ch = ComputeCrc32(colName);
            int cIdx = Array.BinarySearch(_colHashes, ch);
            return cIdx >= 0 ? cIdx : -1;
        }

        public int GetRowIndex(string rowKey)
        {
            if (string.IsNullOrEmpty(rowKey)) return -1;
            int rIdx = Array.BinarySearch(_rowHashes, ComputeCrc32(rowKey));
            return (rIdx >= 0 && rIdx < _rowOffsets.Length) ? rIdx : -1;
        }

        public int GetRowIndexByHash(uint rh)
        {
            int rIdx = Array.BinarySearch(_rowHashes, rh);
            return (rIdx >= 0 && rIdx < _rowOffsets.Length) ? rIdx : -1;
        }

        /// <summary>
        /// Zero-allocation targeted cell string reader: skips all preceding columns in the MsgPack row
        /// without decoding unread strings or allocating an object[] array.
        /// </summary>
        public string ReadCellStringDirect(int rowIndex, int colIdx, string fallback = "")
        {
            if (rowIndex < 0 || rowIndex >= _rowOffsets.Length || colIdx < 0)
                return fallback;
            int off = _rowOffsets[rowIndex];
            int len = _rowLengths[rowIndex];
            if (len <= 0) return fallback;

            int pos = off;
            int end = off + len;
            int count = ReadArrayHeaderBounded(_rawBytes, ref pos, end);
            if (colIdx >= count) return fallback;

            for (int i = 0; i < colIdx; i++)
                SkipValue(_rawBytes, ref pos, end);

            if (pos >= end) return fallback;
            return ReadValueAsString(_rawBytes, ref pos, end, _stringPool, fallback, this);
        }

        /// <summary>
        /// Reads only the requested column indices for a row into a caller-provided buffer (zero object[] allocation).
        /// </summary>
        public bool ReadSelectedCells(int rowIndex, int[] sortedColIndices, object[] dstBuffer)
        {
            if (rowIndex < 0 || rowIndex >= _rowOffsets.Length) return false;
            int off = _rowOffsets[rowIndex];
            int len = _rowLengths[rowIndex];
            if (len <= 0) return false;

            int pos = off;
            int end = off + len;
            int count = ReadArrayHeaderBounded(_rawBytes, ref pos, end);
            int targetIdx = 0;
            int targetCount = sortedColIndices.Length;
            for (int i = 0; i < count && targetIdx < targetCount; i++)
            {
                if (i == sortedColIndices[targetIdx])
                {
                    dstBuffer[targetIdx] = ReadValue(_rawBytes, ref pos, end, _stringPool);
                    targetIdx++;
                }
                else
                {
                    SkipValue(_rawBytes, ref pos, end);
                }
            }
            while (targetIdx < targetCount)
                dstBuffer[targetIdx++] = null;
            return true;
        }

        public object[] GetRowCells(string rowKey)
        {
            if (string.IsNullOrEmpty(rowKey)) return null;
            return GetRowCellsByHash(ComputeCrc32(rowKey));
        }

        public object[] GetRowCellsByHash(uint rh)
        {
            int rIdx = Array.BinarySearch(_rowHashes, rh);
            if (rIdx < 0 || rIdx >= _rowOffsets.Length)
                return null;
            return DecodeRow(rIdx);
        }

        public static string ReadCellString(object[] cells, int colIdx, string fallback = "")
        {
            if (cells == null || colIdx < 0 || colIdx >= cells.Length || cells[colIdx] == null)
                return fallback;
            return cells[colIdx] is string s ? s : cells[colIdx].ToString();
        }

        public static int ReadCellInt(object[] cells, int colIdx, int fallback = 0)
        {
            if (cells == null || colIdx < 0 || colIdx >= cells.Length || cells[colIdx] == null)
                return fallback;
            object v = cells[colIdx];
            if (v is int iv) return iv;
            if (v is uint uv) return (int)uv;
            if (v is long lv) return (int)lv;
            if (v is ulong ulv) return (int)ulv;
            try { return Convert.ToInt32(v); }
            catch { return fallback; }
        }

        public static uint ReadCellUInt(object[] cells, int colIdx, uint fallback = 0u)
        {
            if (cells == null || colIdx < 0 || colIdx >= cells.Length || cells[colIdx] == null)
                return fallback;
            object v = cells[colIdx];
            if (v is uint uv) return uv;
            if (v is int iv && iv >= 0) return (uint)iv;
            if (v is ulong ulv) return (uint)ulv;
            if (v is long lv && lv >= 0) return (uint)lv;
            try { return Convert.ToUInt32(v); }
            catch { return fallback; }
        }

        private object[] DecodeRow(int rowIndex)
        {
            int off = _rowOffsets[rowIndex];
            int len = _rowLengths[rowIndex];
            if (len <= 0)
                return null;
            int pos = off;
            return ReadValue(_rawBytes, ref pos, off + len, _stringPool, this) as object[];
        }

        private string ReadPoolStringCached(byte[] data, int offStart, int offLen)
        {
            byte[] pool = _stringPool;
            if (pool == null || offLen <= 0)
                return string.Empty;

            int off = 0;
            for (int i = 0; i < offLen; i++)
                off |= data[offStart + i] << (8 * i);

            if (off < 0 || off + 2 > pool.Length)
                return string.Empty;

            if (_poolCacheOffsets == null)
            {
                _poolCacheOffsets = new int[PoolCacheSize];
                _poolCacheStrings = new string[PoolCacheSize];
                for (int i = 0; i < PoolCacheSize; i++) _poolCacheOffsets[i] = -1;
            }

            int slot = (off ^ (off >> 12)) & PoolCacheMask;
            if (_poolCacheOffsets[slot] == off)
                return _poolCacheStrings[slot];

            int len = pool[off] | (pool[off + 1] << 8);
            if (off + 2 + len > pool.Length)
                len = pool.Length - (off + 2);
            string s = len > 0 ? Encoding.UTF8.GetString(pool, off + 2, len) : string.Empty;
            _poolCacheOffsets[slot] = off;
            _poolCacheStrings[slot] = s;
            return s;
        }

        // ==================== Direct Zero-Box Header Parsers ====================

        private static int ReadArrayHeader(byte[] data, ref int pos)
        {
            byte b = data[pos++];
            if (b >= 0x90 && b <= 0x9F) return b & 0x0F;
            if (b == 0xDC) return ReadUInt16BE(data, ref pos);
            if (b == 0xDD) return (int)ReadUInt32BE(data, ref pos);
            throw new InvalidDataException($"Expected MsgPack array header, got 0x{b:X2} at {pos - 1}.");
        }

        private static int ReadArrayHeaderBounded(byte[] data, ref int pos, int end)
        {
            if (pos >= end) return 0;
            byte b = data[pos++];
            if (b >= 0x90 && b <= 0x9F) return b & 0x0F;
            if (b == 0xDC && pos + 2 <= end) return ReadUInt16BE(data, ref pos);
            if (b == 0xDD && pos + 4 <= end) return (int)ReadUInt32BE(data, ref pos);
            return 0;
        }

        private static void ReadBinSlice(byte[] data, ref int pos, out int sliceOffset, out int sliceLength)
        {
            byte b = data[pos++];
            if (b == 0xC0)
            {
                sliceOffset = 0;
                sliceLength = 0;
                return;
            }
            int len;
            if (b == 0xC4) len = data[pos++];
            else if (b == 0xC5) len = ReadUInt16BE(data, ref pos);
            else if (b == 0xC6) len = (int)ReadUInt32BE(data, ref pos);
            else if (b >= 0xA0 && b <= 0xBF) len = b & 0x1F;
            else if (b == 0xD9) len = data[pos++];
            else if (b == 0xDA) len = ReadUInt16BE(data, ref pos);
            else if (b == 0xDB) len = (int)ReadUInt32BE(data, ref pos);
            else throw new InvalidDataException($"Expected MsgPack bin/str header, got 0x{b:X2} at {pos - 1}.");

            sliceOffset = pos;
            sliceLength = len;
            pos += len;
        }

        private static uint[] ReadUIntArrayDirect(byte[] data, ref int pos)
        {
            int count = ReadArrayHeader(data, ref pos);
            var res = new uint[count];
            for (int i = 0; i < count; i++)
            {
                byte b = data[pos++];
                if (b <= 0x7F) res[i] = b;
                else if (b == 0xCC) res[i] = data[pos++];
                else if (b == 0xCD) res[i] = ReadUInt16BE(data, ref pos);
                else if (b == 0xCE) res[i] = ReadUInt32BE(data, ref pos);
                else if (b == 0xCF) res[i] = (uint)ReadUInt64BE(data, ref pos);
                else if (b == 0xD0) res[i] = (uint)(sbyte)data[pos++];
                else if (b == 0xD1) res[i] = (uint)(short)ReadUInt16BE(data, ref pos);
                else if (b == 0xD2) res[i] = ReadUInt32BE(data, ref pos);
                else if (b == 0xD3) res[i] = (uint)ReadUInt64BE(data, ref pos);
                else if (b >= 0xE0) res[i] = (uint)(sbyte)b;
                else throw new InvalidDataException($"Unexpected uint element 0x{b:X2} at {pos - 1}.");
            }
            return res;
        }

        private static byte[] DecompressZlib(byte[] data, int offset, int length, out int outLength)
        {
            if (data == null || length < 2)
            {
                outLength = 0;
                return Array.Empty<byte>();
            }
            // Skip 2-byte zlib header (0x78 0x9C / 0x78 0xDA / 0x78 0x01)
            using (var ms = new MemoryStream(data, offset + 2, length - 2, writable: false))
            using (var ds = new DeflateStream(ms, CompressionMode.Decompress))
            using (var outMs = new MemoryStream(Math.Max(1024, length * 3)))
            {
                ds.CopyTo(outMs);
                outLength = (int)outMs.Length;
                return outMs.GetBuffer();
            }
        }

        private static string[] ReadLengthPrefixedStrings(byte[] buf, int bufLen)
        {
            // Two-pass count -> exact array allocation (zero List<string> resizing!)
            int count = 0;
            int i = 0;
            while (i < bufLen)
            {
                int len = buf[i++];
                if (i + len > bufLen) break;
                count++;
                i += len;
            }

            var arr = new string[count];
            int idx = 0;
            i = 0;
            while (i < bufLen && idx < count)
            {
                int len = buf[i++];
                if (i + len > bufLen) break;
                arr[idx++] = len > 0 ? Encoding.UTF8.GetString(buf, i, len) : string.Empty;
                i += len;
            }
            return arr;
        }

        private static byte[] DecompressStringPool(byte[] rawBytes, int poolOff, int poolLen)
        {
            if (rawBytes == null || poolLen <= 0)
                return Array.Empty<byte>();

            int pos = poolOff;
            int end = poolOff + poolLen;
            byte first = rawBytes[pos];
            bool isArray = (first >= 0x90 && first <= 0x9F) || first == 0xDC || first == 0xDD;
            if (!isArray)
            {
                var copy = new byte[poolLen];
                Buffer.BlockCopy(rawBytes, poolOff, copy, 0, poolLen);
                return copy;
            }

            int chunkCount = ReadArrayHeader(rawBytes, ref pos);
            using (var outMs = new MemoryStream(Math.Max(4096, chunkCount * 32768)))
            {
                byte[] scratch = t_lz4Scratch;
                if (scratch == null || scratch.Length < 65536)
                {
                    scratch = new byte[65536];
                    t_lz4Scratch = scratch;
                }

                for (int i = 0; i < chunkCount && pos < end; i++)
                {
                    byte b = rawBytes[pos++];
                    int len;
                    bool isExt = false;
                    switch (b)
                    {
                        case 0xC7: len = rawBytes[pos++]; isExt = true; break;
                        case 0xC8: len = ReadUInt16BE(rawBytes, ref pos); isExt = true; break;
                        case 0xC9: len = (int)ReadUInt32BE(rawBytes, ref pos); isExt = true; break;
                        case 0xD4: len = 1; isExt = true; break;
                        case 0xD5: len = 2; isExt = true; break;
                        case 0xD6: len = 4; isExt = true; break;
                        case 0xD7: len = 8; isExt = true; break;
                        case 0xD8: len = 16; isExt = true; break;
                        case 0xC4: len = rawBytes[pos++]; break;
                        case 0xC5: len = ReadUInt16BE(rawBytes, ref pos); break;
                        case 0xC6: len = (int)ReadUInt32BE(rawBytes, ref pos); break;
                        default:
                            pos--;
                            SkipValue(rawBytes, ref pos, end);
                            continue;
                    }

                    if (isExt)
                    {
                        pos++; // skip sbyte typeCode
                        int written;
                        while ((written = DecompressLz4Block(rawBytes, pos, len, scratch)) < 0)
                        {
                            if (scratch.Length >= 64 * 1024 * 1024)
                                throw new InvalidDataException("String-pool chunk exceeds 64 MB when decompressed.");
                            scratch = new byte[scratch.Length * 2];
                            t_lz4Scratch = scratch;
                        }
                        outMs.Write(scratch, 0, written);
                        pos += len;
                    }
                    else
                    {
                        outMs.Write(rawBytes, pos, len);
                        pos += len;
                    }
                }

                // Avoid extra ToArray() copy if buffer is nearly exact, otherwise exact trim
                int finalLen = (int)outMs.Length;
                byte[] buf = outMs.GetBuffer();
                if (buf.Length == finalLen) return buf;
                var trimmed = new byte[finalLen];
                Buffer.BlockCopy(buf, 0, trimmed, 0, finalLen);
                return trimmed;
            }
        }

        private static int DecompressLz4Block(byte[] src, int srcOffset, int srcLen, byte[] dst)
        {
            int sp = srcOffset;
            int srcEnd = srcOffset + srcLen;
            int dp = 0;
            int dstLen = dst.Length;

            while (sp < srcEnd)
            {
                int token = src[sp++];
                int litLen = token >> 4;
                if (litLen == 15)
                {
                    int b;
                    do
                    {
                        if (sp >= srcEnd) throw new InvalidDataException("Truncated LZ4 literal length.");
                        b = src[sp++];
                        litLen += b;
                    } while (b == 255);
                }

                if (litLen > 0)
                {
                    if (sp + litLen > srcEnd) throw new InvalidDataException("Truncated LZ4 literals.");
                    if (dp + litLen > dstLen) return -1;
                    Buffer.BlockCopy(src, sp, dst, dp, litLen);
                    sp += litLen;
                    dp += litLen;
                }

                if (sp >= srcEnd)
                    break;

                if (sp + 2 > srcEnd) throw new InvalidDataException("Truncated LZ4 match offset.");
                int offset = src[sp] | (src[sp + 1] << 8);
                sp += 2;
                if (offset <= 0)
                    break;
                if (offset > dp) throw new InvalidDataException("Invalid LZ4 match offset.");

                int matchLen = (token & 0x0F) + 4;
                if ((token & 0x0F) == 15)
                {
                    int b;
                    do
                    {
                        if (sp >= srcEnd) throw new InvalidDataException("Truncated LZ4 match length.");
                        b = src[sp++];
                        matchLen += b;
                    } while (b == 255);
                }

                if (dp + matchLen > dstLen) return -1;
                int matchPos = dp - offset;
                if (offset >= matchLen)
                {
                    Buffer.BlockCopy(dst, matchPos, dst, dp, matchLen);
                    dp += matchLen;
                }
                else if (offset == 1)
                {
                    byte fill = dst[matchPos];
                    int mEnd = dp + matchLen;
                    while (dp < mEnd) dst[dp++] = fill;
                }
                else
                {
                    int copied = offset;
                    Buffer.BlockCopy(dst, matchPos, dst, dp, copied);
                    dp += copied;
                    int rem = matchLen - copied;
                    while (rem > 0)
                    {
                        int chunk = copied < rem ? copied : rem;
                        Buffer.BlockCopy(dst, matchPos, dst, dp, chunk);
                        dp += chunk;
                        copied += chunk;
                        rem -= chunk;
                    }
                }
            }

            return dp;
        }

        private sealed class ExtValue
        {
            public sbyte TypeCode;
            public byte[] Data;
        }

        private static string ReadPoolStringDirect(byte[] pool, byte[] data, int offStart, int offLen)
        {
            if (pool == null || offLen <= 0)
                return string.Empty;

            int off = 0;
            for (int i = 0; i < offLen; i++)
                off |= data[offStart + i] << (8 * i);

            if (off < 0 || off + 2 > pool.Length)
                return string.Empty;

            int len = pool[off] | (pool[off + 1] << 8);
            if (off + 2 + len > pool.Length)
                len = pool.Length - (off + 2);
            return len > 0 ? Encoding.UTF8.GetString(pool, off + 2, len) : string.Empty;
        }

        // Fast skip-over for unread MsgPack cells (zero allocations!)
        private static void SkipValue(byte[] data, ref int pos, int end)
        {
            if (pos >= end) return;
            byte b = data[pos++];

            if (b <= 0x7F || b >= 0xE0) return;
            if (b >= 0xA0 && b <= 0xBF) { pos += (b & 0x1F); return; }
            if (b >= 0x90 && b <= 0x9F)
            {
                int n = b & 0x0F;
                for (int i = 0; i < n; i++) SkipValue(data, ref pos, end);
                return;
            }
            if (b >= 0x80 && b <= 0x8F)
            {
                int n = (b & 0x0F) * 2;
                for (int i = 0; i < n; i++) SkipValue(data, ref pos, end);
                return;
            }

            switch (b)
            {
                case 0xC0: case 0xC2: case 0xC3: return;
                case 0xCC: case 0xD0: pos += 1; return;
                case 0xCD: case 0xD1: pos += 2; return;
                case 0xCA: case 0xCE: case 0xD2: pos += 4; return;
                case 0xCB: case 0xCF: case 0xD3: pos += 8; return;
                case 0xD4: pos += 2; return;
                case 0xD5: pos += 3; return;
                case 0xD6: pos += 5; return;
                case 0xD7: pos += 9; return;
                case 0xD8: pos += 17; return;
                case 0xC4: case 0xD9: pos += data[pos++] + 0; return;
                case 0xC5: case 0xDA: pos += ReadUInt16BE(data, ref pos); return;
                case 0xC6: case 0xDB: pos += (int)ReadUInt32BE(data, ref pos); return;
                case 0xC7: pos += data[pos++] + 1; return;
                case 0xC8: pos += ReadUInt16BE(data, ref pos) + 1; return;
                case 0xC9: pos += (int)ReadUInt32BE(data, ref pos) + 1; return;
                case 0xDC:
                {
                    int n = ReadUInt16BE(data, ref pos);
                    for (int i = 0; i < n; i++) SkipValue(data, ref pos, end);
                    return;
                }
                case 0xDD:
                {
                    int n = (int)ReadUInt32BE(data, ref pos);
                    for (int i = 0; i < n; i++) SkipValue(data, ref pos, end);
                    return;
                }
                case 0xDE:
                {
                    int n = ReadUInt16BE(data, ref pos) * 2;
                    for (int i = 0; i < n; i++) SkipValue(data, ref pos, end);
                    return;
                }
                case 0xDF:
                {
                    int n = (int)ReadUInt32BE(data, ref pos) * 2;
                    for (int i = 0; i < n; i++) SkipValue(data, ref pos, end);
                    return;
                }
            }
        }

        private static string ReadValueAsString(byte[] data, ref int pos, int end, byte[] stringPool, string fallback, MsgPackTableReader owner = null)
        {
            if (pos >= end) return fallback;
            byte b = data[pos];
            if (b == 0xC0) { pos++; return fallback; }
            if (b >= 0xA0 && b <= 0xBF) { pos++; return ReadStr(data, ref pos, b & 0x1F); }
            if (b == 0xD9) { pos++; return ReadStr(data, ref pos, data[pos++]); }
            if (b == 0xDA) { pos++; return ReadStr(data, ref pos, ReadUInt16BE(data, ref pos)); }
            if (b == 0xDB) { pos++; return ReadStr(data, ref pos, (int)ReadUInt32BE(data, ref pos)); }
            if (b >= 0xD4 && b <= 0xD8 && stringPool != null)
            {
                pos++;
                int len = 1 << (b - 0xD4);
                sbyte tc = (sbyte)data[pos++];
                if (tc == 1)
                {
                    string s = owner != null ? owner.ReadPoolStringCached(data, pos, len) : ReadPoolStringDirect(stringPool, data, pos, len);
                    pos += len;
                    return s;
                }
                pos += len;
                return fallback;
            }
            if ((b == 0xC7 || b == 0xC8 || b == 0xC9) && stringPool != null)
            {
                pos++;
                int len = b == 0xC7 ? data[pos++] : (b == 0xC8 ? ReadUInt16BE(data, ref pos) : (int)ReadUInt32BE(data, ref pos));
                sbyte tc = (sbyte)data[pos++];
                if (tc == 1)
                {
                    string s = owner != null ? owner.ReadPoolStringCached(data, pos, len) : ReadPoolStringDirect(stringPool, data, pos, len);
                    pos += len;
                    return s;
                }
                pos += len;
                return fallback;
            }
            object v = ReadValue(data, ref pos, end, stringPool, owner);
            return v != null ? v.ToString() : fallback;
        }

        private static object ReadValue(byte[] data, ref int pos, int end, byte[] stringPool, MsgPackTableReader owner = null)
        {
            if (pos >= end)
                return null;

            byte b = data[pos++];

            // Positive fixint (0..127 -> zero boxing via pre-cached table!)
            if (b <= 0x7F) return BoxedSmallInts[b + 32];
            // Fixmap
            if (b >= 0x80 && b <= 0x8F) return ReadMap(data, ref pos, end, b & 0x0F, stringPool, owner);
            // Fixarray
            if (b >= 0x90 && b <= 0x9F) return ReadArray(data, ref pos, end, b & 0x0F, stringPool, owner);
            // Fixstr
            if (b >= 0xA0 && b <= 0xBF) return ReadStr(data, ref pos, b & 0x1F);
            // Negative fixint (-32..-1 -> zero boxing via pre-cached table!)
            if (b >= 0xE0) return BoxedSmallInts[(sbyte)b + 32];

            switch (b)
            {
                case 0xC0: return null;
                case 0xC2: return BoxedFalse;
                case 0xC3: return BoxedTrue;
                case 0xC4: return ReadBin(data, ref pos, data[pos++]);
                case 0xC5: return ReadBin(data, ref pos, ReadUInt16BE(data, ref pos));
                case 0xC6: return ReadBin(data, ref pos, (int)ReadUInt32BE(data, ref pos));
                case 0xC7: return ReadExt(data, ref pos, data[pos++], stringPool, owner);
                case 0xC8: return ReadExt(data, ref pos, ReadUInt16BE(data, ref pos), stringPool, owner);
                case 0xC9: return ReadExt(data, ref pos, (int)ReadUInt32BE(data, ref pos), stringPool, owner);
                case 0xCA: return ReadFloat32BE(data, ref pos);
                case 0xCB: return ReadFloat64BE(data, ref pos);
                case 0xCC: return BoxedSmallUInts[data[pos++]];
                case 0xCD:
                {
                    uint v = ReadUInt16BE(data, ref pos);
                    return v < 256u ? BoxedSmallUInts[v] : (object)v;
                }
                case 0xCE:
                {
                    uint v = ReadUInt32BE(data, ref pos);
                    return v < 256u ? BoxedSmallUInts[v] : (object)v;
                }
                case 0xCF: return ReadUInt64BE(data, ref pos);
                case 0xD0:
                {
                    int v = (sbyte)data[pos++];
                    return (v >= -32 && v <= 255) ? BoxedSmallInts[v + 32] : (object)v;
                }
                case 0xD1:
                {
                    int v = (short)ReadUInt16BE(data, ref pos);
                    return (v >= -32 && v <= 255) ? BoxedSmallInts[v + 32] : (object)v;
                }
                case 0xD2:
                {
                    int v = (int)ReadUInt32BE(data, ref pos);
                    return (v >= -32 && v <= 255) ? BoxedSmallInts[v + 32] : (object)v;
                }
                case 0xD3: return (long)ReadUInt64BE(data, ref pos);
                case 0xD4: return ReadExt(data, ref pos, 1, stringPool, owner);
                case 0xD5: return ReadExt(data, ref pos, 2, stringPool, owner);
                case 0xD6: return ReadExt(data, ref pos, 4, stringPool, owner);
                case 0xD7: return ReadExt(data, ref pos, 8, stringPool, owner);
                case 0xD8: return ReadExt(data, ref pos, 16, stringPool, owner);
                case 0xD9: return ReadStr(data, ref pos, data[pos++]);
                case 0xDA: return ReadStr(data, ref pos, ReadUInt16BE(data, ref pos));
                case 0xDB: return ReadStr(data, ref pos, (int)ReadUInt32BE(data, ref pos));
                case 0xDC: return ReadArray(data, ref pos, end, ReadUInt16BE(data, ref pos), stringPool, owner);
                case 0xDD: return ReadArray(data, ref pos, end, (int)ReadUInt32BE(data, ref pos), stringPool, owner);
                case 0xDE: return ReadMap(data, ref pos, end, ReadUInt16BE(data, ref pos), stringPool, owner);
                case 0xDF: return ReadMap(data, ref pos, end, (int)ReadUInt32BE(data, ref pos), stringPool, owner);
                default:
                    throw new InvalidDataException($"Unsupported MsgPack byte 0x{b:X2} at {pos - 1}");
            }
        }

        private static object[] ReadArray(byte[] data, ref int pos, int end, int count, byte[] stringPool, MsgPackTableReader owner)
        {
            var arr = new object[count];
            for (int i = 0; i < count; i++)
                arr[i] = ReadValue(data, ref pos, end, stringPool, owner);
            return arr;
        }

        private static Dictionary<object, object> ReadMap(byte[] data, ref int pos, int end, int count, byte[] stringPool, MsgPackTableReader owner)
        {
            var dict = new Dictionary<object, object>(count);
            for (int i = 0; i < count; i++)
            {
                object k = ReadValue(data, ref pos, end, stringPool, owner);
                object v = ReadValue(data, ref pos, end, stringPool, owner);
                if (k != null) dict[k] = v;
            }
            return dict;
        }

        private static string ReadStr(byte[] data, ref int pos, int len)
        {
            if (len <= 0) return string.Empty;
            string s = Encoding.UTF8.GetString(data, pos, len);
            pos += len;
            return s;
        }

        private static byte[] ReadBin(byte[] data, ref int pos, int len)
        {
            if (len <= 0) return Array.Empty<byte>();
            var buf = new byte[len];
            Buffer.BlockCopy(data, pos, buf, 0, len);
            pos += len;
            return buf;
        }

        private static object ReadExt(byte[] data, ref int pos, int len, byte[] stringPool, MsgPackTableReader owner)
        {
            sbyte typeCode = (sbyte)data[pos++];
            if (typeCode == 1 && stringPool != null)
            {
                // Zero-allocation cached string pool lookup (no new byte[len] copy + hits cache on repeated pool entries!)
                string s = owner != null ? owner.ReadPoolStringCached(data, pos, len) : ReadPoolStringDirect(stringPool, data, pos, len);
                pos += len;
                return s;
            }
            byte[] payload = ReadBin(data, ref pos, len);
            return new ExtValue { TypeCode = typeCode, Data = payload };
        }

        private static ushort ReadUInt16BE(byte[] data, ref int pos)
        {
            ushort v = (ushort)((data[pos] << 8) | data[pos + 1]);
            pos += 2;
            return v;
        }

        private static uint ReadUInt32BE(byte[] data, ref int pos)
        {
            uint v = ((uint)data[pos] << 24) | ((uint)data[pos + 1] << 16) | ((uint)data[pos + 2] << 8) | data[pos + 3];
            pos += 4;
            return v;
        }

        private static ulong ReadUInt64BE(byte[] data, ref int pos)
        {
            ulong hi = ReadUInt32BE(data, ref pos);
            ulong lo = ReadUInt32BE(data, ref pos);
            return (hi << 32) | lo;
        }

        private static float ReadFloat32BE(byte[] data, ref int pos)
        {
            uint bits = ReadUInt32BE(data, ref pos);
            return new Float32Union { Bits = bits }.Value;
        }

        private static double ReadFloat64BE(byte[] data, ref int pos)
        {
            ulong bits = ReadUInt64BE(data, ref pos);
            return new Float64Union { Bits = bits }.Value;
        }
    }
}
