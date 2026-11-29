using System.Security.Cryptography;

namespace OpenLeapStartManager.Usb.Crypto;

/// <summary>
/// Streaming AES-128-CTR transform using big-endian 128-bit counter increment
/// (matching Crypto++ CTR_Mode&lt;Rijndael&gt; in LeapStart_Plugin.exe).
/// </summary>
public sealed class Aes128CtrStream : Stream
{
    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private readonly Aes _aes;
    private readonly ICryptoTransform _ecbEncryptor;
    private readonly byte[] _counter = new byte[16];
    private readonly byte[] _keystream = new byte[16];
    private int _keystreamOffset = 16;
    private bool _disposed;

    public Aes128CtrStream(Stream inner, ReadOnlySpan<byte> key, ReadOnlySpan<byte> initialCounter, bool leaveOpen = false)
    {
        if (key.Length != 16)
            throw new ArgumentException("AES-128 key must be exactly 16 bytes.", nameof(key));
        if (initialCounter.Length != 16)
            throw new ArgumentException("AES-128-CTR IV/counter must be exactly 16 bytes.", nameof(initialCounter));

        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _leaveOpen = leaveOpen;

        initialCounter.CopyTo(_counter);

        _aes = Aes.Create();
        _aes.KeySize = 128;
        _aes.Key = key.ToArray();
        _aes.Mode = CipherMode.ECB;
        _aes.Padding = PaddingMode.None;
        _ecbEncryptor = _aes.CreateEncryptor();
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position
    {
        get => _inner.Position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var read = _inner.Read(buffer, offset, count);
        if (read > 0)
            XorInPlace(buffer.AsSpan(offset, read));
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var read = _inner.Read(buffer);
        if (read > 0)
            XorInPlace(buffer[..read]);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read > 0)
            XorInPlace(buffer.Span[..read]);
        return read;
    }

    private void XorInPlace(Span<byte> data)
    {
        for (var i = 0; i < data.Length; i++)
        {
            if (_keystreamOffset == 16)
            {
                _ecbEncryptor.TransformBlock(_counter, 0, 16, _keystream, 0);
                IncrementCounterBigEndian(_counter);
                _keystreamOffset = 0;
            }

            data[i] ^= _keystream[_keystreamOffset++];
        }
    }

    internal static void IncrementCounterBigEndian(byte[] counter)
    {
        for (var i = counter.Length - 1; i >= 0; i--)
        {
            if (++counter[i] != 0)
                break;
        }
    }

    public override void Flush() => _inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            _ecbEncryptor.Dispose();
            _aes.Dispose();
            if (!_leaveOpen)
                _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
