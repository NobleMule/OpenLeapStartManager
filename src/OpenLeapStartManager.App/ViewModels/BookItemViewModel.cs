using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenLeapStartManager.Catalog;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.App.ViewModels;

public sealed partial class BookItemViewModel : ObservableObject
{
    private readonly Action<BookItemViewModel, bool>? _onSelectionChanged;
    private readonly Action<BookItemViewModel>? _onOpenDetails;
    private Bitmap? _thumbnail;
    private bool _thumbnailLoaded;
    private Bitmap? _coverImage;
    private bool _coverImageLoaded;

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
        Action<BookItemViewModel, bool>? onSelectionChanged = null,
        Action<BookItemViewModel>? onOpenDetails = null)
    {
        Package = package ?? throw new ArgumentNullException(nameof(package));
        IsInstalledOnDevice = isInstalledOnDevice;
        IsDevicePaneItem = isDevicePaneItem;
        _isSelected = isSelected;
        _onSelectionChanged = onSelectionChanged;
        _onOpenDetails = onOpenDetails;
    }

    public string Id => Package.Id;
    public string Title => Package.Title;
    public string FamilyBadge => Package.Family.ToDisplayName();
    public string FamilyTooltip => Package.Family.ToHardwareDescription();
    public string Skills => Package.Skills;
    public string Version => Package.Version;
    public string CategoryBadge => CatalogMetadataHelper.GetCategoryDisplayName(Package.SeriesKey, Package.SeriesName);
    public string LocaleBadge => Package.Locales is { Count: > 0 } ? string.Join(", ", Package.Locales) : string.Empty;
    public bool HasLocales => Package.Locales is { Count: > 0 };
    public string LocaleDisplayText => Package.Locales is { Count: > 0 }
        ? string.Join(", ", Package.Locales.Select(CatalogMetadataHelper.GetLocaleDisplayName))
        : "Unspecified";
    public string FormattedDetails => CatalogMetadataHelper.FormatDetailsText(Package.Details);
    public bool HasSkills => !string.IsNullOrWhiteSpace(Package.Skills);
    public bool HasDetails => !string.IsNullOrWhiteSpace(FormattedDetails);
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

                _thumbnail = LoadBitmapSafe(path);
            }

            return _thumbnail;
        }
    }

    public Bitmap? CoverImage
    {
        get
        {
            if (!_coverImageLoaded)
            {
                _coverImageLoaded = true;
                var path = !string.IsNullOrWhiteSpace(Package.CoverImagePath) && File.Exists(Package.CoverImagePath)
                    ? Package.CoverImagePath
                    : (!string.IsNullOrWhiteSpace(Package.ThumbnailPath) && File.Exists(Package.ThumbnailPath)
                        ? Package.ThumbnailPath
                        : null);

                _coverImage = LoadBitmapSafe(path);
            }

            return _coverImage;
        }
    }

    [RelayCommand]
    private void OpenDetails() => _onOpenDetails?.Invoke(this);

    private static Bitmap? LoadBitmapSafe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            return new Bitmap(path);
        }
        catch
        {
            return null;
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
