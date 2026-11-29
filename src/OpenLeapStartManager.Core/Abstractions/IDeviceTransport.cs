using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Core.Abstractions;

/// <summary>
/// Progress update emitted while installing or removing a book package on a device.
/// </summary>
public sealed record DeviceTransferProgress(
    string PackageId,
    long BytesTransferred,
    long TotalBytes,
    string Stage);

/// <summary>
/// Cross-platform USB / SCSI / DFTP transport abstraction for LeapStart devices.
/// </summary>
public interface IDeviceTransport : IAsyncDisposable
{
    bool IsConnected { get; }

    Task<IReadOnlyList<ConnectedDevice>> DiscoverDevicesAsync(CancellationToken cancellationToken = default);

    Task<ConnectedDevice> ConnectAsync(string? deviceId = null, CancellationToken cancellationToken = default);

    Task DisconnectAsync(CancellationToken cancellationToken = default);

    Task<ConnectedDevice> GetDeviceInfoAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetInstalledPackageIdsAsync(CancellationToken cancellationToken = default);

    Task RemovePackageAsync(string packageId, CancellationToken cancellationToken = default);

    Task InstallPackageAsync(
        BookPackage package,
        IProgress<DeviceTransferProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task KeepAliveAsync(CancellationToken cancellationToken = default);
}
