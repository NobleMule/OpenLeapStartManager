namespace OpenLeapStartManager.Core.Models;

/// <summary>
/// Kind of pending change in a batch device sync queue.
/// </summary>
public enum OperationKind
{
    /// <summary>Remove an installed book from the connected device (always executed first).</summary>
    Remove,

    /// <summary>Install a book from the local archive onto the connected device.</summary>
    Install
}

/// <summary>
/// Represents a single queued removal or installation for a connected device.
/// </summary>
public sealed record QueuedOperation
{
    /// <summary>Whether this operation removes or installs the package.</summary>
    public required OperationKind Kind { get; init; }

    /// <summary>The book package targeted by this operation.</summary>
    public required BookPackage Package { get; init; }

    /// <summary>Convenience accessor for the package ID.</summary>
    public string PackageId => Package.Id;

    /// <summary>
    /// Bytes freed (for <see cref="OperationKind.Remove"/>) or consumed (for <see cref="OperationKind.Install"/>) on device.
    /// </summary>
    public long DeviceSizeBytes => Math.Max(0L, Package.DeviceSizeBytes);

    public static QueuedOperation Remove(BookPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return new QueuedOperation { Kind = OperationKind.Remove, Package = package };
    }

    public static QueuedOperation Install(BookPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return new QueuedOperation { Kind = OperationKind.Install, Package = package };
    }
}
