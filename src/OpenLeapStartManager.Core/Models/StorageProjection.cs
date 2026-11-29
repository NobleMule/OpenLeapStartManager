namespace OpenLeapStartManager.Core.Models;

/// <summary>
/// Immutable snapshot of current and projected device storage given a set of queued operations.
/// </summary>
public sealed record StorageProjection
{
    /// <summary>
    /// Default safety margin observed in LeapStart_Plugin.exe logs (4,247,878 bytes ≈ 4.05 MiB).
    /// </summary>
    public const long DefaultSafetyMarginBytes = 4_247_878L;

    /// <summary>Total user storage capacity on the device in bytes.</summary>
    public long TotalBytes { get; init; }

    /// <summary>Currently occupied storage on the device in bytes.</summary>
    public long UsedBytes { get; init; }

    /// <summary>Currently free storage on the device in bytes.</summary>
    public long FreeBytes { get; init; }

    /// <summary>Total bytes that will be reclaimed by queued removals.</summary>
    public long WillFreeBytes { get; init; }

    /// <summary>Total bytes that will be consumed by queued installations.</summary>
    public long WillUseBytes { get; init; }

    /// <summary>Projected free bytes after all queued operations complete (may be negative if over capacity).</summary>
    public long ProjectedFreeBytes { get; init; }

    /// <summary>Reserved safety margin in bytes that must remain free after applying the batch.</summary>
    public long SafetyMarginBytes { get; init; }

    /// <summary>
    /// True when <see cref="ProjectedFreeBytes"/> falls below <see cref="SafetyMarginBytes"/>.
    /// </summary>
    public bool IsOverCapacity => ProjectedFreeBytes < SafetyMarginBytes;

    /// <summary>
    /// Bytes exceeding safe capacity (0 when within capacity).
    /// </summary>
    public long OverCapacityBytes => IsOverCapacity ? SafetyMarginBytes - ProjectedFreeBytes : 0L;

    /// <summary>
    /// Computes a <see cref="StorageProjection"/> for a connected device and queued operations.
    /// </summary>
    public static StorageProjection Calculate(
        ConnectedDevice device,
        IEnumerable<QueuedOperation> operations,
        long safetyMarginBytes = DefaultSafetyMarginBytes)
    {
        ArgumentNullException.ThrowIfNull(device);
        return Calculate(device.MemoryTotalBytes, device.MemoryFreeBytes, operations, safetyMarginBytes);
    }

    /// <summary>
    /// Computes a <see cref="StorageProjection"/> from raw device storage totals and queued operations.
    /// </summary>
    public static StorageProjection Calculate(
        long totalBytes,
        long freeBytes,
        IEnumerable<QueuedOperation> operations,
        long safetyMarginBytes = DefaultSafetyMarginBytes)
    {
        ArgumentNullException.ThrowIfNull(operations);

        if (totalBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(totalBytes), "Total bytes cannot be negative.");
        if (freeBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(freeBytes), "Free bytes cannot be negative.");
        if (safetyMarginBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(safetyMarginBytes), "Safety margin cannot be negative.");

        long willFree = 0;
        long willUse = 0;

        foreach (var op in operations)
        {
            switch (op.Kind)
            {
                case OperationKind.Remove:
                    willFree += op.DeviceSizeBytes;
                    break;
                case OperationKind.Install:
                    willUse += op.DeviceSizeBytes;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(operations), op.Kind, "Unknown operation kind.");
            }
        }

        var usedBytes = Math.Max(0L, totalBytes - freeBytes);
        var projectedFree = freeBytes + willFree - willUse;

        return new StorageProjection
        {
            TotalBytes = totalBytes,
            UsedBytes = usedBytes,
            FreeBytes = freeBytes,
            WillFreeBytes = willFree,
            WillUseBytes = willUse,
            ProjectedFreeBytes = projectedFree,
            SafetyMarginBytes = safetyMarginBytes
        };
    }
}
