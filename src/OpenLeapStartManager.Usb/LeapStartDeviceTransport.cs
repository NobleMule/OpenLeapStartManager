using OpenLeapStartManager.Core.Abstractions;
using OpenLeapStartManager.Core.Models;
using OpenLeapStartManager.Usb.Dftp;
using OpenLeapStartManager.Usb.Scsi;

namespace OpenLeapStartManager.Usb;

/// <summary>
/// High-level <see cref="IDeviceTransport"/> managing USB discovery, DFTP session lifecycle,
/// automatic 15-second NOOP keep-alive, and resilient disconnect/reconnect handling.
/// </summary>
public sealed class LeapStartDeviceTransport : IDeviceTransport
{
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    private readonly Func<string?, IScsiTransport> _transportFactory;
    private readonly Func<IReadOnlyList<UsbDeviceDescriptorInfo>> _discoverer;
    private readonly Action<string>? _log;
    private readonly byte[]? _aesKey;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);

    private IScsiTransport? _scsi;
    private DftpClient? _dftp;
    private CancellationTokenSource? _keepAliveCts;
    private Task? _keepAliveTask;

    public bool IsConnected => _scsi is { IsOpen: true } && _dftp is not null;

    public LeapStartDeviceTransport(
        Func<string?, IScsiTransport>? transportFactory = null,
        Func<IReadOnlyList<UsbDeviceDescriptorInfo>>? discoverer = null,
        Action<string>? log = null,
        byte[]? aesKey = null)
    {
        _log = log;
        _aesKey = aesKey;
        _transportFactory = transportFactory ?? OpenDefaultTransport;
        _discoverer = discoverer ?? DiscoverDefaultDevices;
    }

    private IScsiTransport OpenDefaultTransport(string? deviceId)
    {
        Exception? libUsbError = null;
        try
        {
            return LibUsbBulkOnlyScsiTransport.Open(deviceId);
        }
        catch (Exception ex)
        {
            libUsbError = ex;
            _log?.Invoke($"USB: LibUsb direct BOT unavailable ({ex.Message})");
        }

        if (OperatingSystem.IsWindows())
        {
            _log?.Invoke("USB: Falling back to Windows IOCTL_SCSI_PASS_THROUGH...");
            return WindowsScsiPassThroughTransport.Open(deviceId, _log);
        }

        throw libUsbError;
    }

    private IReadOnlyList<UsbDeviceDescriptorInfo> DiscoverDefaultDevices()
    {
        var results = new List<UsbDeviceDescriptorInfo>();
        try
        {
            results.AddRange(LibUsbBulkOnlyScsiTransport.DiscoverLeapStartDevices());
        }
        catch (Exception ex)
        {
            _log?.Invoke($"USB: LibUsb discovery warning ({ex.Message})");
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                foreach (var winDrive in WindowsScsiPassThroughTransport.DiscoverLeapStartDrives())
                {
                    if (!results.Any(r =>
                        !string.IsNullOrWhiteSpace(winDrive.SerialNumber) &&
                        string.Equals(r.SerialNumber, winDrive.SerialNumber, StringComparison.OrdinalIgnoreCase)))
                    {
                        results.Add(winDrive);
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"USB: Windows SCSI drive scan warning ({ex.Message})");
            }
        }

        return results;
    }

    public Task<IReadOnlyList<ConnectedDevice>> DiscoverDevicesAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<ConnectedDevice>>(() =>
        {
            var usbDevices = _discoverer();
            return usbDevices
                .Select(d => new ConnectedDevice
                {
                    Id = string.IsNullOrWhiteSpace(d.SerialNumber) ? d.DevicePath : d.SerialNumber,
                    ModelName = d.ProductName,
                    Family = d.Family,
                    UsbVendorId = d.VendorId,
                    UsbProductId = d.ProductId
                })
                .ToList();
        }, cancellationToken);
    }

    public async Task<ConnectedDevice> ConnectAsync(string? deviceId = null, CancellationToken cancellationToken = default)
    {
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DisconnectCoreAsync().ConfigureAwait(false);

            _log?.Invoke($"USB: Opening LeapStart device ({deviceId ?? "first available"})...");
            _scsi = await Task.Run(() => _transportFactory(deviceId), cancellationToken).ConfigureAwait(false);
            _dftp = new DftpClient(_scsi, _log, _aesKey);

            await _dftp.UnlockAsync(cancellationToken).ConfigureAwait(false);
            var info = await _dftp.GetDeviceInfoAsync(cancellationToken).ConfigureAwait(false);

            StartKeepAliveLoop();
            _log?.Invoke($"USB: Connected to {info.ModelName} ({info.Id}, {info.Family}, Free={info.MemoryFreeBytes:N0} B)");
            return info;
        }
        catch
        {
            await DisconnectCoreAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DisconnectCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task<ConnectedDevice> GetDeviceInfoAsync(CancellationToken cancellationToken = default)
    {
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RequireDftp().GetDeviceInfoAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> GetInstalledPackageIdsAsync(CancellationToken cancellationToken = default)
    {
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RequireDftp().GetInstalledPackageIdsAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task RemovePackageAsync(string packageId, CancellationToken cancellationToken = default)
    {
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RequireDftp().RemovePackageAsync(packageId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task InstallPackageAsync(
        BookPackage package,
        IProgress<DeviceTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RequireDftp().InstallPackageAsync(package, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task KeepAliveAsync(CancellationToken cancellationToken = default)
    {
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_dftp is not null)
                await _dftp.NoopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private void StartKeepAliveLoop()
    {
        _keepAliveCts = new CancellationTokenSource();
        var ct = _keepAliveCts.Token;

        _keepAliveTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(KeepAliveInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    if (!await _sessionGate.WaitAsync(0, ct).ConfigureAwait(false))
                        continue; // Busy with active transfer; no need to send NOOP.

                    try
                    {
                        if (_dftp is not null)
                            await _dftp.NoopAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _log?.Invoke($"USB: Keep-alive NOOP warning: {ex.Message}");
                    }
                    finally
                    {
                        _sessionGate.Release();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
        }, ct);
    }

    private async Task DisconnectCoreAsync()
    {
        if (_keepAliveCts is not null)
        {
            await _keepAliveCts.CancelAsync().ConfigureAwait(false);
            if (_keepAliveTask is not null)
            {
                try { await _keepAliveTask.ConfigureAwait(false); } catch { }
            }
            _keepAliveCts.Dispose();
            _keepAliveCts = null;
            _keepAliveTask = null;
        }

        if (_dftp is not null)
        {
            try { await _dftp.LockAsync().ConfigureAwait(false); } catch { }
            _dftp = null;
        }

        if (_scsi is not null)
        {
            await _scsi.DisposeAsync().ConfigureAwait(false);
            _scsi = null;
        }
    }

    private DftpClient RequireDftp() =>
        _dftp ?? throw new InvalidOperationException("No LeapStart device is currently connected.");

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _sessionGate.Dispose();
    }
}
