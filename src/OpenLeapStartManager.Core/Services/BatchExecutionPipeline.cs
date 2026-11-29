using OpenLeapStartManager.Core.Abstractions;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Core.Services;

public sealed record BatchExecutionProgress(
    int CurrentStepIndex,
    int TotalSteps,
    QueuedOperation CurrentOperation,
    long CurrentBytesTransferred,
    long CurrentBytesTotal,
    string Stage)
{
    public double OverallFraction => TotalSteps <= 0
        ? 1.0
        : Math.Clamp(
            ((CurrentStepIndex - 1) + (CurrentBytesTotal > 0 ? (double)CurrentBytesTransferred / CurrentBytesTotal : 0.0)) / TotalSteps,
            0.0,
            1.0);
}

public sealed record BatchOperationFailure(QueuedOperation Operation, string ErrorMessage);

public sealed record BatchExecutionResult(
    ConnectedDevice? UpdatedDevice,
    IReadOnlyList<string> VerifiedInstalledPackageIds,
    IReadOnlyList<QueuedOperation> CompletedOperations,
    IReadOnlyList<BatchOperationFailure> FailedOperations,
    bool WasCancelled,
    bool InventoryMatchesExpected)
{
    public bool Succeeded => !WasCancelled && FailedOperations.Count == 0 && InventoryMatchesExpected;
}

/// <summary>
/// Executes a batch of queued removals and installations against an <see cref="IDeviceTransport"/>:
/// always runs removals first to reclaim space, then installs, then verifies post-sync inventory.
/// </summary>
public sealed class BatchExecutionPipeline
{
    private readonly IDeviceTransport _transport;

    public BatchExecutionPipeline(IDeviceTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public async Task<BatchExecutionResult> ExecuteAsync(
        BatchSyncQueue queue,
        IProgress<BatchExecutionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queue);

        if (!_transport.IsConnected || queue.Device is null)
            throw new InvalidOperationException("A LeapStart device must be connected before applying a batch.");

        var projection = queue.Projection;
        if (projection.IsOverCapacity)
        {
            throw new InvalidOperationException(
                $"Batch exceeds device safe capacity by {projection.OverCapacityBytes:N0} bytes.");
        }

        // Enforce removals-first ordering regardless of how operations were queued
        var ordered = queue.OrderedOperations;
        if (ordered.Count == 0)
        {
            return new BatchExecutionResult(
                UpdatedDevice: queue.Device,
                VerifiedInstalledPackageIds: queue.InstalledPackageIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                CompletedOperations: [],
                FailedOperations: [],
                WasCancelled: false,
                InventoryMatchesExpected: true);
        }

        var expectedInstalled = new HashSet<string>(queue.InstalledPackageIds, StringComparer.OrdinalIgnoreCase);
        var completed = new List<QueuedOperation>();
        var failures = new List<BatchOperationFailure>();
        var wasCancelled = false;

        for (var i = 0; i < ordered.Count; i++)
        {
            var op = ordered[i];
            var stepNumber = i + 1;

            if (cancellationToken.IsCancellationRequested)
            {
                wasCancelled = true;
                break;
            }

            try
            {
                if (op.Kind == OperationKind.Remove)
                {
                    progress?.Report(new BatchExecutionProgress(stepNumber, ordered.Count, op, 0, op.DeviceSizeBytes, "Removing"));
                    await _transport.RemovePackageAsync(op.PackageId, cancellationToken).ConfigureAwait(false);
                    expectedInstalled.Remove(op.PackageId);
                    completed.Add(op);
                    progress?.Report(new BatchExecutionProgress(stepNumber, ordered.Count, op, op.DeviceSizeBytes, op.DeviceSizeBytes, "Removed"));
                }
                else
                {
                    var transferProgress = progress is null
                        ? null
                        : new Progress<DeviceTransferProgress>(tp =>
                            progress.Report(new BatchExecutionProgress(
                                stepNumber,
                                ordered.Count,
                                op,
                                tp.BytesTransferred,
                                tp.TotalBytes > 0 ? tp.TotalBytes : op.DeviceSizeBytes,
                                tp.Stage)));

                    progress?.Report(new BatchExecutionProgress(stepNumber, ordered.Count, op, 0, op.DeviceSizeBytes, "Installing"));
                    await _transport.InstallPackageAsync(op.Package, transferProgress, cancellationToken).ConfigureAwait(false);
                    expectedInstalled.Add(op.PackageId);
                    completed.Add(op);
                    progress?.Report(new BatchExecutionProgress(stepNumber, ordered.Count, op, op.DeviceSizeBytes, op.DeviceSizeBytes, "Installed"));
                }
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
                break;
            }
            catch (Exception ex)
            {
                failures.Add(new BatchOperationFailure(op, ex.Message));
            }
        }

        // Post-sync device info & inventory verification (use CancellationToken.None so partial state is still refreshed)
        ConnectedDevice? updatedDevice = queue.Device;
        IReadOnlyList<string> verifiedIds = [];
        var inventoryMatches = false;

        if (_transport.IsConnected)
        {
            try
            {
                updatedDevice = await _transport.GetDeviceInfoAsync(CancellationToken.None).ConfigureAwait(false);
                verifiedIds = await _transport.GetInstalledPackageIdsAsync(CancellationToken.None).ConfigureAwait(false);
                inventoryMatches = expectedInstalled.SetEquals(verifiedIds);
                queue.ResetForDevice(updatedDevice, verifiedIds);
            }
            catch
            {
                inventoryMatches = false;
            }
        }

        return new BatchExecutionResult(
            UpdatedDevice: updatedDevice,
            VerifiedInstalledPackageIds: verifiedIds,
            CompletedOperations: completed,
            FailedOperations: failures,
            WasCancelled: wasCancelled,
            InventoryMatchesExpected: inventoryMatches);
    }
}
