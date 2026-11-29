using System.Text;
using System.Text.RegularExpressions;
using OpenLeapStartManager.Core.Abstractions;
using OpenLeapStartManager.Core.Models;
using OpenLeapStartManager.Usb.Crypto;
using OpenLeapStartManager.Usb.Scsi;

namespace OpenLeapStartManager.Usb.Dftp;

/// <summary>
/// Parsed response line from the LeapStart DFTP control channel (LBA 0x20).
/// </summary>
public sealed record DftpResponse(int StatusCode, string RawMessage, long? PayloadSize)
{
    public bool IsOk => StatusCode == 200;
    public bool IsEof => StatusCode == 101;
    public bool IsBusy => StatusCode == 102;
    public bool IsContinue => StatusCode == 103;
    public bool IsError => StatusCode >= 400;

    public static DftpResponse Parse(string raw)
    {
        var trimmed = raw.Trim('\0', '\r', '\n', ' ');
        if (trimmed.Length < 3 || !int.TryParse(trimmed[..3], out var code))
            return new DftpResponse(0, trimmed, null);

        long? size = null;
        var colonIndex = trimmed.IndexOf(':');
        if (colonIndex >= 0 && long.TryParse(trimmed[(colonIndex + 1)..].Trim(), out var parsedSize))
        {
            size = parsedSize;
        }

        return new DftpResponse(code, trimmed, size);
    }
}

/// <summary>
/// Implements LeapFrog's MSC-DFTP protocol over SCSI READ(10)/WRITE(10) FUA on LBAs 0x20 (control) and 0x40 (data).
/// </summary>
public sealed partial class DftpClient
{
    private const int DefaultChunkBytes = 32 * 1024; // 64 sectors (32 KiB)
    private const int MaxScsiRetries = 10;
    private const int MaxControlPolls = 20;

    private readonly IScsiTransport _scsi;
    private readonly Action<string>? _log;
    private readonly byte[]? _aesKey;

    public DftpClient(IScsiTransport scsi, Action<string>? log = null, byte[]? aesKey = null)
    {
        _scsi = scsi ?? throw new ArgumentNullException(nameof(scsi));
        _log = log;
        _aesKey = aesKey;
    }

    public async Task UnlockAsync(CancellationToken cancellationToken = default)
    {
        _log?.Invoke("SCSI: Sending vendor Unlock (0xC2)");
        await _scsi.ExecuteCdbAsync(
            ScsiCdbBuilder.BuildVendorUnlock(),
            Memory<byte>.Empty,
            ScsiDataDirection.None,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task LockAsync(CancellationToken cancellationToken = default)
    {
        _log?.Invoke("SCSI: Sending vendor Lock (0xC1)");
        await _scsi.ExecuteCdbAsync(
            ScsiCdbBuilder.BuildVendorLock(),
            Memory<byte>.Empty,
            ScsiDataDirection.None,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task NoopAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendCommandAsync("NOOP", cancellationToken).ConfigureAwait(false);
        if (!resp.IsOk)
            throw new IOException($"DFTP NOOP failed: {resp.RawMessage}");
    }

    /// <summary>
    /// Queries device metadata via DFTP INFO and parses serial, model, firmware, locale, and storage totals.
    /// </summary>
    public async Task<ConnectedDevice> GetDeviceInfoAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendCommandAsync("INFO", cancellationToken).ConfigureAwait(false);
        if (!resp.IsOk)
            throw new IOException($"DFTP INFO failed: {resp.RawMessage}");

        var infoBytes = await ReadDataPayloadAsync(resp.PayloadSize, cancellationToken).ConfigureAwait(false);
        var infoText = Encoding.UTF8.GetString(infoBytes).TrimEnd('\0');
        return ParseDeviceInfo(infoText, _scsi.VendorId, _scsi.ProductId);
    }

    /// <summary>
    /// Retrieves a file from the device via DFTP RETR (e.g. "\BookManifest", "\AppManifest").
    /// </summary>
    public async Task<byte[]> RetrieveFileAsync(string remotePath, CancellationToken cancellationToken = default)
    {
        var resp = await SendCommandAsync($"RETR {remotePath}", cancellationToken).ConfigureAwait(false);
        if (!resp.IsOk)
            throw new IOException($"DFTP RETR '{remotePath}' failed: {resp.RawMessage}");

        return await ReadDataPayloadAsync(resp.PayloadSize, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads \BookManifest (and falls back to \AppManifest) to enumerate installed LeapStart package IDs.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetInstalledPackageIdsAsync(CancellationToken cancellationToken = default)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var manifestPath in new[] { @"\BookManifest", @"\AppManifest" })
        {
            try
            {
                var raw = await RetrieveFileAsync(manifestPath, cancellationToken).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(raw);
                foreach (var id in ParsePackageIdsFromManifest(text))
                    ids.Add(id);
            }
            catch (IOException ex)
            {
                _log?.Invoke($"DFTP: Manifest '{manifestPath}' unavailable ({ex.Message})");
            }
        }

        return ids.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Removes an installed package from the device via DFTP RMD.
    /// </summary>
    public async Task RemovePackageAsync(string packageId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        var resp = await SendCommandAsync($"RMD {packageId}", cancellationToken).ConfigureAwait(false);
        if (!resp.IsOk)
            throw new IOException($"DFTP RMD '{packageId}' failed: {resp.RawMessage}");
    }

    /// <summary>
    /// Installs a local .lf2/.lf3 book package onto the device via DFTP IPKG, decrypting .lf3 on the fly
    /// and streaming 512-byte-aligned chunks over LBA 0x40.
    /// </summary>
    public async Task InstallPackageAsync(
        BookPackage package,
        IProgress<DeviceTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (string.IsNullOrWhiteSpace(package.LocalFilePath) || !File.Exists(package.LocalFilePath))
            throw new FileNotFoundException($"Local package file not found for '{package.Id}'.", package.LocalFilePath);

        var fileLength = new FileInfo(package.LocalFilePath).Length;
        var expectedPayloadSize = package.LocalFilePath.EndsWith(".lf3", StringComparison.OrdinalIgnoreCase)
            ? Math.Max(0L, fileLength - 16L)
            : fileLength;

        progress?.Report(new DeviceTransferProgress(package.Id, 0, expectedPayloadSize, "Preparing"));

        var startResp = await SendCommandAsync($"IPKG {package.Id}", cancellationToken).ConfigureAwait(false);
        if (!startResp.IsOk && !startResp.IsContinue)
            throw new IOException($"DFTP IPKG '{package.Id}' rejected: {startResp.RawMessage}");

        await using var bz2Stream = LfPackageReader.OpenDecryptedBZip2Stream(package.LocalFilePath, _aesKey);
        var buffer = new byte[DefaultChunkBytes];
        long totalSent = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var filled = 0;
            while (filled < buffer.Length)
            {
                var n = await bz2Stream.ReadAsync(buffer.AsMemory(filled), cancellationToken).ConfigureAwait(false);
                if (n == 0)
                    break;
                filled += n;
            }

            if (filled == 0)
                break;

            await WriteSectorsWithRetryAsync(
                ScsiCdbBuilder.DataChannelLba,
                buffer.AsMemory(0, filled),
                cancellationToken).ConfigureAwait(false);

            totalSent += filled;
            progress?.Report(new DeviceTransferProgress(package.Id, totalSent, expectedPayloadSize, "Streaming"));
        }

        // Wait for final 200 OK completion response on control channel
        var finalResp = await ReadControlResponseAsync(cancellationToken).ConfigureAwait(false);
        if (!finalResp.IsOk)
            throw new IOException($"DFTP IPKG '{package.Id}' did not complete cleanly: {finalResp.RawMessage}");

        progress?.Report(new DeviceTransferProgress(package.Id, totalSent, totalSent, "Complete"));
    }

    public async Task<DftpResponse> SendCommandAsync(string command, CancellationToken cancellationToken = default)
    {
        _log?.Invoke($"DFTP >> {command}");
        var payload = Encoding.ASCII.GetBytes(command.EndsWith('\n') ? command : command + "\n");
        await WriteSectorsWithRetryAsync(ScsiCdbBuilder.ControlChannelLba, payload, cancellationToken).ConfigureAwait(false);
        var response = await ReadControlResponseAsync(cancellationToken).ConfigureAwait(false);
        _log?.Invoke($"DFTP << {response.RawMessage}");
        return response;
    }

    private async Task<DftpResponse> ReadControlResponseAsync(CancellationToken cancellationToken)
    {
        var sector = new byte[ScsiCdbBuilder.SectorSize];

        for (var attempt = 0; attempt < MaxControlPolls; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ReadSectorsWithRetryAsync(ScsiCdbBuilder.ControlChannelLba, sector, cancellationToken).ConfigureAwait(false);

            var text = Encoding.ASCII.GetString(sector).TrimEnd('\0');
            if (!string.IsNullOrWhiteSpace(text))
            {
                var parsed = DftpResponse.Parse(text);
                if (!parsed.IsBusy)
                    return parsed;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("Timed out waiting for DFTP control response on LBA 0x20.");
    }

    private async Task<byte[]> ReadDataPayloadAsync(long? expectedSize, CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        var chunk = new byte[DefaultChunkBytes];

        if (expectedSize.HasValue && expectedSize.Value > 0)
        {
            var remaining = expectedSize.Value;
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(chunk.Length, ScsiCdbBuilder.AlignToSectorSize((int)Math.Min(remaining, chunk.Length)));
                await ReadSectorsWithRetryAsync(ScsiCdbBuilder.DataChannelLba, chunk.AsMemory(0, toRead), cancellationToken)
                    .ConfigureAwait(false);

                var validBytes = (int)Math.Min(remaining, toRead);
                ms.Write(chunk, 0, validBytes);
                remaining -= validBytes;
            }
            return ms.ToArray();
        }

        // Unknown size: read single sectors until control reports 101 EOF or sector is empty
        var sector = new byte[ScsiCdbBuilder.SectorSize];
        while (true)
        {
            await ReadSectorsWithRetryAsync(ScsiCdbBuilder.DataChannelLba, sector, cancellationToken).ConfigureAwait(false);
            var nonZeroLen = Array.FindLastIndex(sector, b => b != 0) + 1;
            if (nonZeroLen == 0)
                break;

            ms.Write(sector, 0, nonZeroLen);
            if (nonZeroLen < sector.Length)
                break;
        }

        return ms.ToArray();
    }

    private async Task ReadSectorsWithRetryAsync(uint lba, Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (destination.Length == 0 || destination.Length % ScsiCdbBuilder.SectorSize != 0)
            throw new ArgumentException("Read buffer must be a non-zero multiple of 512 bytes.", nameof(destination));

        var sectors = (ushort)(destination.Length / ScsiCdbBuilder.SectorSize);
        var cdb = ScsiCdbBuilder.BuildRead10(lba, sectors);

        Exception? lastError = null;
        for (var attempt = 1; attempt <= MaxScsiRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await _scsi.ExecuteCdbAsync(cdb, destination, ScsiDataDirection.In, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < MaxScsiRetries)
            {
                lastError = ex;
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new IOException($"SCSI READ(10) LBA 0x{lba:X} failed after {MaxScsiRetries} retries.", lastError);
    }

    private async Task WriteSectorsWithRetryAsync(uint lba, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var alignedLen = ScsiCdbBuilder.AlignToSectorSize(payload.Length);
        var alignedBuffer = new byte[alignedLen];
        payload.Span.CopyTo(alignedBuffer);

        var sectors = (ushort)(alignedLen / ScsiCdbBuilder.SectorSize);
        var cdb = ScsiCdbBuilder.BuildWrite10Fua(lba, sectors);

        Exception? lastError = null;
        for (var attempt = 1; attempt <= MaxScsiRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await _scsi.ExecuteCdbAsync(cdb, alignedBuffer, ScsiDataDirection.Out, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < MaxScsiRetries)
            {
                lastError = ex;
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new IOException($"SCSI WRITE(10) LBA 0x{lba:X} failed after {MaxScsiRetries} retries.", lastError);
    }

    public static ConnectedDevice ParseDeviceInfo(string infoText, ushort vendorId, ushort productId)
    {
        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in infoText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = rawLine.IndexOf('=');
            if (idx <= 0)
                idx = rawLine.IndexOf(':');
            if (idx <= 0)
                continue;

            var key = rawLine[..idx].Trim();
            var value = rawLine[(idx + 1)..].Trim();
            kv[key] = value;
        }

        string Get(params string[] keys)
        {
            foreach (var k in keys)
                if (kv.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v))
                    return v;
            return string.Empty;
        }

        long GetLong(params string[] keys) =>
            long.TryParse(Get(keys), out var val) ? Math.Max(0L, val) : 0L;

        if (!DeviceFamilyExtensions.TryFromUsbProductId(productId, out var family))
        {
            var modelHint = Get("Model", "ProductName", "DeviceName");
            family = modelHint.Contains("Holo", StringComparison.OrdinalIgnoreCase) ||
                     modelHint.Contains("3D", StringComparison.OrdinalIgnoreCase)
                ? DeviceFamily.Holo
                : DeviceFamily.Delo;
        }

        var id = Get("SerialNumber", "DeviceID", "Serial", "ID");
        if (string.IsNullOrWhiteSpace(id))
            id = $"LF-{productId:X4}";

        var model = Get("ProductName", "Model", "DeviceName");
        if (string.IsNullOrWhiteSpace(model))
            model = family.ToDisplayName();

        return new ConnectedDevice
        {
            Id = id,
            ModelName = model,
            Family = family,
            UsbVendorId = vendorId,
            UsbProductId = productId,
            FirmwareVersion = Get("FirmwareVersion", "Firmware", "Version"),
            Locale = string.IsNullOrWhiteSpace(Get("Locale", "Language")) ? "en_US" : Get("Locale", "Language"),
            MemoryTotalBytes = GetLong("MemoryTotal", "TotalMemory", "StorageTotal"),
            MemoryFreeBytes = GetLong("MemoryFree", "FreeMemory", "StorageFree")
        };
    }

    public static IReadOnlyList<string> ParsePackageIdsFromManifest(string manifestText)
    {
        if (string.IsNullOrWhiteSpace(manifestText))
            return [];

        var matches = PackageIdRegex().Matches(manifestText);
        return matches
            .Select(m => m.Value.ToUpperInvariant().Replace("-0X", "-0x", StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    [GeneratedRegex(@"\b(?:DELO|HOLO|HLO2|LSSB)-0x[0-9A-Fa-f]{8}-[0-9A-Fa-f]{6}\b", RegexOptions.IgnoreCase)]
    private static partial Regex PackageIdRegex();
}
