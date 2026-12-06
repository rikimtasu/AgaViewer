using System;
using System.IO;
using System.Text;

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
        private const int CrcPrefixLength = 32;
        private const int EncStartPos = 8;
        private const int EncEndPos = 136;

        private static readonly byte[] Keys =
        {
            0x1B, 0x59, 0x62, 0x33, 0x78, 0x76, 0x45, 0xB3,
            0x5B, 0x48, 0x39, 0xD7, 0x9C, 0x21, 0x89, 0x94
        };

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

            // Detect optional 32-byte "CRC32..." prefix
            byte[] probe = new byte[40];
            _baseStream.Seek(0, SeekOrigin.Begin);
            int read = _baseStream.Read(probe, 0, probe.Length);

            if (read >= 32 && probe[0] == 'C' && probe[1] == 'R' && probe[2] == 'C' && probe[3] == '3' && probe[4] == '2')
            {
                _offset = CrcPrefixLength;
            }
            else
            {
                _offset = 0;
            }

            long effectiveLen = overrideFullLength.HasValue ? overrideFullLength.Value : _baseStream.Length;
            _seed = (uint)Math.Max(0, effectiveLen - _offset);

            if (forceEncrypted.HasValue)
            {
                _encrypted = forceEncrypted.Value;
            }
            else
            {
                // Auto-detect decrypted/unencrypted bundles (e.g. AGA Helper v0.625 CRC-stripped & decrypted or decompressed):
                // In plain UnityFS/UnityRaw/UnityWeb bundles, bytes [offset+8..offset+11] are big-endian format version 00 00 00 06..0C
                bool looksPlain = false;
                if (read >= _offset + 12)
                {
                    bool isUnityRawOrWeb = probe[_offset] == 'U' && probe[_offset + 1] == 'n' && probe[_offset + 2] == 'i' &&
                                           probe[_offset + 3] == 't' && probe[_offset + 4] == 'y' &&
                                           (probe[_offset + 5] == 'R' || probe[_offset + 5] == 'W');
                    int b8 = probe[_offset + 8];
                    int b9 = probe[_offset + 9];
                    int b10 = probe[_offset + 10];
                    int b11 = probe[_offset + 11];
                    looksPlain = isUnityRawOrWeb || (b8 == 0 && b9 == 0 && b10 == 0 && b11 >= 6 && b11 <= 12);
                }
                _encrypted = !looksPlain;
            }

            _baseStream.Seek(_offset, SeekOrigin.Begin);
            _position = 0;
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

            if (_encrypted && bytesRead > 0)
            {
                ApplyCipher(buffer, offset, bytesRead, startPos, _seed);
            }

            _position += bytesRead;
            return bytesRead;
        }

        private static void ApplyCipher(byte[] buffer, int offset, int count, long streamPos, uint seed)
        {
            long endPos = streamPos + count;
            if (streamPos >= EncEndPos || endPos <= EncStartPos)
                return;

            long cipherStart = Math.Max(streamPos, EncStartPos);
            long cipherEnd = Math.Min(endPos, EncEndPos);

            int bufIndex = offset + (int)(cipherStart - streamPos);
            long keyIndex = (cipherStart + seed) & 15;

            for (long p = cipherStart; p < cipherEnd; p++)
            {
                buffer[bufIndex] ^= Keys[keyIndex & 15];
                bufIndex++;
                keyIndex++;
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
