using System;
using System.IO;

namespace AgaViewer.Core
{
    /// <summary>
    /// Read-only decrypting stream matching Alice Gear Aegis's IO.AssetBundleEncStream.
    /// Skips the 32-byte "CRC321..." prefix if present and XOR-decrypts bytes [8..136)
    /// right after the "UnityFS\0" header, allowing AssetBundle.LoadFromStreamAsync
    /// directly from the DMM cache with zero disk duplication.
    /// </summary>
    public sealed class AssetBundleEncStream : Stream
    {
        internal const int CrcPrefixLength = 32;
        internal const int EncStartPos = 8;
        internal const int EncEndPos = 136;

        private static readonly byte[] Keys =
        {
            0x1B, 0x59, 0x62, 0x33, 0x78, 0x76, 0x45, 0xB3,
            0x5B, 0x48, 0x39, 0xD7, 0x9C, 0x21, 0x89, 0x94
        };

        [ThreadStatic]
        private static byte[] t_probeBuf;

        private readonly Stream _baseStream;
        private readonly long _offset;
        private readonly bool _encrypted;
        private readonly uint _seed;
        private long _position;
        private bool _disposed;

        public AssetBundleEncStream(string filePath, bool? forceEncrypted = null)
            : this(new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536), forceEncrypted)
        {
        }

        public AssetBundleEncStream(Stream baseStream, bool? forceEncrypted = null, long? overrideFullLength = null)
        {
            _baseStream = baseStream ?? throw new ArgumentNullException(nameof(baseStream));

            byte[] probe = t_probeBuf ?? (t_probeBuf = new byte[48]);
            _baseStream.Seek(0, SeekOrigin.Begin);
            int read = _baseStream.Read(probe, 0, 44);

            long effectiveLen = overrideFullLength.HasValue ? overrideFullLength.Value : _baseStream.Length;
            DetectHeader(probe, read, effectiveLen, forceEncrypted, out int dataOffset, out bool encrypted, out uint seed);

            _offset = dataOffset;
            _encrypted = encrypted;
            _seed = seed;

            _baseStream.Seek(_offset, SeekOrigin.Begin);
            _position = 0;
        }

        internal static void DetectHeader(
            byte[] probe,
            int read,
            long fullFileLength,
            bool? forceEncrypted,
            out int dataOffset,
            out bool encrypted,
            out uint seed)
        {
            if (read >= 32 && probe[0] == 'C' && probe[1] == 'R' && probe[2] == 'C' && probe[3] == '3' && probe[4] == '2')
                dataOffset = CrcPrefixLength;
            else
                dataOffset = 0;

            seed = (uint)Math.Max(0, fullFileLength - dataOffset);

            if (forceEncrypted.HasValue)
            {
                encrypted = forceEncrypted.Value;
                return;
            }

            // Auto-detect decrypted/unencrypted bundles:
            // In plain UnityFS/UnityRaw/UnityWeb bundles, bytes [offset+8..offset+11] are big-endian format version 00 00 00 06..0C
            bool looksPlain = false;
            if (read >= dataOffset + 12)
            {
                bool isUnityRawOrWeb = probe[dataOffset] == 'U' && probe[dataOffset + 1] == 'n' && probe[dataOffset + 2] == 'i' &&
                                       probe[dataOffset + 3] == 't' && probe[dataOffset + 4] == 'y' &&
                                       (probe[dataOffset + 5] == 'R' || probe[dataOffset + 5] == 'W');
                looksPlain = isUnityRawOrWeb ||
                             (probe[dataOffset + 8] == 0 && probe[dataOffset + 9] == 0 && probe[dataOffset + 10] == 0 &&
                              probe[dataOffset + 11] >= 6 && probe[dataOffset + 11] <= 12);
            }
            encrypted = !looksPlain;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _baseStream.Length - _offset;

        public override long Position
        {
            get => _position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override void Flush() { }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target;
            switch (origin)
            {
                case SeekOrigin.Begin:
                    target = offset;
                    break;
                case SeekOrigin.Current:
                    target = _position + offset;
                    break;
                case SeekOrigin.End:
                    target = Length + offset;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(origin));
            }

            if (target < 0)
                target = 0;

            _baseStream.Seek(_offset + target, SeekOrigin.Begin);
            _position = target;
            return _position;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            long startPos = _position;
            int bytesRead = _baseStream.Read(buffer, offset, count);

            if (_encrypted && bytesRead > 0 && startPos < EncEndPos)
            {
                ApplyCipher(buffer, offset, bytesRead, startPos, _seed);
            }

            _position += bytesRead;
            return bytesRead;
        }

        internal static void ApplyCipher(byte[] buffer, int offset, int count, long streamPos, uint seed)
        {
            long endPos = streamPos + count;
            if (streamPos >= EncEndPos || endPos <= EncStartPos)
                return;

            long cipherStart = streamPos > EncStartPos ? streamPos : EncStartPos;
            long cipherEnd = endPos < EncEndPos ? endPos : EncEndPos;

            int bufIndex = offset + (int)(cipherStart - streamPos);
            int keyIndex = (int)((cipherStart + seed) & 15);
            int remaining = (int)(cipherEnd - cipherStart);
            byte[] keys = Keys;

            while (remaining > 0)
            {
                buffer[bufIndex++] ^= keys[keyIndex];
                keyIndex = (keyIndex + 1) & 15;
                remaining--;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                    _baseStream.Dispose();
                _disposed = true;
            }
            base.Dispose(disposing);
        }
    }
}
