using System.Buffers.Binary;
using System.Text;
using OpenLeapStartManager.Core.Models;
using OpenLeapStartManager.Usb;
using OpenLeapStartManager.Usb.Crypto;
using OpenLeapStartManager.Usb.Dftp;
using OpenLeapStartManager.Usb.Scsi;

namespace OpenLeapStartManager.Tests;

public class ScsiAndDftpProtocolTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "olsm-usb-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void ScsiCdbBuilder_ProducesVerifiedLeapStartCdbs()
    {
        var readControl = ScsiCdbBuilder.BuildRead10(ScsiCdbBuilder.ControlChannelLba, 1);
        Assert.Equal(new byte[] { 0x28, 0x00, 0x00, 0x00, 0x00, 0x20, 0x00, 0x00, 0x01, 0x00 }, readControl);

        var writeData = ScsiCdbBuilder.BuildWrite10Fua(ScsiCdbBuilder.DataChannelLba, 4);
        Assert.Equal(new byte[] { 0x2A, 0x08, 0x00, 0x00, 0x00, 0x40, 0x00, 0x00, 0x04, 0x00 }, writeData);

        Assert.Equal(new byte[] { 0xC1, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, ScsiCdbBuilder.BuildVendorLock());
        Assert.Equal(new byte[] { 0xC2, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, ScsiCdbBuilder.BuildVendorUnlock());
        Assert.Equal(new byte[] { 0xC3, 0x08, 0, 0, 0, 0, 0, 0, 0, 0 }, ScsiCdbBuilder.BuildVendorReadProperty(0x08));
        Assert.Equal(new byte[] { 0xC4, 0x08, 0, 0, 0, 0, 0, 0, 0, 0 }, ScsiCdbBuilder.BuildVendorWriteProperty(0x08));
    }

    [Fact]
    public void UsbBotProtocol_BuildsAndParsesCbwAndCsw()
    {
        var cdb = ScsiCdbBuilder.BuildVendorUnlock();
        var cbw = UsbBotProtocol.BuildCbw(tag: 42, dataTransferLength: 0, ScsiDataDirection.None, cdb);

        Assert.Equal(31, cbw.Length);
        Assert.Equal(UsbBotProtocol.CbwSignature, BinaryPrimitives.ReadUInt32LittleEndian(cbw.AsSpan(0, 4)));
        Assert.Equal(42u, BinaryPrimitives.ReadUInt32LittleEndian(cbw.AsSpan(4, 4)));
        Assert.Equal(10, cbw[14]);
        Assert.Equal(0xC2, cbw[15]);

        var csw = new byte[13];
        BinaryPrimitives.WriteUInt32LittleEndian(csw.AsSpan(0, 4), UsbBotProtocol.CswSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(csw.AsSpan(4, 4), 42u);
        BinaryPrimitives.WriteUInt32LittleEndian(csw.AsSpan(8, 4), 0u);
        csw[12] = UsbBotProtocol.CswStatusPassed;

        var (tag, residue, status) = UsbBotProtocol.ParseCsw(csw, expectedTag: 42);
        Assert.Equal(42u, tag);
        Assert.Equal(0u, residue);
        Assert.Equal(UsbBotProtocol.CswStatusPassed, status);
    }

    [Fact]
    public async Task LeapStartDeviceTransport_ConnectInventoryRemoveInstallAndDisconnect_EndToEnd()
    {
        Directory.CreateDirectory(_tempDir);
        var fakeScsi = new FakeScsiTransport(DeviceFamilyExtensions.LeapFrogVendorId, DeviceFamilyExtensions.LeapStart2020ProductId);

        // Prepare a real AES-128-CTR encrypted .lf3 file on disk using a synthetic test key
        var testKey = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var plainBz2 = Encoding.ASCII.GetBytes("BZh91AY&SY-fake-book-content-for-ipkg-streaming");
        var iv = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        byte[] encrypted;
        using (var enc = new Aes128CtrStream(new MemoryStream(plainBz2), testKey, iv))
        using (var ms = new MemoryStream())
        {
            enc.CopyTo(ms);
            encrypted = ms.ToArray();
        }

        var lf3Path = Path.Combine(_tempDir, "DELO-0x0042001D-000000.lf3");
        await File.WriteAllBytesAsync(lf3Path, [.. iv, .. encrypted]);

        await using var transport = new LeapStartDeviceTransport(
            transportFactory: _ => fakeScsi,
            discoverer: () =>
            [
                new UsbDeviceDescriptorInfo(
                    DeviceFamilyExtensions.LeapFrogVendorId,
                    DeviceFamilyExtensions.LeapStart2020ProductId,
                    "SN-2020-TEST",
                    "LeapStart 2020",
                    "usb://0F63:0043/SN-2020-TEST",
                    DeviceFamily.Delo)
            ],
            aesKey: testKey);

        // 1. Connect -> Unlock (0xC2) + INFO
        var device = await transport.ConnectAsync();
        Assert.True(transport.IsConnected);
        Assert.True(fakeScsi.Unlocked);
        Assert.Equal("SN-2020-TEST", device.Id);
        Assert.Equal(DeviceFamily.Delo, device.Family);
        Assert.Equal(120_000_000, device.MemoryTotalBytes);
        Assert.Equal(45_000_000, device.MemoryFreeBytes);

        // 2. Inventory -> RETR \BookManifest
        var installed = await transport.GetInstalledPackageIdsAsync();
        Assert.Equal(["DELO-0x00420016-000000", "DELO-0x0042001B-000000"], installed);

        // 3. Remove -> RMD
        await transport.RemovePackageAsync("DELO-0x00420016-000000");
        Assert.Contains("RMD DELO-0x00420016-000000", fakeScsi.CommandsReceived);

        // 4. Install -> IPKG + decrypted BZip2 bytes streamed over LBA 0x40
        var book = new BookPackage
        {
            Id = "DELO-0x0042001D-000000",
            Family = DeviceFamily.Delo,
            Title = "Test Book",
            DeviceSizeBytes = 7_000_000,
            LocalFilePath = lf3Path
        };
        await transport.InstallPackageAsync(book);
        Assert.Contains("IPKG DELO-0x0042001D-000000", fakeScsi.CommandsReceived);
        Assert.Equal(plainBz2, fakeScsi.LastWrittenDataPayload[..plainBz2.Length]);

        // 5. Disconnect -> Lock (0xC1)
        await transport.DisconnectAsync();
        Assert.False(transport.IsConnected);
        Assert.True(fakeScsi.Locked);
    }

    private sealed class FakeScsiTransport(ushort vid, ushort pid) : IScsiTransport
    {
        private readonly Queue<string> _controlResponses = new();
        private byte[] _nextDataIn = [];
        private int _dataInOffset;

        public bool IsOpen { get; private set; } = true;
        public ushort VendorId { get; } = vid;
        public ushort ProductId { get; } = pid;
        public string DevicePath => $"fake://{VendorId:X4}:{ProductId:X4}";

        public bool Unlocked { get; private set; }
        public bool Locked { get; private set; }
        public List<string> CommandsReceived { get; } = [];
        public byte[] LastWrittenDataPayload { get; private set; } = [];

        public Task<int> ExecuteCdbAsync(
            ReadOnlyMemory<byte> cdb,
            Memory<byte> dataBuffer,
            ScsiDataDirection direction,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            var op = cdb.Span[0];
            switch (op)
            {
                case 0xC2:
                    Unlocked = true;
                    return Task.FromResult(0);
                case 0xC1:
                    Locked = true;
                    return Task.FromResult(0);
                case 0x2A: // WRITE(10)
                {
                    var lba = BinaryPrimitives.ReadUInt32BigEndian(cdb.Span.Slice(2, 4));
                    if (lba == ScsiCdbBuilder.ControlChannelLba)
                    {
                        var cmd = Encoding.ASCII.GetString(dataBuffer.Span).Trim('\0', '\r', '\n');
                        CommandsReceived.Add(cmd);
                        HandleDftpCommand(cmd);
                    }
                    else if (lba == ScsiCdbBuilder.DataChannelLba)
                    {
                        LastWrittenDataPayload = dataBuffer.ToArray();
                    }
                    return Task.FromResult(dataBuffer.Length);
                }
                case 0x28: // READ(10)
                {
                    var lba = BinaryPrimitives.ReadUInt32BigEndian(cdb.Span.Slice(2, 4));
                    dataBuffer.Span.Clear();
                    if (lba == ScsiCdbBuilder.ControlChannelLba)
                    {
                        var resp = _controlResponses.Count > 0 ? _controlResponses.Dequeue() : "200 OK\n";
                        var bytes = Encoding.ASCII.GetBytes(resp);
                        bytes.CopyTo(dataBuffer.Span);
                        return Task.FromResult(dataBuffer.Length);
                    }
                    if (lba == ScsiCdbBuilder.DataChannelLba)
                    {
                        var remaining = Math.Max(0, _nextDataIn.Length - _dataInOffset);
                        var toCopy = Math.Min(remaining, dataBuffer.Length);
                        _nextDataIn.AsSpan(_dataInOffset, toCopy).CopyTo(dataBuffer.Span);
                        _dataInOffset += toCopy;
                        return Task.FromResult(dataBuffer.Length);
                    }
                    return Task.FromResult(0);
                }
                default:
                    throw new NotSupportedException($"Unexpected SCSI opcode 0x{op:X2}");
            }
        }

        private void HandleDftpCommand(string cmd)
        {
            if (cmd == "INFO")
            {
                var info = "SerialNumber=SN-2020-TEST\nProductName=LeapStart 2020\nFirmwareVersion=2.1.0\nLocale=en_GB\nMemoryTotal=120000000\nMemoryFree=45000000\n";
                _nextDataIn = Encoding.UTF8.GetBytes(info);
                _dataInOffset = 0;
                _controlResponses.Enqueue($"200 OK:{_nextDataIn.Length}\n");
            }
            else if (cmd.StartsWith("RETR \\BookManifest", StringComparison.OrdinalIgnoreCase))
            {
                var manifest = "DELO-0x00420016-000000\nDELO-0x0042001B-000000\n";
                _nextDataIn = Encoding.UTF8.GetBytes(manifest);
                _dataInOffset = 0;
                _controlResponses.Enqueue($"200 OK:{_nextDataIn.Length}\n");
            }
            else if (cmd.StartsWith("RETR \\AppManifest", StringComparison.OrdinalIgnoreCase))
            {
                _controlResponses.Enqueue("550 Not Found\n");
            }
            else if (cmd.StartsWith("IPKG ", StringComparison.OrdinalIgnoreCase))
            {
                _controlResponses.Enqueue("103 CONT\n");
                _controlResponses.Enqueue("200 OK\n");
            }
            else
            {
                _controlResponses.Enqueue("200 OK\n");
            }
        }

        public ValueTask DisposeAsync()
        {
            IsOpen = false;
            return ValueTask.CompletedTask;
        }
    }
}
