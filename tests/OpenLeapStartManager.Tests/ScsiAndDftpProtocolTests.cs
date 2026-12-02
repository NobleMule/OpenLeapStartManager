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
    public void WindowsScsiPassThroughTransport_BuildBuffer_MatchesWindowsNtddscsiLayout()
    {
        var writeCdb = ScsiCdbBuilder.BuildWrite10Fua(ScsiCdbBuilder.ControlChannelLba, 1);
        var payload = Encoding.ASCII.GetBytes("INFO\n");

        // 64-bit SCSI_PASS_THROUGH layout: Length=56, DataBufferOffset=88, SenseInfoOffset=56, Cdb at 36
        var buf64 = WindowsScsiPassThroughTransport.BuildScsiPassThroughBuffer(
            writeCdb,
            payload,
            payload.Length,
            ScsiDataDirection.Out,
            timeoutSeconds: 15,
            is64Bit: true,
            out var sense64,
            out var data64);

        Assert.Equal(56, BinaryPrimitives.ReadUInt16LittleEndian(buf64.AsSpan(0, 2)));
        Assert.Equal(10, buf64[6]);
        Assert.Equal(32, buf64[7]);
        Assert.Equal((byte)ScsiDataDirection.Out, buf64[8]);
        Assert.Equal((uint)payload.Length, BinaryPrimitives.ReadUInt32LittleEndian(buf64.AsSpan(12, 4)));
        Assert.Equal(15u, BinaryPrimitives.ReadUInt32LittleEndian(buf64.AsSpan(16, 4)));
        Assert.Equal(56, sense64);
        Assert.Equal(88, data64);
        Assert.Equal(88uL, BinaryPrimitives.ReadUInt64LittleEndian(buf64.AsSpan(24, 8)));
        Assert.Equal(56u, BinaryPrimitives.ReadUInt32LittleEndian(buf64.AsSpan(32, 4)));
        Assert.Equal(writeCdb, buf64.AsSpan(36, 10).ToArray());
        Assert.Equal(payload, buf64.AsSpan(88, payload.Length).ToArray());

        // 32-bit SCSI_PASS_THROUGH layout (NO_DATA 0xC2): Length=44, DataBufferOffset=80, SenseInfoOffset=44, Cdb at 28
        var unlockCdb = ScsiCdbBuilder.BuildVendorUnlock();
        var buf32 = WindowsScsiPassThroughTransport.BuildScsiPassThroughBuffer(
            unlockCdb,
            ReadOnlySpan<byte>.Empty,
            0,
            ScsiDataDirection.None,
            timeoutSeconds: 10,
            is64Bit: false,
            out var sense32,
            out var data32);

        Assert.Equal(44, BinaryPrimitives.ReadUInt16LittleEndian(buf32.AsSpan(0, 2)));
        Assert.Equal((byte)ScsiDataDirection.None, buf32[8]);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(buf32.AsSpan(12, 4)));
        Assert.Equal(44, sense32);
        Assert.Equal(80, data32);
        Assert.Equal(80u, BinaryPrimitives.ReadUInt32LittleEndian(buf32.AsSpan(20, 4)));
        Assert.Equal(44u, BinaryPrimitives.ReadUInt32LittleEndian(buf32.AsSpan(24, 4)));
        Assert.Equal(unlockCdb, buf32.AsSpan(28, 10).ToArray());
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

    [Fact]
    public async Task DftpClient_UnlockAsync_ContinuesWhenDeviceReturnsScsiCheckCondition()
    {
        var scsiWithCheckCondition = new FakeScsiTransport(
            DeviceFamilyExtensions.LeapFrogVendorId,
            DeviceFamilyExtensions.LeapStart2020ProductId,
            onUnlock: () => throw new ScsiCommandFailedException(0xC2, 0x02, "Check Condition"));

        await using var okTransport = new LeapStartDeviceTransport(transportFactory: _ => scsiWithCheckCondition);
        var device = await okTransport.ConnectAsync();

        Assert.True(okTransport.IsConnected);
        Assert.Equal("SN-2020-TEST", device.Id);

        var scsiWithTransportError = new FakeScsiTransport(
            DeviceFamilyExtensions.LeapFrogVendorId,
            DeviceFamilyExtensions.LeapStart2020ProductId,
            onUnlock: () => throw new IOException("Access Denied"));

        await using var failingTransport = new LeapStartDeviceTransport(transportFactory: _ => scsiWithTransportError);
        await Assert.ThrowsAsync<IOException>(() => failingTransport.ConnectAsync());
        Assert.False(failingTransport.IsConnected);
    }

    [Fact]
    public void DftpResponse_Parse_HandlesMultilineVersionAndGetsResponses()
    {
        var infoResp = DftpResponse.Parse("Version=4\n200 OK\n\0");
        Assert.True(infoResp.IsOk);
        Assert.Equal(200, infoResp.StatusCode);
        Assert.Null(infoResp.PayloadSize);
        Assert.Equal("Version=4", infoResp.Body);
        Assert.Equal("200 OK", infoResp.StatusLine);

        var serialResp = DftpResponse.Parse("SERIAL=\"76134100020158312D75\"\r\n200 OK\r\n");
        Assert.True(serialResp.IsOk);
        Assert.Equal("SERIAL=\"76134100020158312D75\"", serialResp.Body);

        var batteryResp = DftpResponse.Parse("BATTERYLEVEL=2392\n200 OK\n");
        Assert.True(batteryResp.IsOk);
        Assert.Equal("BATTERYLEVEL=2392", batteryResp.Body);

        var numericBodyResp = DftpResponse.Parse("212377600\n200 OK\n");
        Assert.True(numericBodyResp.IsOk);
        Assert.Equal(200, numericBodyResp.StatusCode);
        Assert.Equal("212377600", numericBodyResp.Body);

        var singleSized = DftpResponse.Parse("200 OK:128\n");
        Assert.True(singleSized.IsOk);
        Assert.Equal(128L, singleSized.PayloadSize);
        Assert.Equal(string.Empty, singleSized.Body);

        var eof = DftpResponse.Parse("101 EOF:42\n");
        Assert.True(eof.IsEof);
        Assert.Equal(42L, eof.PayloadSize);

        var busy = DftpResponse.Parse("102 BUSY\n");
        Assert.True(busy.IsBusy);
        Assert.Null(busy.PayloadSize);

        var error = DftpResponse.Parse("550 Not Found\n");
        Assert.True(error.IsError);
        Assert.Equal(550, error.StatusCode);
    }

    [Fact]
    public void DftpClient_DecodeLeapFrogLocale_DecodesKnownHexLocales()
    {
        Assert.Equal("en_US", DftpClient.DecodeLeapFrogLocale("0x00300401"));
        Assert.Equal("en_GB", DftpClient.DecodeLeapFrogLocale("0x00300404"));
        Assert.Equal("en_CA", DftpClient.DecodeLeapFrogLocale("0x00300402"));
        Assert.Equal("fr_FR", DftpClient.DecodeLeapFrogLocale("0x00300c06"));
        Assert.Equal("fr_CA", DftpClient.DecodeLeapFrogLocale("0x00300C02"));
        Assert.Equal("es_MX", DftpClient.DecodeLeapFrogLocale("0x00300803"));
        Assert.Equal("es_ES", DftpClient.DecodeLeapFrogLocale("0x00300805"));
        Assert.Equal("de_DE", DftpClient.DecodeLeapFrogLocale("0x00301007"));
        Assert.Equal("en_GB", DftpClient.DecodeLeapFrogLocale("en-gb"));
        Assert.Null(DftpClient.DecodeLeapFrogLocale(null));
        Assert.Null(DftpClient.DecodeLeapFrogLocale("   "));
    }

    [Fact]
    public async Task DftpClient_Version4Protocol_QueriesGetsForSerialSpaceLocaleBatteryAndListsBooks()
    {
        var manifestBytes = Encoding.UTF8.GetBytes("0042001B\n0042001D\n00000000\nFFFFFFFF\n");
        var scsi = new FakeScsiTransport(
            DeviceFamilyExtensions.LeapFrogVendorId,
            DeviceFamilyExtensions.LeapStart2020ProductId,
            onCommand: cmd => cmd switch
            {
                "INFO" => ("Version=4\n200 OK\n", null),
                "GETS SERIAL" => ("SERIAL=\"76134100020158312D75\"\n200 OK\n", null),
                "GETS TOTALSPACE" => ("TOTALSPACE=212377600\n200 OK\n", null),
                "GETS FREESPACE" => ("FREESPACE=156233728\n200 OK\n", null),
                "GETS MFG_LOCALE" => ("MFG_LOCALE=0x00300404\n200 OK\n", null),
                "GETS BATTERYLEVEL" => ("BATTERYLEVEL=2392\n200 OK\n", null),
                "GETS BATTERYSTATUS" => ("BATTERYSTATUS=GOOD\n200 OK\n", null),
                "RETR \\BookManifest" => ($"200 OK:{manifestBytes.Length}\n", manifestBytes),
                "RETR \\AppManifest" => ("550 Not Found\n", null),
                "LIST \\books" => ("\\books\\0042001A\n\\books\\0042005B\n00460001\n200 OK\n", null),
                _ => null
            });

        await using var transport = new LeapStartDeviceTransport(transportFactory: _ => scsi);
        var device = await transport.ConnectAsync();

        Assert.Equal("76134100020158312D75", device.Id);
        Assert.Equal(DeviceFamily.Delo, device.Family);
        Assert.Equal("4", device.FirmwareVersion);
        Assert.Equal("en_GB", device.Locale);
        Assert.Equal(212377600L, device.MemoryTotalBytes);
        Assert.Equal(156233728L, device.MemoryFreeBytes);
        Assert.Equal(2392, device.BatteryMillivolts);
        Assert.Equal("GOOD", device.BatteryStatus);
        Assert.Equal(67, device.BatteryPercent);
        Assert.False(device.IsBatteryLow);

        var installed = await transport.GetInstalledPackageIdsAsync();
        Assert.Equal(
            [
                "DELO-0x0042001A-000000",
                "DELO-0x0042001B-000000",
                "DELO-0x0042001D-000000",
                "DELO-0x0042005B-000000",
                "DELO-0x00460001-000000"
            ],
            installed);

        // Explicit prefix entries must keep their original family without being duplicated under defaultFamily.
        var mixed = DftpClient.ParsePackageIdsFromManifest("HOLO-0x0042001B-000000\n00460001", DeviceFamily.Delo);
        Assert.Equal(["HOLO-0x0042001B-000000", "DELO-0x00460001-000000"], mixed);
    }

    [Fact]
    public void ConnectedDevice_LowBatteryThresholds_MatchOfficialLeapStartRules()
    {
        var deloCutoff = new ConnectedDevice
        {
            Id = "D1",
            ModelName = "LeapStart 2020",
            Family = DeviceFamily.Delo,
            BatteryMillivolts = 2150
        };
        Assert.Equal(2150, deloCutoff.LowBatteryThresholdMillivolts);
        Assert.Equal(2510, deloCutoff.FullBatteryLevelMillivolts);
        Assert.True(deloCutoff.IsBatteryLow);
        Assert.Equal(0, deloCutoff.BatteryPercent);

        var deloHealthy = deloCutoff with { BatteryMillivolts = 2392 };
        Assert.False(deloHealthy.IsBatteryLow);
        Assert.Equal(67, deloHealthy.BatteryPercent);

        var holoLow = new ConnectedDevice
        {
            Id = "H1",
            ModelName = "LeapStart 3D",
            Family = DeviceFamily.Holo,
            BatteryMillivolts = 2149
        };
        Assert.Equal(2150, holoLow.LowBatteryThresholdMillivolts);
        Assert.True(holoLow.IsBatteryLow);

        var hlo2Cutoff = new ConnectedDevice
        {
            Id = "H2",
            ModelName = "LeapStart 3D 2019",
            Family = DeviceFamily.Hlo2,
            BatteryMillivolts = 3020
        };
        Assert.Equal(3020, hlo2Cutoff.LowBatteryThresholdMillivolts);
        Assert.Equal(3360, hlo2Cutoff.FullBatteryLevelMillivolts);
        Assert.True(hlo2Cutoff.IsBatteryLow);

        var hlo2Ok = hlo2Cutoff with { BatteryMillivolts = 3021 };
        Assert.False(hlo2Ok.IsBatteryLow);

        var hlo2Full = hlo2Cutoff with { BatteryMillivolts = 3360 };
        Assert.Equal(100, hlo2Full.BatteryPercent);

        var unknown = hlo2Cutoff with { BatteryMillivolts = null };
        Assert.False(unknown.IsBatteryLow);
        Assert.Null(unknown.BatteryPercent);
    }

    [Fact]
    public async Task DftpClient_UnlockAsync_HandlesNonThrowingScsiCheckConditionResult()
    {
        var logs = new List<string>();
        var scsi = new FakeScsiTransport(
            DeviceFamilyExtensions.LeapFrogVendorId,
            DeviceFamilyExtensions.LeapStart2020ProductId,
            onExecuteWithStatus: opcode => opcode == 0xC2
                ? new ScsiCommandResult(
                    0,
                    0x02,
                    0x00,
                    0x00,
                    0x00,
                    "SCSI command 0xC2 returned non-zero status 0x02 (SenseKey=0x00, ASC=0x00, ASCQ=0x00).")
                : null);

        await using var transport = new LeapStartDeviceTransport(
            transportFactory: _ => scsi,
            log: logs.Add);
        var device = await transport.ConnectAsync();

        Assert.True(transport.IsConnected);
        Assert.Equal("SN-2020-TEST", device.Id);
        Assert.Contains(logs, l => l.Contains("Unlock (0xC2) returned status 0x02", StringComparison.Ordinal));
    }

    private sealed class FakeScsiTransport(
        ushort vid,
        ushort pid,
        Action? onUnlock = null,
        Func<string, (string ControlResponse, byte[]? DataIn)?>? onCommand = null,
        Func<byte, ScsiCommandResult?>? onExecuteWithStatus = null) : IScsiTransport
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

        public async Task<ScsiCommandResult> ExecuteCdbWithStatusAsync(
            ReadOnlyMemory<byte> cdb,
            Memory<byte> dataBuffer,
            ScsiDataDirection direction,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            if (cdb.Length > 0 && onExecuteWithStatus?.Invoke(cdb.Span[0]) is { } customStatus)
            {
                if (cdb.Span[0] == 0xC2)
                    Unlocked = true;
                return customStatus;
            }

            try
            {
                var transferred = await ExecuteCdbAsync(cdb, dataBuffer, direction, timeout, cancellationToken)
                    .ConfigureAwait(false);
                return new ScsiCommandResult(transferred, 0);
            }
            catch (ScsiCommandFailedException ex)
            {
                return new ScsiCommandResult(0, ex.StatusCode, FailureDetail: ex.Message);
            }
        }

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
                    onUnlock?.Invoke();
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
            if (onCommand?.Invoke(cmd) is { } custom)
            {
                if (custom.DataIn is not null)
                {
                    _nextDataIn = custom.DataIn;
                    _dataInOffset = 0;
                }
                _controlResponses.Enqueue(custom.ControlResponse);
                return;
            }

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
