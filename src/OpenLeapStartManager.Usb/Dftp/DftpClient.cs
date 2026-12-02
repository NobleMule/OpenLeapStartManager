using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using OpenLeapStartManager.Core.Abstractions;
using OpenLeapStartManager.Core.Models;
using OpenLeapStartManager.Usb.Crypto;
using OpenLeapStartManager.Usb.Scsi;

namespace OpenLeapStartManager.Usb.Dftp;

/// <summary>
/// Parsed response from the LeapStart DFTP control channel (LBA 0x20),
/// supporting both single-line responses ("200 OK:128") and Version=4 multi-line responses ("Version=4\n200 OK").
/// </summary>
public sealed record DftpResponse(
    int StatusCode,
    string RawMessage,
    long? PayloadSize,
    string Body = "",
    string StatusLine = "")
{
    public bool IsOk => StatusCode == 200;
    public bool IsEof => StatusCode == 101;
    public bool IsBusy => StatusCode == 102;
    public bool IsContinue => StatusCode == 103;
    public bool IsError => StatusCode >= 400;

    public static DftpResponse Parse(string raw)
    {
        var trimmed = raw.Trim('\0', '\r', '\n', ' ');
        if (string.IsNullOrEmpty(trimmed))
            return new DftpResponse(0, string.Empty, null);

        var lines = trimmed.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        var statusLineIndex = -1;
        var code = 0;

        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var candidate = lines[i].Trim();
            if (TryParseStatusCodePrefix(candidate, out var parsedCode))
            {
                statusLineIndex = i;
                code = parsedCode;
                break;
            }
        }

        if (statusLineIndex < 0)
            return new DftpResponse(0, trimmed, null, trimmed, string.Empty);

        var statusLine = lines[statusLineIndex].Trim();
        var bodyLines = lines
            .Where((_, idx) => idx != statusLineIndex)
            .Select(l => l.TrimEnd())
            .Where(l => !string.IsNullOrWhiteSpace(l));
        var body = string.Join('\n', bodyLines);

        long? size = null;
        var colonIndex = statusLine.IndexOf(':');
        if (colonIndex >= 0 &&
            long.TryParse(statusLine[(colonIndex + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSize))
        {
            size = parsedSize;
        }

        return new DftpResponse(code, trimmed, size, body, statusLine);
    }

    private static bool TryParseStatusCodePrefix(string line, out int code)
    {
        code = 0;
        if (line.Length < 3 ||
            !char.IsAsciiDigit(line[0]) ||
            !char.IsAsciiDigit(line[1]) ||
            !char.IsAsciiDigit(line[2]))
        {
            return false;
        }

        // Require standalone 3-digit code or separator (' ', '\t', ':') so numeric body values are never treated as status lines.
        if (line.Length > 3 && line[3] != ' ' && line[3] != '\t' && line[3] != ':')
            return false;

        return int.TryParse(line[..3], NumberStyles.Integer, CultureInfo.InvariantCulture, out code);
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
        var result = await _scsi.ExecuteCdbWithStatusAsync(
            ScsiCdbBuilder.BuildVendorUnlock(),
            Memory<byte>.Empty,
            ScsiDataDirection.None,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            var detail = result.FailureDetail
                ?? $"SenseKey=0x{result.SenseKey:X2}, ASC=0x{result.Asc:X2}, ASCQ=0x{result.Ascq:X2}";
            _log?.Invoke($"SCSI: Unlock (0xC2) returned status 0x{result.ScsiStatus:X2} ({detail}); continuing to DFTP session.");
        }
    }

    public async Task LockAsync(CancellationToken cancellationToken = default)
    {
        _log?.Invoke("SCSI: Sending vendor Lock (0xC1)");
        var result = await _scsi.ExecuteCdbWithStatusAsync(
            ScsiCdbBuilder.BuildVendorLock(),
            Memory<byte>.Empty,
            ScsiDataDirection.None,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            var detail = result.FailureDetail
                ?? $"SenseKey=0x{result.SenseKey:X2}, ASC=0x{result.Asc:X2}, ASCQ=0x{result.Ascq:X2}";
            _log?.Invoke($"SCSI: Lock (0xC1) returned status 0x{result.ScsiStatus:X2} ({detail}).");
        }
    }

    public async Task NoopAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendCommandAsync("NOOP", cancellationToken).ConfigureAwait(false);
        if (!resp.IsOk)
            throw new IOException($"DFTP NOOP failed: {resp.RawMessage}");
    }

    /// <summary>
    /// Queries device metadata via DFTP INFO (and Version=4 GETS queries) and parses serial, model,
    /// firmware, locale, storage totals, and battery level/status.
    /// </summary>
    public async Task<ConnectedDevice> GetDeviceInfoAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendCommandAsync("INFO", cancellationToken).ConfigureAwait(false);
        if (!resp.IsOk)
            throw new IOException($"DFTP INFO failed: {resp.RawMessage}");

        string infoText;
        if (resp.PayloadSize.HasValue)
        {
            var infoBytes = await ReadDataPayloadAsync(resp.PayloadSize, cancellationToken).ConfigureAwait(false);
            infoText = Encoding.UTF8.GetString(infoBytes).TrimEnd('\0');
        }
        else if (!string.IsNullOrWhiteSpace(resp.Body))
        {
            infoText = resp.Body;
        }
        else
        {
            var infoBytes = await ReadDataPayloadAsync(null, cancellationToken).ConfigureAwait(false);
            infoText = Encoding.UTF8.GetString(infoBytes).TrimEnd('\0');
        }

        var parsed = ParseDeviceInfo(infoText, _scsi.VendorId, _scsi.ProductId);

        // Version=4 devices return only "Version=4" from INFO and expose device properties via GETS.
        var serial = await TryGetSettingAsync("SERIAL", cancellationToken).ConfigureAwait(false)
                     ?? await TryGetSettingAsync("MFG_SERIAL", cancellationToken).ConfigureAwait(false);

        long? totalSpace = long.TryParse(
            await TryGetSettingAsync("TOTALSPACE", cancellationToken).ConfigureAwait(false),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var parsedTotal) && parsedTotal >= 0
            ? parsedTotal
            : null;

        long? freeSpace = long.TryParse(
            await TryGetSettingAsync("FREESPACE", cancellationToken).ConfigureAwait(false),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var parsedFree) && parsedFree >= 0
            ? parsedFree
            : null;

        var rawLocale = await TryGetSettingAsync("MFG_LOCALE", cancellationToken).ConfigureAwait(false)
                        ?? await TryGetSettingAsync("LOCALE", cancellationToken).ConfigureAwait(false);
        var decodedLocale = DecodeLeapFrogLocale(rawLocale);

        int? batteryMv = int.TryParse(
            await TryGetSettingAsync("BATTERYLEVEL", cancellationToken).ConfigureAwait(false),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var parsedMv) && parsedMv >= 0
            ? parsedMv
            : null;

        var batteryStatus = await TryGetSettingAsync("BATTERYSTATUS", cancellationToken).ConfigureAwait(false);

        var device = parsed with
        {
            Id = !string.IsNullOrWhiteSpace(serial) ? serial : parsed.Id,
            Locale = !string.IsNullOrWhiteSpace(decodedLocale) ? decodedLocale : parsed.Locale,
            MemoryTotalBytes = totalSpace ?? parsed.MemoryTotalBytes,
            MemoryFreeBytes = freeSpace ?? parsed.MemoryFreeBytes,
            BatteryMillivolts = batteryMv,
            BatteryStatus = !string.IsNullOrWhiteSpace(batteryStatus) ? batteryStatus : null
        };

        var batterySummary = device.BatteryMillivolts is { } mv
            ? $"{mv} mV ({device.BatteryPercent}%{(device.IsBatteryLow ? ", LOW" : string.Empty)}{(string.IsNullOrWhiteSpace(device.BatteryStatus) ? string.Empty : $", {device.BatteryStatus}")})"
            : "n/a";
        _log?.Invoke(
            $"DFTP: Device ready — {device.ModelName} (SN={device.Id}, Locale={device.Locale}, " +
            $"Free={device.MemoryFreeBytes}/{device.MemoryTotalBytes} B, Battery={batterySummary})");

        return device;
    }

    /// <summary>
    /// Queries a single device setting via DFTP GETS (e.g. SERIAL, TOTALSPACE, FREESPACE, MFG_LOCALE, BATTERYLEVEL).
    /// Returns null cleanly if the command is unsupported or returns an empty/error response.
    /// </summary>
    public async Task<string?> TryGetSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        try
        {
            var resp = await SendCommandAsync($"GETS {key}", cancellationToken).ConfigureAwait(false);
            if (!resp.IsOk)
                return null;

            string bodyText;
            if (resp.PayloadSize is > 0)
            {
                var bytes = await ReadDataPayloadAsync(resp.PayloadSize, cancellationToken).ConfigureAwait(false);
                bodyText = Encoding.UTF8.GetString(bytes).TrimEnd('\0');
            }
            else
            {
                bodyText = resp.Body;
            }

            return ParseSettingValue(bodyText, key);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            _log?.Invoke($"DFTP: GETS {key} skipped ({ex.Message})");
            return null;
        }
    }

    /// <summary>
    /// Lists a remote directory via DFTP LIST (e.g. "\books"), returning null if unsupported or unavailable.
    /// </summary>
    public async Task<string?> TryListDirectoryAsync(string remotePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remotePath);
        try
        {
            var resp = await SendCommandAsync($"LIST {remotePath}", cancellationToken).ConfigureAwait(false);
            if (!resp.IsOk)
            {
                _log?.Invoke($"DFTP: LIST '{remotePath}' unavailable ({resp.RawMessage})");
                return null;
            }

            if (!resp.PayloadSize.HasValue && !string.IsNullOrWhiteSpace(resp.Body))
                return resp.Body;

            if (resp.PayloadSize == 0)
                return string.Empty;

            var bytes = await ReadDataPayloadAsync(resp.PayloadSize, cancellationToken).ConfigureAwait(false);
            return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            _log?.Invoke($"DFTP: LIST '{remotePath}' failed ({ex.Message})");
            return null;
        }
    }

    /// <summary>
    /// Retrieves a file from the device via DFTP RETR (e.g. "\BookManifest", "\AppManifest").
    /// </summary>
    public async Task<byte[]> RetrieveFileAsync(string remotePath, CancellationToken cancellationToken = default)
    {
        var resp = await SendCommandAsync($"RETR {remotePath}", cancellationToken).ConfigureAwait(false);
        if (!resp.IsOk)
            throw new IOException($"DFTP RETR '{remotePath}' failed: {resp.RawMessage}");

        if (!resp.PayloadSize.HasValue && !string.IsNullOrWhiteSpace(resp.Body))
            return Encoding.UTF8.GetBytes(resp.Body);

        if (resp.PayloadSize == 0)
            return [];

        return await ReadDataPayloadAsync(resp.PayloadSize, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads \BookManifest, \AppManifest, and LIST \books to enumerate installed LeapStart package IDs.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetInstalledPackageIdsAsync(CancellationToken cancellationToken = default)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var defaultFamily = DeviceFamilyExtensions.TryFromUsbProductId(_scsi.ProductId, out var family)
            ? family
            : DeviceFamily.Delo;

        foreach (var manifestPath in new[] { @"\BookManifest", @"\AppManifest" })
        {
            try
            {
                var raw = await RetrieveFileAsync(manifestPath, cancellationToken).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(raw);
                foreach (var id in ParsePackageIdsFromManifest(text, defaultFamily))
                    ids.Add(id);
            }
            catch (IOException ex)
            {
                _log?.Invoke($"DFTP: Manifest '{manifestPath}' unavailable ({ex.Message})");
            }
        }

        var booksListing = await TryListDirectoryAsync(@"\books", cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(booksListing))
        {
            foreach (var id in ParsePackageIdsFromManifest(booksListing, defaultFamily))
                ids.Add(id);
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

        var id = Get("SerialNumber", "DeviceID", "SERIAL", "MFG_SERIAL", "ID");
        if (string.IsNullOrWhiteSpace(id))
            id = $"LF-{productId:X4}";

        var model = Get("ProductName", "Model", "DeviceName");
        if (string.IsNullOrWhiteSpace(model))
            model = family.ToDisplayName();

        var rawLocale = Get("MFG_LOCALE", "Locale", "Language");
        var locale = DecodeLeapFrogLocale(rawLocale) ?? "en_US";

        return new ConnectedDevice
        {
            Id = id,
            ModelName = model,
            Family = family,
            UsbVendorId = vendorId,
            UsbProductId = productId,
            FirmwareVersion = Get("FirmwareVersion", "Firmware", "Version"),
            Locale = locale,
            MemoryTotalBytes = GetLong("MemoryTotal", "TotalMemory", "StorageTotal", "TOTALSPACE"),
            MemoryFreeBytes = GetLong("MemoryFree", "FreeMemory", "StorageFree", "FREESPACE")
        };
    }

    internal static string? ParseSettingValue(string body, string expectedKey)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        var lines = body.Split(["\r\n", "\n", "\r"], StringSplitOptions.RemoveEmptyEntries);
        string? fallbackCandidate = null;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
                continue;

            var eqIdx = line.IndexOf('=');
            var colonIdx = line.IndexOf(':');
            var sepIdx = eqIdx > 0 ? eqIdx : colonIdx;

            if (sepIdx > 0)
            {
                var k = line[..sepIdx].Trim();
                var value = line[(sepIdx + 1)..].Trim().Trim('"', '\'').Trim();
                if (string.IsNullOrEmpty(value))
                    continue;

                if (string.Equals(k, expectedKey, StringComparison.OrdinalIgnoreCase))
                    return value;

                fallbackCandidate ??= value;
            }
            else
            {
                var value = line.Trim('"', '\'').Trim();
                if (!string.IsNullOrEmpty(value))
                    fallbackCandidate ??= value;
            }
        }

        return fallbackCandidate;
    }

    /// <summary>
    /// Decodes LeapFrog MFG_LOCALE hex identifiers (e.g. "0x00300404" -> "en_GB") or normalizes existing locale codes.
    /// </summary>
    public static string? DecodeLeapFrogLocale(string? rawLocale)
    {
        if (string.IsNullOrWhiteSpace(rawLocale))
            return null;

        var trimmed = rawLocale.Trim().Trim('"', '\'').Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        if (trimmed.Length == 5 && (trimmed[2] == '_' || trimmed[2] == '-') &&
            char.IsAsciiLetter(trimmed[0]) && char.IsAsciiLetter(trimmed[1]) &&
            char.IsAsciiLetter(trimmed[3]) && char.IsAsciiLetter(trimmed[4]))
        {
            return $"{char.ToLowerInvariant(trimmed[0])}{char.ToLowerInvariant(trimmed[1])}_{char.ToUpperInvariant(trimmed[3])}{char.ToUpperInvariant(trimmed[4])}";
        }

        var hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? trimmed[2..]
            : trimmed;

        if (hex.Length is >= 3 and <= 8 && hex.All(Uri.IsHexDigit))
        {
            var code4 = hex.PadLeft(4, '0')[^4..].ToLowerInvariant();
            return code4 switch
            {
                "0401" => "en_US",
                "0402" => "en_CA",
                "0404" => "en_GB",
                "0c02" => "fr_CA",
                "0c06" => "fr_FR",
                "0803" => "es_MX",
                "0805" => "es_ES",
                "1007" => "de_DE",
                _ => trimmed
            };
        }

        return trimmed;
    }

    public static IReadOnlyList<string> ParsePackageIdsFromManifest(
        string manifestText,
        DeviceFamily defaultFamily = DeviceFamily.Delo)
    {
        if (string.IsNullOrWhiteSpace(manifestText))
            return [];

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUnique(string id)
        {
            if (seen.Add(id))
                ids.Add(id);
        }

        // Extract explicit full IDs first and scrub them so inner 8-hex segments are not re-emitted under defaultFamily.
        var remaining = PackageIdRegex().Replace(manifestText, match =>
        {
            var normalized = match.Value.ToUpperInvariant().Replace("-0X", "-0x", StringComparison.Ordinal);
            AddUnique(normalized);
            return " ";
        });

        var prefix = defaultFamily.ToPackagePrefix();
        foreach (Match match in BareHexPackageIdRegex().Matches(remaining))
        {
            var hex = match.Groups[1].Value.ToUpperInvariant();
            if (hex is "00000000" or "FFFFFFFF")
                continue;

            AddUnique($"{prefix}-0x{hex}-000000");
        }

        return ids;
    }

    [GeneratedRegex(@"\b(?:DELO|HOLO|HLO2|LSSB)-0x[0-9A-Fa-f]{8}-[0-9A-Fa-f]{6}\b", RegexOptions.IgnoreCase)]
    private static partial Regex PackageIdRegex();

    [GeneratedRegex(@"(?<![0-9A-Za-z])(?:0x)?([0-9A-Fa-f]{8})(?![0-9A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex BareHexPackageIdRegex();
}
