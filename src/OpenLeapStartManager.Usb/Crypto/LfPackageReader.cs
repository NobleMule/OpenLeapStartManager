using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;

namespace OpenLeapStartManager.Usb.Crypto;

/// <summary>
/// Opens LeapStart .lf2 (plaintext BZip2) and .lf3 (16-byte IV + AES-128-CTR encrypted BZip2) packages.
/// </summary>
public static class LfPackageReader
{
    /// <summary>
    /// Environment variable name holding a 32-character hex AES-128 key for .lf3 decryption.
    /// </summary>
    public const string AesKeyEnvironmentVariable = "OLSM_AES_KEY";

    /// <summary>
    /// Default local user key file path (%LocalAppData%/OpenLeapStartManager/aes128.key).
    /// </summary>
    public static string GetDefaultKeyFilePath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return Path.Combine(baseDir, "OpenLeapStartManager", "aes128.key");
    }

    /// <summary>
    /// Resolves the 16-byte AES-128 key from an explicit override, the OLSM_AES_KEY environment variable,
    /// or the local user key file (%LocalAppData%/OpenLeapStartManager/aes128.key).
    /// </summary>
    public static byte[] ResolveAesKey(ReadOnlySpan<byte> explicitKey = default)
    {
        if (!explicitKey.IsEmpty)
        {
            if (explicitKey.Length != 16)
                throw new ArgumentException("AES-128 key must be exactly 16 bytes.", nameof(explicitKey));
            return explicitKey.ToArray();
        }

        var envHex = Environment.GetEnvironmentVariable(AesKeyEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(envHex))
            return ParseKeyHex(envHex);

        var keyPath = GetDefaultKeyFilePath();
        if (File.Exists(keyPath))
        {
            var raw = File.ReadAllBytes(keyPath);
            if (raw.Length == 16)
                return raw;

            var text = System.Text.Encoding.UTF8.GetString(raw).Trim();
            if (!string.IsNullOrWhiteSpace(text))
                return ParseKeyHex(text);
        }

        throw new InvalidOperationException(
            $"No 16-byte AES-128 key configured for .lf3 decryption. Set the '{AesKeyEnvironmentVariable}' " +
            $"environment variable (32 hex chars) or place the key in '{keyPath}'.");
    }

    public static byte[] ParseKeyHex(string hex)
    {
        var cleaned = hex.Replace(" ", string.Empty, StringComparison.Ordinal)
                         .Replace("-", string.Empty, StringComparison.Ordinal)
                         .Trim();
        var bytes = Convert.FromHexString(cleaned);
        if (bytes.Length != 16)
            throw new FormatException($"Expected 16-byte (32 hex char) AES-128 key, got {bytes.Length} bytes.");
        return bytes;
    }

    /// <summary>
    /// Opens a .lf2 or .lf3 file and returns a stream positioned at the start of the decrypted BZip2 payload
    /// (verified to begin with the "BZh" magic header).
    /// </summary>
    public static Stream OpenDecryptedBZip2Stream(string filePath, ReadOnlySpan<byte> aesKey = default)
    {
        var fileStream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);

        try
        {
            return OpenDecryptedBZip2Stream(fileStream, aesKey, leaveOpen: false);
        }
        catch
        {
            fileStream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Wraps an input .lf2/.lf3 stream and returns a stream positioned at the decrypted BZip2 payload.
    /// </summary>
    public static Stream OpenDecryptedBZip2Stream(Stream source, ReadOnlySpan<byte> aesKey = default, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(source);

        var header = new byte[16];
        var read = ReadExactlyUpTo(source, header);

        // Plaintext .lf2 / raw .bz2 starts directly with "BZh"
        if (read >= 3 && header[0] == (byte)'B' && header[1] == (byte)'Z' && header[2] == (byte)'h')
        {
            if (source.CanSeek)
            {
                source.Seek(-read, SeekOrigin.Current);
                return leaveOpen ? new NonClosingStreamWrapper(source) : source;
            }

            return new PrefixStream(header[..read], source, leaveOpen);
        }

        if (read < 16)
            throw new InvalidDataException("Package stream is too short to contain a 16-byte AES-128-CTR IV.");

        // Encrypted .lf3: bytes 0..15 = IV, bytes 16..EOF = AES-128-CTR ciphertext
        var key = ResolveAesKey(aesKey);
        var ctrStream = new Aes128CtrStream(source, key, header, leaveOpen);
        var magic = new byte[3];
        var magicRead = ReadExactlyUpTo(ctrStream, magic);
        if (magicRead < 3 || magic[0] != (byte)'B' || magic[1] != (byte)'Z' || magic[2] != (byte)'h')
        {
            ctrStream.Dispose();
            throw new InvalidDataException("Decrypted .lf3 payload did not start with BZip2 header ('BZh').");
        }

        return new PrefixStream(magic, ctrStream, leaveOpen: false);
    }

    /// <summary>
    /// Opens a .lf2 or .lf3 file as a decompressed stream (BZip2-decompressed payload).
    /// </summary>
    public static Stream OpenDecompressedPayloadStream(string filePath, ReadOnlySpan<byte> aesKey = default)
    {
        var bz2Stream = OpenDecryptedBZip2Stream(filePath, aesKey);
        try
        {
            return BZip2Stream.Create(bz2Stream, CompressionMode.Decompress, decompressConcatenated: false, leaveOpen: false);
        }
        catch
        {
            bz2Stream.Dispose();
            throw;
        }
    }

    private static int ReadExactlyUpTo(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer, total, buffer.Length - total);
            if (n == 0)
                break;
            total += n;
        }
        return total;
    }

    private sealed class PrefixStream(byte[] prefix, Stream inner, bool leaveOpen) : Stream
    {
        private int _prefixOffset;
        private bool _disposed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_prefixOffset < prefix.Length)
            {
                var toCopy = Math.Min(count, prefix.Length - _prefixOffset);
                Buffer.BlockCopy(prefix, _prefixOffset, buffer, offset, toCopy);
                _prefixOffset += toCopy;
                return toCopy;
            }
            return inner.Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_prefixOffset < prefix.Length)
            {
                var toCopy = Math.Min(buffer.Length, prefix.Length - _prefixOffset);
                prefix.AsSpan(_prefixOffset, toCopy).CopyTo(buffer.Span);
                _prefixOffset += toCopy;
                return toCopy;
            }
            return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _disposed = true;
                if (!leaveOpen)
                    inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class NonClosingStreamWrapper(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
