using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace AgaViewer.Core
{
    /// <summary>
    /// Zero-dependency pure C# reader for COLOPL's MsgPack + Zlib + LZ4-chunked string-pool
    /// master tables (*.json.bytes inside jp/assets/scene/8d486d399eabc125aecef8eef47f3161.unity3d).
    /// </summary>
    public sealed class MsgPackTableReader
    {
        private static readonly uint[] Crc32Table = BuildCrc32Table();

        private readonly string[] _rowKeys;
        private readonly string[] _colNames;
        private readonly uint[] _rowHashes;
        private readonly uint[] _colHashes;
        private readonly byte[][] _rowPayloads;
        private readonly byte[] _stringPool;

        public IReadOnlyList<string> RowKeys => _rowKeys;
        public IReadOnlyList<string> ColumnNames => _colNames;
        public int RowCount => _rowHashes.Length;

        private MsgPackTableReader(
            string[] rowKeys,
            string[] colNames,
            uint[] rowHashes,
            uint[] colHashes,
            byte[][] rowPayloads,
            byte[] stringPool)
        {
            _rowKeys = rowKeys;
            _colNames = colNames;
            _rowHashes = rowHashes;
            _colHashes = colHashes;
            _rowPayloads = rowPayloads;
            _stringPool = stringPool;
        }

        public static uint ComputeCrc32(string text)
        {
            if (string.IsNullOrEmpty(text))
                return 0;
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < bytes.Length; i++)
            {
                crc = (crc >> 8) ^ Crc32Table[(crc ^ bytes[i]) & 0xFF];
            }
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
            int pos = 0;
            var root = ReadValue(rawBytes, ref pos, null) as object[];
            if (root == null || root.Length < 6)
                throw new InvalidDataException("Unexpected MsgPackTable root layout.");

            byte[] keysZlib = (byte[])root[0];
            byte[] colsZlib = (byte[])root[1];
            uint[] rowHashes = ToUIntArray((object[])root[2]);
            uint[] colHashes = ToUIntArray((object[])root[3]);

            var payloadObjs = (object[])root[4];
            var rowPayloads = new byte[payloadObjs.Length][];
            for (int i = 0; i < payloadObjs.Length; i++)
                rowPayloads[i] = (byte[])payloadObjs[i];

            byte[] poolBlob = (byte[])root[5];

            string[] rowKeys = ReadLengthPrefixedStrings(DecompressZlib(keysZlib));
            string[] colNames = ReadLengthPrefixedStrings(DecompressZlib(colsZlib));
            byte[] stringPool = DecompressStringPool(poolBlob);

            return new MsgPackTableReader(rowKeys, colNames, rowHashes, colHashes, rowPayloads, stringPool);
        }

        public bool TryGetRow(string rowKey, out Dictionary<string, object> row)
        {
            row = null;
            uint h = ComputeCrc32(rowKey);
            int rIdx = Array.BinarySearch(_rowHashes, h);
            if (rIdx < 0 || rIdx >= _rowPayloads.Length)
                return false;

            object[] cells = DecodeRow(rIdx);
            if (cells == null)
                return false;

            row = new Dictionary<string, object>(_colNames.Length, StringComparer.Ordinal);
            // Map each column name via its CRC32 hash into sorted _colHashes order
            for (int i = 0; i < _colNames.Length; i++)
            {
                uint ch = ComputeCrc32(_colNames[i]);
                int cIdx = Array.BinarySearch(_colHashes, ch);
                if (cIdx >= 0 && cIdx < cells.Length)
                    row[_colNames[i]] = cells[cIdx];
            }
            return true;
        }

        public string GetString(string rowKey, string colName, string fallback = "")
        {
            uint rh = ComputeCrc32(rowKey);
            int rIdx = Array.BinarySearch(_rowHashes, rh);
            if (rIdx < 0 || rIdx >= _rowPayloads.Length)
                return fallback;

            uint ch = ComputeCrc32(colName);
            int cIdx = Array.BinarySearch(_colHashes, ch);
            if (cIdx < 0)
                return fallback;

            object[] cells = DecodeRow(rIdx);
            if (cells == null || cIdx >= cells.Length || cells[cIdx] == null)
                return fallback;

            return cells[cIdx].ToString();
        }

        public int GetColumnIndex(string colName)
        {
            if (string.IsNullOrEmpty(colName)) return -1;
            uint ch = ComputeCrc32(colName);
            int cIdx = Array.BinarySearch(_colHashes, ch);
            return cIdx >= 0 ? cIdx : -1;
        }

        public object[] GetRowCells(string rowKey)
        {
            if (string.IsNullOrEmpty(rowKey)) return null;
            return GetRowCellsByHash(ComputeCrc32(rowKey));
        }

        public object[] GetRowCellsByHash(uint rh)
        {
            int rIdx = Array.BinarySearch(_rowHashes, rh);
            if (rIdx < 0 || rIdx >= _rowPayloads.Length)
                return null;
            return DecodeRow(rIdx);
        }

        public static string ReadCellString(object[] cells, int colIdx, string fallback = "")
        {
            if (cells == null || colIdx < 0 || colIdx >= cells.Length || cells[colIdx] == null)
                return fallback;
            return cells[colIdx].ToString();
        }

        public static int ReadCellInt(object[] cells, int colIdx, int fallback = 0)
        {
            if (cells == null || colIdx < 0 || colIdx >= cells.Length || cells[colIdx] == null)
                return fallback;
            try { return Convert.ToInt32(cells[colIdx]); }
            catch { return fallback; }
        }

        public static uint ReadCellUInt(object[] cells, int colIdx, uint fallback = 0u)
        {
            if (cells == null || colIdx < 0 || colIdx >= cells.Length || cells[colIdx] == null)
                return fallback;
            try { return Convert.ToUInt32(cells[colIdx]); }
            catch { return fallback; }
        }

        private object[] DecodeRow(int rowIndex)
        {
            byte[] payload = _rowPayloads[rowIndex];
            if (payload == null || payload.Length == 0)
                return null;
            int pos = 0;
            return ReadValue(payload, ref pos, _stringPool) as object[];
        }

        private static uint[] ToUIntArray(object[] arr)
        {
            var res = new uint[arr.Length];
            for (int i = 0; i < arr.Length; i++)
                res[i] = Convert.ToUInt32(arr[i]);
            return res;
        }

        private static byte[] DecompressZlib(byte[] data)
        {
            if (data == null || data.Length < 2)
                return Array.Empty<byte>();
            // Skip 2-byte zlib header (0x78 0x9C / 0x78 0xDA / 0x78 0x01)
            using (var ms = new MemoryStream(data, 2, data.Length - 2))
            using (var ds = new DeflateStream(ms, CompressionMode.Decompress))
            using (var outMs = new MemoryStream())
            {
                ds.CopyTo(outMs);
                return outMs.ToArray();
            }
        }

        private static string[] ReadLengthPrefixedStrings(byte[] buf)
        {
            var list = new List<string>();
            int i = 0;
            while (i < buf.Length)
            {
                int len = buf[i++];
                if (i + len > buf.Length)
                    break;
                list.Add(Encoding.UTF8.GetString(buf, i, len));
                i += len;
            }
            return list.ToArray();
        }

        private static byte[] DecompressStringPool(byte[] poolBlob)
        {
            if (poolBlob == null || poolBlob.Length == 0)
                return Array.Empty<byte>();

            int pos = 0;
            var chunks = ReadValue(poolBlob, ref pos, null) as object[];
            if (chunks == null)
                return poolBlob;

            using (var outMs = new MemoryStream(chunks.Length * 32768))
            {
                byte[] scratch = new byte[65536];
                for (int i = 0; i < chunks.Length; i++)
                {
                    if (chunks[i] is ExtValue ext)
                    {
                        // Grow the scratch buffer if a chunk decompresses to more than it can hold.
                        int written;
                        while ((written = DecompressLz4Block(ext.Data, scratch)) < 0)
                        {
                            if (scratch.Length >= 64 * 1024 * 1024)
                                throw new InvalidDataException("String-pool chunk exceeds 64 MB when decompressed.");
                            scratch = new byte[scratch.Length * 2];
                        }
                        outMs.Write(scratch, 0, written);
                    }
                    else if (chunks[i] is byte[] rawChunk)
                    {
                        outMs.Write(rawChunk, 0, rawChunk.Length);
                    }
                }
                return outMs.ToArray();
            }
        }

        private static int DecompressLz4Block(byte[] src, byte[] dst)
        {
            // Returns bytes written, or -1 if dst is too small (caller grows it). Throws on corrupt/truncated input.
            int sp = 0;
            int dp = 0;
            int srcLen = src.Length;
            int dstLen = dst.Length;

            while (sp < srcLen)
            {
                int token = src[sp++];
                int litLen = token >> 4;
                if (litLen == 15)
                {
                    int b;
                    do
                    {
                        if (sp >= srcLen) throw new InvalidDataException("Truncated LZ4 literal length.");
                        b = src[sp++];
                        litLen += b;
                    } while (b == 255);
                }

                if (litLen > 0)
                {
                    if (sp + litLen > srcLen) throw new InvalidDataException("Truncated LZ4 literals.");
                    if (dp + litLen > dstLen) return -1;
                    Buffer.BlockCopy(src, sp, dst, dp, litLen);
                    sp += litLen;
                    dp += litLen;
                }

                if (sp >= srcLen)
                    break;

                if (sp + 2 > srcLen) throw new InvalidDataException("Truncated LZ4 match offset.");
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
                        if (sp >= srcLen) throw new InvalidDataException("Truncated LZ4 match length.");
                        b = src[sp++];
                        matchLen += b;
                    } while (b == 255);
                }

                if (dp + matchLen > dstLen) return -1;
                int matchPos = dp - offset;
                for (int m = 0; m < matchLen; m++)
                {
                    dst[dp++] = dst[matchPos++];
                }
            }

            return dp;
        }

        private sealed class ExtValue
        {
            public sbyte TypeCode;
            public byte[] Data;
        }

        private static string ReadPoolString(byte[] pool, byte[] offsetBytes)
        {
            if (pool == null || offsetBytes == null || offsetBytes.Length == 0)
                return string.Empty;

            int off = 0;
            for (int i = 0; i < offsetBytes.Length; i++)
                off |= offsetBytes[i] << (8 * i);

            if (off < 0 || off + 2 > pool.Length)
                return string.Empty;

            int len = pool[off] | (pool[off + 1] << 8);
            if (off + 2 + len > pool.Length)
                len = pool.Length - (off + 2);
            return len > 0 ? Encoding.UTF8.GetString(pool, off + 2, len) : string.Empty;
        }

        private static object ReadValue(byte[] data, ref int pos, byte[] stringPool)
        {
            if (pos >= data.Length)
                return null;

            byte b = data[pos++];

            // Positive fixint
            if (b <= 0x7F) return (int)b;
            // Fixmap
            if (b >= 0x80 && b <= 0x8F) return ReadMap(data, ref pos, b & 0x0F, stringPool);
            // Fixarray
            if (b >= 0x90 && b <= 0x9F) return ReadArray(data, ref pos, b & 0x0F, stringPool);
            // Fixstr
            if (b >= 0xA0 && b <= 0xBF) return ReadStr(data, ref pos, b & 0x1F);
            // Negative fixint
            if (b >= 0xE0) return (int)(sbyte)b;

            switch (b)
            {
                case 0xC0: return null;
                case 0xC2: return false;
                case 0xC3: return true;
                case 0xC4: return ReadBin(data, ref pos, data[pos++]);
                case 0xC5: return ReadBin(data, ref pos, ReadUInt16BE(data, ref pos));
                case 0xC6: return ReadBin(data, ref pos, (int)ReadUInt32BE(data, ref pos));
                case 0xC7: return ReadExt(data, ref pos, data[pos++], stringPool);
                case 0xC8: return ReadExt(data, ref pos, ReadUInt16BE(data, ref pos), stringPool);
                case 0xC9: return ReadExt(data, ref pos, (int)ReadUInt32BE(data, ref pos), stringPool);
                case 0xCA: return ReadFloat32BE(data, ref pos);
                case 0xCB: return ReadFloat64BE(data, ref pos);
                case 0xCC: return (uint)data[pos++];
                case 0xCD: return (uint)ReadUInt16BE(data, ref pos);
                case 0xCE: return ReadUInt32BE(data, ref pos);
                case 0xCF: return ReadUInt64BE(data, ref pos);
                case 0xD0: return (int)(sbyte)data[pos++];
                case 0xD1: return (int)(short)ReadUInt16BE(data, ref pos);
                case 0xD2: return (int)ReadUInt32BE(data, ref pos);
                case 0xD3: return (long)ReadUInt64BE(data, ref pos);
                case 0xD4: return ReadExt(data, ref pos, 1, stringPool);
                case 0xD5: return ReadExt(data, ref pos, 2, stringPool);
                case 0xD6: return ReadExt(data, ref pos, 4, stringPool);
                case 0xD7: return ReadExt(data, ref pos, 8, stringPool);
                case 0xD8: return ReadExt(data, ref pos, 16, stringPool);
                case 0xD9: return ReadStr(data, ref pos, data[pos++]);
                case 0xDA: return ReadStr(data, ref pos, ReadUInt16BE(data, ref pos));
                case 0xDB: return ReadStr(data, ref pos, (int)ReadUInt32BE(data, ref pos));
                case 0xDC: return ReadArray(data, ref pos, ReadUInt16BE(data, ref pos), stringPool);
                case 0xDD: return ReadArray(data, ref pos, (int)ReadUInt32BE(data, ref pos), stringPool);
                case 0xDE: return ReadMap(data, ref pos, ReadUInt16BE(data, ref pos), stringPool);
                case 0xDF: return ReadMap(data, ref pos, (int)ReadUInt32BE(data, ref pos), stringPool);
                default:
                    throw new InvalidDataException($"Unsupported MsgPack byte 0x{b:X2} at {pos - 1}");
            }
        }

        private static object[] ReadArray(byte[] data, ref int pos, int count, byte[] stringPool)
        {
            var arr = new object[count];
            for (int i = 0; i < count; i++)
                arr[i] = ReadValue(data, ref pos, stringPool);
            return arr;
        }

        private static Dictionary<object, object> ReadMap(byte[] data, ref int pos, int count, byte[] stringPool)
        {
            var dict = new Dictionary<object, object>(count);
            for (int i = 0; i < count; i++)
            {
                object k = ReadValue(data, ref pos, stringPool);
                object v = ReadValue(data, ref pos, stringPool);
                if (k != null) dict[k] = v;
            }
            return dict;
        }

        private static string ReadStr(byte[] data, ref int pos, int len)
        {
            string s = Encoding.UTF8.GetString(data, pos, len);
            pos += len;
            return s;
        }

        private static byte[] ReadBin(byte[] data, ref int pos, int len)
        {
            var buf = new byte[len];
            Buffer.BlockCopy(data, pos, buf, 0, len);
            pos += len;
            return buf;
        }

        private static object ReadExt(byte[] data, ref int pos, int len, byte[] stringPool)
        {
            sbyte typeCode = (sbyte)data[pos++];
            byte[] payload = ReadBin(data, ref pos, len);
            if (typeCode == 1 && stringPool != null)
                return ReadPoolString(stringPool, payload);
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
            byte[] tmp = { data[pos + 3], data[pos + 2], data[pos + 1], data[pos] };
            pos += 4;
            return BitConverter.ToSingle(tmp, 0);
        }

        private static double ReadFloat64BE(byte[] data, ref int pos)
        {
            byte[] tmp =
            {
                data[pos + 7], data[pos + 6], data[pos + 5], data[pos + 4],
                data[pos + 3], data[pos + 2], data[pos + 1], data[pos]
            };
            pos += 8;
            return BitConverter.ToDouble(tmp, 0);
        }
    }
}
