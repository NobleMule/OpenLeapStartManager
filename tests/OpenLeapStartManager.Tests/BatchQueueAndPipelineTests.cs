using OpenLeapStartManager.Core.Abstractions;
using OpenLeapStartManager.Core.Models;
using OpenLeapStartManager.Core.Services;

namespace OpenLeapStartManager.Tests;

public class BatchQueueAndPipelineTests
{
    private static ConnectedDevice MakeDevice(long totalBytes = 100_000_000, long freeBytes = 10_000_000) => new()
    {
        Id = "SN-2020-001",
        ModelName = "LeapStart 2020",
        Family = DeviceFamily.Delo,
        UsbProductId = DeviceFamilyExtensions.LeapStart2020ProductId,
        MemoryTotalBytes = totalBytes,
        MemoryFreeBytes = freeBytes
    };

    private static BookPackage MakeBook(
        string id,
        long sizeBytes,
        DeviceFamily family = DeviceFamily.Delo,
        string? localPath = "/fake/book.lf3") => new()
    {
        Id = id,
        Family = family,
        Title = $"Title {id}",
        DeviceSizeBytes = sizeBytes,
        LocalFilePath = localPath
    };

    [Fact]
    public void BatchSyncQueue_LiveStorageProjectionAndGuardrails()
    {
        var queue = new BatchSyncQueue();
        var changeEvents = 0;
        queue.QueueChanged += (_, _) => changeEvents++;

        var installedBook = MakeBook("DELO-0x00420001-000000", 8_000_000);
        var bigNewBook = MakeBook("DELO-0x00420002-000000", 12_000_000);
        var wrongFamilyBook = MakeBook("HOLO-0x00420003-000000", 5_000_000, DeviceFamily.Holo);
        var missingLocalBook = MakeBook("DELO-0x00420004-000000", 5_000_000, localPath: null);

        queue.ResetForDevice(MakeDevice(totalBytes: 100_000_000, freeBytes: 10_000_000), [installedBook.Id]);
        Assert.False(queue.CanApply);

        // Guardrails
        Assert.Throws<InvalidOperationException>(() => queue.SetMarkedForInstall(wrongFamilyBook, true));
        Assert.Throws<InvalidOperationException>(() => queue.SetMarkedForInstall(missingLocalBook, true));
        Assert.Throws<InvalidOperationException>(() => queue.SetMarkedForInstall(installedBook, true));
        Assert.Throws<InvalidOperationException>(() => queue.SetMarkedForRemoval(bigNewBook, true));

        // Queue bigNewBook (12 MB) when only 10 MB free -> over capacity!
        queue.SetMarkedForInstall(bigNewBook, true);
        Assert.True(queue.Projection.IsOverCapacity);
        Assert.False(queue.CanApply);

        // Now also mark installedBook (8 MB) for removal -> 10 + 8 - 12 = 6 MB >= 4.25 MB safety margin -> valid!
        queue.SetMarkedForRemoval(installedBook, true);
        Assert.False(queue.Projection.IsOverCapacity);
        Assert.True(queue.CanApply);
        Assert.Equal(6_000_000, queue.Projection.ProjectedFreeBytes);

        // Execution order must be removals first, then installs
        Assert.Equal(OperationKind.Remove, queue.OrderedOperations[0].Kind);
        Assert.Equal(OperationKind.Install, queue.OrderedOperations[1].Kind);
        Assert.True(changeEvents >= 3);
    }

    [Fact]
    public async Task BatchExecutionPipeline_ExecutesRemovalsBeforeInstallsAndVerifiesInventory()
    {
        var bookA = MakeBook("DELO-0x00420001-000000", 8_000_000);
        var bookB = MakeBook("DELO-0x00420002-000000", 6_000_000);
        var bookC = MakeBook("DELO-0x00420003-000000", 12_000_000);

        var transport = new StubDeviceTransport(
            MakeDevice(totalBytes: 100_000_000, freeBytes: 10_000_000),
            [bookA.Id, bookB.Id]);

        var queue = new BatchSyncQueue();
        queue.ResetForDevice(transport.Device, transport.InstalledIds);

        // Queue install FIRST, then removals -> pipeline must still run removals before install
        queue.SetMarkedForInstall(bookC, true);
        queue.SetMarkedForRemoval(bookA, true);
        queue.SetMarkedForRemoval(bookB, true);

        var pipeline = new BatchExecutionPipeline(transport);
        var progressEvents = new List<BatchExecutionProgress>();
        var result = await pipeline.ExecuteAsync(queue, new SynchronousProgress<BatchExecutionProgress>(p => progressEvents.Add(p)));

        Assert.True(result.Succeeded);
        Assert.True(result.InventoryMatchesExpected);
        Assert.False(result.WasCancelled);
        Assert.Empty(result.FailedOperations);
        Assert.Equal(3, result.CompletedOperations.Count);

        // Verify removals ran before install
        Assert.Equal($"REMOVE:{bookA.Id}", transport.OperationLog[0]);
        Assert.Equal($"REMOVE:{bookB.Id}", transport.OperationLog[1]);
        Assert.Equal($"INSTALL:{bookC.Id}", transport.OperationLog[2]);

        // Queue should be refreshed post-sync
        Assert.Equal(0, queue.TotalQueuedCount);
        Assert.Single(result.VerifiedInstalledPackageIds, bookC.Id);
        Assert.NotEmpty(progressEvents);
    }

    [Fact]
    public async Task BatchExecutionPipeline_RejectsOverCapacityBatch()
    {
        var bigBook = MakeBook("DELO-0x00420099-000000", 20_000_000);
        var transport = new StubDeviceTransport(MakeDevice(totalBytes: 100_000_000, freeBytes: 10_000_000), []);
        var queue = new BatchSyncQueue();
        queue.ResetForDevice(transport.Device, []);
        queue.SetMarkedForInstall(bigBook, true);

        var pipeline = new BatchExecutionPipeline(transport);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.ExecuteAsync(queue));
        Assert.Empty(transport.OperationLog);
    }

    [Fact]
    public async Task BatchExecutionPipeline_SupportsMidBatchCancellationAndRefreshesState()
    {
        var bookA = MakeBook("DELO-0x00420001-000000", 5_000_000);
        var bookB = MakeBook("DELO-0x00420002-000000", 5_000_000);

        using var cts = new CancellationTokenSource();
        var transport = new StubDeviceTransport(
            MakeDevice(totalBytes: 100_000_000, freeBytes: 50_000_000),
            [bookA.Id, bookB.Id],
            onAfterFirstOperation: () => cts.Cancel());

        var queue = new BatchSyncQueue();
        queue.ResetForDevice(transport.Device, transport.InstalledIds);
        queue.SetMarkedForRemoval(bookA, true);
        queue.SetMarkedForRemoval(bookB, true);

        var pipeline = new BatchExecutionPipeline(transport);
        var result = await pipeline.ExecuteAsync(queue, cancellationToken: cts.Token);

        Assert.True(result.WasCancelled);
        Assert.Single(result.CompletedOperations);
        Assert.True(result.InventoryMatchesExpected);
        Assert.Single(result.VerifiedInstalledPackageIds, bookB.Id);
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class StubDeviceTransport(
        ConnectedDevice initialDevice,
        IEnumerable<string> initialInstalled,
        Action? onAfterFirstOperation = null) : IDeviceTransport
    {
        public ConnectedDevice Device { get; private set; } = initialDevice;
        public HashSet<string> InstalledIds { get; } = new(initialInstalled, StringComparer.OrdinalIgnoreCase);
        public List<string> OperationLog { get; } = [];
        public bool IsConnected => true;

        public Task<IReadOnlyList<ConnectedDevice>> DiscoverDevicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ConnectedDevice>>([Device]);

        public Task<ConnectedDevice> ConnectAsync(string? deviceId = null, CancellationToken cancellationToken = default)
            => Task.FromResult(Device);

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ConnectedDevice> GetDeviceInfoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Device);

        public Task<IReadOnlyList<string>> GetInstalledPackageIdsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(InstalledIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList());

        public Task RemovePackageAsync(string packageId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OperationLog.Add($"REMOVE:{packageId}");
            InstalledIds.Remove(packageId);
            if (OperationLog.Count == 1)
                onAfterFirstOperation?.Invoke();
            return Task.CompletedTask;
        }

        public Task InstallPackageAsync(
            BookPackage package,
            IProgress<DeviceTransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OperationLog.Add($"INSTALL:{package.Id}");
            progress?.Report(new DeviceTransferProgress(package.Id, package.DeviceSizeBytes / 2, package.DeviceSizeBytes, "Streaming"));
            InstalledIds.Add(package.Id);
            progress?.Report(new DeviceTransferProgress(package.Id, package.DeviceSizeBytes, package.DeviceSizeBytes, "Complete"));
            if (OperationLog.Count == 1)
                onAfterFirstOperation?.Invoke();
            return Task.CompletedTask;
        }

        public Task KeepAliveAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
