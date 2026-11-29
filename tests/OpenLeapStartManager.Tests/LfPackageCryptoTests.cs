using System.Text;
using OpenLeapStartManager.Usb.Crypto;

namespace OpenLeapStartManager.Tests;

public class LfPackageCryptoTests
{
    private static readonly byte[] TestAesKey =
    [
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07,
        0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F
    ];

    [Fact]
    public void Aes128CtrStream_RoundTripsMultiBlockPayloadWithCounterCarry()
    {
        // Initial counter ends with 0xFF so block 1 -> block 2 exercises big-endian carry
        var iv = new byte[]
        {
            0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07,
            0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0xFF
        };

        var plaintext = Encoding.ASCII.GetBytes("BZh91AY&SY-this-payload-spans-multiple-aes-ctr-blocks-0123456789!");

        // Encrypt using Aes128CtrStream (CTR is symmetric)
        byte[] ciphertext;
        using (var enc = new Aes128CtrStream(new MemoryStream(plaintext), TestAesKey, iv))
        using (var ms = new MemoryStream())
        {
            enc.CopyTo(ms);
            ciphertext = ms.ToArray();
        }

        Assert.NotEqual(plaintext, ciphertext);

        // Decrypt via LfPackageReader (simulating a .lf3 file: [16-byte IV][ciphertext])
        var lf3Bytes = new byte[16 + ciphertext.Length];
        iv.CopyTo(lf3Bytes, 0);
        ciphertext.CopyTo(lf3Bytes, 16);

        using var decrypted = LfPackageReader.OpenDecryptedBZip2Stream(new MemoryStream(lf3Bytes), TestAesKey);
        using var outMs = new MemoryStream();
        decrypted.CopyTo(outMs);

        Assert.Equal(plaintext, outMs.ToArray());
    }

    [Fact]
    public void LfPackageReader_PassesThroughUnencryptedLf2BZip2Stream()
    {
        var rawLf2 = Encoding.ASCII.GetBytes("BZh91AY&SY-plaintext-lf2-stream");

        using var stream = LfPackageReader.OpenDecryptedBZip2Stream(new MemoryStream(rawLf2));
        using var outMs = new MemoryStream();
        stream.CopyTo(outMs);

        Assert.Equal(rawLf2, outMs.ToArray());
    }

    [Fact]
    public void LfPackageReader_ThrowsOnInvalidCiphertext()
    {
        var garbage = new byte[64];
        Random.Shared.NextBytes(garbage);
        garbage[0] = 0x00; // ensure it doesn't accidentally start with 'B'

        Assert.Throws<InvalidDataException>(() =>
            LfPackageReader.OpenDecryptedBZip2Stream(new MemoryStream(garbage), TestAesKey));
    }
}
