using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.App.ViewModels;

/// <summary>
/// ViewModel driving the segmented device storage header bar (Used / Freeing / Installing / Projected Free).
/// </summary>
public sealed partial class StorageBarViewModel : ObservableObject
{
    [ObservableProperty] private GridLength _usedRemainingWidth = new(0, GridUnitType.Star);
    [ObservableProperty] private GridLength _freeingWidth = new(0, GridUnitType.Star);
    [ObservableProperty] private GridLength _installingWidth = new(0, GridUnitType.Star);
    [ObservableProperty] private GridLength _projectedFreeWidth = new(1, GridUnitType.Star);

    [ObservableProperty] private string _summaryText = "Connect a LeapStart device to view storage.";
    [ObservableProperty] private string _warningText = string.Empty;
    [ObservableProperty] private bool _isOverCapacity;
    [ObservableProperty] private bool _hasDevice;

    public void Update(ConnectedDevice? device, StorageProjection projection)
    {
        if (device is null || projection.TotalBytes <= 0)
        {
            HasDevice = false;
            IsOverCapacity = false;
            WarningText = string.Empty;
            SummaryText = "Connect a LeapStart device to view storage.";
            UsedRemainingWidth = new GridLength(0, GridUnitType.Star);
            FreeingWidth = new GridLength(0, GridUnitType.Star);
            InstallingWidth = new GridLength(0, GridUnitType.Star);
            ProjectedFreeWidth = new GridLength(1, GridUnitType.Star);
            return;
        }

        HasDevice = true;
        IsOverCapacity = projection.IsOverCapacity;

        var total = (double)projection.TotalBytes;
        var usedRemaining = Math.Max(0.0, projection.UsedBytes - projection.WillFreeBytes);
        var freeing = Math.Max(0.0, projection.WillFreeBytes);
        var installing = Math.Max(0.0, projection.WillUseBytes);
        var projectedFree = Math.Max(0.0, projection.ProjectedFreeBytes);

        // Normalize widths so they always fill the bar cleanly even if over-capacity
        var sum = usedRemaining + freeing + installing + projectedFree;
        var denom = Math.Max(total, sum);

        UsedRemainingWidth = new GridLength(usedRemaining / denom, GridUnitType.Star);
        FreeingWidth = new GridLength(freeing / denom, GridUnitType.Star);
        InstallingWidth = new GridLength(installing / denom, GridUnitType.Star);
        ProjectedFreeWidth = new GridLength(projectedFree / denom, GridUnitType.Star);

        SummaryText =
            $"Total: {BookItemViewModel.FormatBytes(projection.TotalBytes)}  ·  " +
            $"Used: {BookItemViewModel.FormatBytes(projection.UsedBytes)}  ·  " +
            $"Free: {BookItemViewModel.FormatBytes(projection.FreeBytes)}  ·  " +
            $"Projected Free: {BookItemViewModel.FormatBytes(projection.ProjectedFreeBytes)}";

        WarningText = projection.IsOverCapacity
            ? $"Over safe capacity by {BookItemViewModel.FormatBytes(projection.OverCapacityBytes)} (includes {BookItemViewModel.FormatBytes(projection.SafetyMarginBytes)} safety margin). Mark more books for removal or uncheck an install."
            : string.Empty;
    }
}
