using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Core.Services;

/// <summary>
/// Manages pending book removals and installations for a connected LeapStart device
/// and live-computes <see cref="StorageProjection"/> as selections change.
/// </summary>
public sealed class BatchSyncQueue
{
    private readonly Dictionary<string, QueuedOperation> _removals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, QueuedOperation> _installs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _installedPackageIds = new(StringComparer.OrdinalIgnoreCase);

    private ConnectedDevice? _device;
    private readonly long _safetyMarginBytes;

    public BatchSyncQueue(long safetyMarginBytes = StorageProjection.DefaultSafetyMarginBytes)
    {
        if (safetyMarginBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(safetyMarginBytes), "Safety margin cannot be negative.");
        _safetyMarginBytes = safetyMarginBytes;
    }

    public event EventHandler? QueueChanged;

    public ConnectedDevice? Device => _device;
    public IReadOnlySet<string> InstalledPackageIds => _installedPackageIds;

    public IReadOnlyList<QueuedOperation> Removals =>
        _removals.Values.OrderBy(op => op.Package.Title, StringComparer.OrdinalIgnoreCase).ToList();

    public IReadOnlyList<QueuedOperation> Installs =>
        _installs.Values.OrderBy(op => op.Package.Title, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// All queued operations in execution order: removals first (to reclaim space), then installs.
    /// </summary>
    public IReadOnlyList<QueuedOperation> OrderedOperations => [.. Removals, .. Installs];

    public int TotalQueuedCount => _removals.Count + _installs.Count;

    public StorageProjection Projection => _device is null
        ? new StorageProjection { SafetyMarginBytes = _safetyMarginBytes }
        : StorageProjection.Calculate(_device, OrderedOperations, _safetyMarginBytes);

    /// <summary>
    /// True when a device is attached, at least one operation is queued, and projected free space
    /// stays at or above the safety margin.
    /// </summary>
    public bool CanApply => _device is not null && TotalQueuedCount > 0 && !Projection.IsOverCapacity;

    /// <summary>
    /// Binds the queue to a connected device and its current installed package IDs, clearing any stale selections.
    /// </summary>
    public void ResetForDevice(ConnectedDevice? device, IEnumerable<string>? installedPackageIds = null)
    {
        _device = device;
        _removals.Clear();
        _installs.Clear();
        _installedPackageIds.Clear();

        if (installedPackageIds is not null)
        {
            foreach (var id in installedPackageIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                    _installedPackageIds.Add(id);
            }
        }

        OnQueueChanged();
    }

    public bool IsQueuedForRemoval(string packageId) => _removals.ContainsKey(packageId);

    public bool IsQueuedForInstall(string packageId) => _installs.ContainsKey(packageId);

    /// <summary>
    /// Marks or unmarks an installed book for removal.
    /// </summary>
    public bool SetMarkedForRemoval(BookPackage package, bool marked)
    {
        ArgumentNullException.ThrowIfNull(package);

        if (!marked)
        {
            if (_removals.Remove(package.Id))
            {
                OnQueueChanged();
                return true;
            }
            return false;
        }

        if (_device is null)
            throw new InvalidOperationException("Cannot queue a removal when no device is connected.");

        if (!_installedPackageIds.Contains(package.Id))
            throw new InvalidOperationException($"Package '{package.Id}' is not currently installed on the connected device.");

        _installs.Remove(package.Id);
        _removals[package.Id] = QueuedOperation.Remove(package);
        OnQueueChanged();
        return true;
    }

    /// <summary>
    /// Marks or unmarks a local library book for installation on the connected device.
    /// </summary>
    public bool SetMarkedForInstall(BookPackage package, bool marked)
    {
        ArgumentNullException.ThrowIfNull(package);

        if (!marked)
        {
            if (_installs.Remove(package.Id))
            {
                OnQueueChanged();
                return true;
            }
            return false;
        }

        if (_device is null)
            throw new InvalidOperationException("Cannot queue an installation when no device is connected.");

        if (package.Family != _device.Family)
        {
            throw new InvalidOperationException(
                $"Package '{package.Id}' ({package.Family}) is not compatible with connected device family '{_device.Family}'.");
        }

        if (_installedPackageIds.Contains(package.Id))
            throw new InvalidOperationException($"Package '{package.Id}' is already installed on the connected device.");

        if (!package.HasLocalPackage)
            throw new InvalidOperationException($"Package '{package.Id}' has no local .lf2/.lf3 file downloaded.");

        _removals.Remove(package.Id);
        _installs[package.Id] = QueuedOperation.Install(package);
        OnQueueChanged();
        return true;
    }

    public void ClearQueue()
    {
        if (TotalQueuedCount == 0)
            return;

        _removals.Clear();
        _installs.Clear();
        OnQueueChanged();
    }

    private void OnQueueChanged() => QueueChanged?.Invoke(this, EventArgs.Empty);
}
