using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.App.ViewModels;

public sealed partial class BookItemViewModel : ObservableObject
{
    private readonly Action<BookItemViewModel, bool>? _onSelectionChanged;
    private Bitmap? _thumbnail;
    private bool _thumbnailLoaded;

    public BookPackage Package { get; }
    public bool IsInstalledOnDevice { get; }
    public bool IsDevicePaneItem { get; }

    [ObservableProperty]
    private bool _isSelected;

    public BookItemViewModel(
        BookPackage package,
        bool isInstalledOnDevice,
        bool isDevicePaneItem,
        bool isSelected = false,
        Action<BookItemViewModel, bool>? onSelectionChanged = null)
    {
        Package = package ?? throw new ArgumentNullException(nameof(package));
        IsInstalledOnDevice = isInstalledOnDevice;
        IsDevicePaneItem = isDevicePaneItem;
        _isSelected = isSelected;
        _onSelectionChanged = onSelectionChanged;
    }

    public string Id => Package.Id;
    public string Title => Package.Title;
    public string FamilyBadge => Package.Family.ToPackagePrefix();
    public string Skills => Package.Skills;
    public string Version => Package.Version;
    public bool HasLocalPackage => Package.HasLocalPackage && File.Exists(Package.LocalFilePath);

    public bool CanSelect => IsDevicePaneItem
        ? IsInstalledOnDevice
        : !IsInstalledOnDevice && HasLocalPackage;

    public string SizeText => FormatBytes(Package.DeviceSizeBytes);

    public string StatusBadge => IsDevicePaneItem
        ? (IsSelected ? "Marked for Removal" : "On Device")
        : IsInstalledOnDevice
            ? "Installed"
            : HasLocalPackage
                ? (IsSelected ? "Queued to Install" : "Ready Offline")
                : "Not Downloaded";

    public Bitmap? Thumbnail
    {
        get
        {
            if (!_thumbnailLoaded)
            {
                _thumbnailLoaded = true;
                var path = !string.IsNullOrWhiteSpace(Package.ThumbnailPath) && File.Exists(Package.ThumbnailPath)
                    ? Package.ThumbnailPath
                    : (!string.IsNullOrWhiteSpace(Package.CoverImagePath) && File.Exists(Package.CoverImagePath)
                        ? Package.CoverImagePath
                        : null);

                if (path is not null)
                {
                    try
                    {
                        _thumbnail = new Bitmap(path);
                    }
                    catch
                    {
                        _thumbnail = null;
                    }
                }
            }

            return _thumbnail;
        }
    }

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(StatusBadge));
        _onSelectionChanged?.Invoke(this, value);
    }

    public static string FormatBytes(long bytes)
    {
        var abs = Math.Abs(bytes);
        var sign = bytes < 0 ? "-" : string.Empty;
        if (abs >= 1024L * 1024 * 1024)
            return $"{sign}{abs / (1024.0 * 1024 * 1024):0.##} GB";
        if (abs >= 1024L * 1024)
            return $"{sign}{abs / (1024.0 * 1024):0.#} MB";
        if (abs >= 1024L)
            return $"{sign}{abs / 1024.0:0.#} KB";
        return $"{sign}{abs} B";
    }
}
