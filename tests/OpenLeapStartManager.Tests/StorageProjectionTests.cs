using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Tests;

public class StorageProjectionTests
{
    private static BookPackage MakeBook(string id, long deviceSizeBytes, DeviceFamily family = DeviceFamily.Delo) =>
        new()
        {
            Id = id,
            Family = family,
            Title = $"Book {id}",
            DeviceSizeBytes = deviceSizeBytes,
            CompressedSizeBytes = deviceSizeBytes / 2
        };

    [Fact]
    public void Calculate_WithEmptyQueue_PreservesCurrentStorageAndRespectsSafetyMargin()
    {
        var device = new ConnectedDevice
        {
            Id = "SN-001",
            ModelName = "LeapStart 2020",
            Family = DeviceFamily.Delo,
            UsbProductId = DeviceFamilyExtensions.LeapStart2020ProductId,
            MemoryTotalBytes = 100_000_000,
            MemoryFreeBytes = 20_000_000
        };

        var projection = StorageProjection.Calculate(device, []);

        Assert.Equal(100_000_000, projection.TotalBytes);
        Assert.Equal(80_000_000, projection.UsedBytes);
        Assert.Equal(20_000_000, projection.FreeBytes);
        Assert.Equal(0, projection.WillFreeBytes);
        Assert.Equal(0, projection.WillUseBytes);
        Assert.Equal(20_000_000, projection.ProjectedFreeBytes);
        Assert.Equal(StorageProjection.DefaultSafetyMarginBytes, projection.SafetyMarginBytes);
        Assert.False(projection.IsOverCapacity);
        Assert.Equal(0, projection.OverCapacityBytes);
    }

    [Fact]
    public void Calculate_WithRemovalsAndInstalls_ComputesNetProjectedFreeBytes()
    {
        var ops = new[]
        {
            QueuedOperation.Remove(MakeBook("DELO-0x01-000000", 10_000_000)),
            QueuedOperation.Remove(MakeBook("DELO-0x02-000000", 5_000_000)),
            QueuedOperation.Install(MakeBook("DELO-0x03-000000", 12_000_000))
        };

        var projection = StorageProjection.Calculate(
            totalBytes: 100_000_000,
            freeBytes: 10_000_000,
            operations: ops);

        Assert.Equal(15_000_000, projection.WillFreeBytes);
        Assert.Equal(12_000_000, projection.WillUseBytes);
        Assert.Equal(13_000_000, projection.ProjectedFreeBytes);
        Assert.False(projection.IsOverCapacity);
    }

    [Fact]
    public void Calculate_WhenProjectedFreeFallsBelowSafetyMargin_FlagsOverCapacity()
    {
        var ops = new[]
        {
            QueuedOperation.Install(MakeBook("DELO-0x03-000000", 16_000_000))
        };

        // Free = 20,000,000; Install = 16,000,000 -> ProjectedFree = 4,000,000 < 4,247,878 (default margin)
        var projection = StorageProjection.Calculate(
            totalBytes: 100_000_000,
            freeBytes: 20_000_000,
            operations: ops);

        Assert.Equal(4_000_000, projection.ProjectedFreeBytes);
        Assert.True(projection.IsOverCapacity);
        Assert.Equal(StorageProjection.DefaultSafetyMarginBytes - 4_000_000, projection.OverCapacityBytes);
    }

    [Fact]
    public void Calculate_WhenProjectedFreeEqualsSafetyMargin_IsNotOverCapacity()
    {
        var ops = new[]
        {
            QueuedOperation.Install(MakeBook("DELO-0x03-000000", 10_000_000))
        };

        var projection = StorageProjection.Calculate(
            totalBytes: 100_000_000,
            freeBytes: 10_000_000 + StorageProjection.DefaultSafetyMarginBytes,
            operations: ops);

        Assert.Equal(StorageProjection.DefaultSafetyMarginBytes, projection.ProjectedFreeBytes);
        Assert.False(projection.IsOverCapacity);
        Assert.Equal(0, projection.OverCapacityBytes);
    }

    [Fact]
    public void Calculate_ThrowsOnNegativeInputs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => StorageProjection.Calculate(-1, 0, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => StorageProjection.Calculate(100, -1, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => StorageProjection.Calculate(100, 10, [], -1));
    }
}
