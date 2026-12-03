using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenLeapStartManager.Catalog;
using OpenLeapStartManager.Core.Abstractions;
using OpenLeapStartManager.Core.Models;
using OpenLeapStartManager.Core.Services;
using OpenLeapStartManager.Usb;

namespace OpenLeapStartManager.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private readonly HttpClient _httpClient = new(new SocketsHttpHandler { UseCookies = false });
    private LocalBookArchive _archive;
    private CatalogSyncService _catalogSync;
    private readonly LeapFrogUpdateChecker _updateChecker;
    private readonly LeapFrogAuthClient _authClient;
    private readonly IDeviceTransport _transport;
    private readonly AppSettingsStore _settingsStore;
    private readonly Action<AppThemePreference>? _onThemeChanged;
    private readonly BatchSyncQueue _queue = new();
    private readonly BatchExecutionPipeline _pipeline;

    private AppSettings _settings;
    private bool _initializingSettings;
    private IReadOnlyList<BookPackage> _allCatalogBooks = [];
    private CancellationTokenSource? _activeOperationCts;
    private bool _localeFiltersInitialized;
    private bool _suppressFilterRebuild;

    private static readonly FamilyFilterOption AllDevicesFilterOption = new("All Devices", null);
    private static readonly ThemeOption SystemThemeOption = new("System (Follow OS)", AppThemePreference.System);

    public IReadOnlyList<ThemeOption> ThemeOptions { get; } =
    [
        SystemThemeOption,
        new("Light", AppThemePreference.Light),
        new("Dark", AppThemePreference.Dark)
    ];

    public StorageBarViewModel StorageBar { get; } = new();

    public ObservableCollection<BookItemViewModel> DeviceBooks { get; } = [];
    public ObservableCollection<BookItemViewModel> CompatibleLibraryBooks { get; } = [];
    public ObservableCollection<BookItemViewModel> ArchiveBooks { get; } = [];
    public ObservableCollection<ExternalSoftwareComponent> ExternalUpdates { get; } = [];
    public ObservableCollection<string> DiagnosticLogs { get; } = [];
    public ObservableCollection<string> LibraryCategoryFilterOptions { get; } = [CatalogMetadataHelper.AllCategoriesOption];
    public ObservableCollection<LocaleFilterOptionViewModel> LibraryLocaleFilters { get; } = [];
    public ObservableCollection<string> ArchiveCategoryFilterOptions { get; } = [CatalogMetadataHelper.AllCategoriesOption];
    public ObservableCollection<LocaleFilterOptionViewModel> ArchiveLocaleFilters { get; } = [];

    public IReadOnlyList<FamilyFilterOption> ArchiveFamilyFilterOptions { get; } =
    [
        AllDevicesFilterOption,
        new(DeviceFamily.Delo.ToDisplayName(), DeviceFamily.Delo),
        new(DeviceFamily.Holo.ToDisplayName(), DeviceFamily.Holo),
        new(DeviceFamily.Hlo2.ToDisplayName(), DeviceFamily.Hlo2),
        new(DeviceFamily.Lssb.ToDisplayName(), DeviceFamily.Lssb)
    ];

    [ObservableProperty] private ConnectedDevice? _connectedDevice;
    [ObservableProperty] private string _statusMessage = "Ready. Connect a LeapStart device or sync your offline library.";
    [ObservableProperty] private string _deviceBadgeText = "No Device Connected";
    [ObservableProperty] private string _deviceSubtext = "Plug in a LeapStart via USB and click Connect.";
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progressFraction;
    [ObservableProperty] private string _progressLabel = string.Empty;
    [ObservableProperty] private string _queueSummaryText = "No changes queued.";
    [ObservableProperty] private bool _canApplyBatch;

    [ObservableProperty] private string _deviceSearchText = string.Empty;
    [ObservableProperty] private string _librarySearchText = string.Empty;
    [ObservableProperty] private string _archiveSearchText = string.Empty;
    [ObservableProperty] private FamilyFilterOption _selectedArchiveFamilyFilter = AllDevicesFilterOption;
    [ObservableProperty] private string _selectedArchiveCategoryFilter = CatalogMetadataHelper.AllCategoriesOption;
    [ObservableProperty] private string _loginEmail = string.Empty;
    [ObservableProperty] private string _loginPassword = string.Empty;
    [ObservableProperty] private bool _isSignedIn;
    [ObservableProperty] private string _signedInEmail = string.Empty;
    [ObservableProperty] private string _authStatusText = "Not signed in. Sign in with your LeapFrog account to download books directly.";
    [ObservableProperty] private string _archiveStatsText = "0 books in catalog · 0 downloaded offline";
    [ObservableProperty] private string _updateStatusText = "Click 'Check for Official Updates' to query LeapFrog's version dictionary.";
    [ObservableProperty] private string _batteryBadgeText = string.Empty;
    [ObservableProperty] private bool _hasBatteryReading;
    [ObservableProperty] private bool _isBatteryLow;
    [ObservableProperty] private string _batteryWarningText = string.Empty;
    [ObservableProperty] private string _selectedLibraryCategoryFilter = CatalogMetadataHelper.AllCategoriesOption;
    [ObservableProperty] private string _devicePaneHeaderText = "On Device (check to remove)";
    [ObservableProperty] private string _libraryPaneHeaderText = "Local Library (check to install)";
    [ObservableProperty] private ThemeOption _selectedThemeOption = SystemThemeOption;
    [ObservableProperty] private string _customArchivePathInput = string.Empty;
    [ObservableProperty] private string _archivePathStatusText = string.Empty;
    [ObservableProperty] private bool _rememberCredentials;
    [ObservableProperty] private bool _hasSavedCredentials;
    [ObservableProperty] private string _savedCredentialsStatusText = "No saved LeapFrog credentials.";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBookDetailsOpen))]
    private BookItemViewModel? _selectedDetailsBook;

    public bool IsBookDetailsOpen => SelectedDetailsBook is not null;

    public string ArchiveFolderPath => _archive.ArchiveRootPath;
    public string SettingsFilePath => _settingsStore.SettingsFilePath;
    public string DefaultArchiveFolderPath => LocalBookArchive.GetDefaultArchiveRootPath();

    public MainWindowViewModel(
        LocalBookArchive? archive = null,
        IDeviceTransport? transport = null,
        AppSettingsStore? settingsStore = null,
        Action<AppThemePreference>? onThemeChanged = null)
    {
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", LeapFrogEndpoints.DefaultUserAgent);
        _settingsStore = settingsStore ?? new AppSettingsStore();
        _onThemeChanged = onThemeChanged;
        _settings = _settingsStore.Load();

        _archive = archive ?? (!string.IsNullOrWhiteSpace(_settings.CustomArchiveFolderPath)
            ? new LocalBookArchive(_settings.CustomArchiveFolderPath)
            : new LocalBookArchive());
        _catalogSync = new CatalogSyncService(_httpClient, _archive);
        _updateChecker = new LeapFrogUpdateChecker(_httpClient);
        _authClient = new LeapFrogAuthClient(_httpClient);
        _transport = transport ?? new LeapStartDeviceTransport(log: AppendLog);
        _pipeline = new BatchExecutionPipeline(_transport);

        _initializingSettings = true;
        try
        {
            SelectedThemeOption = ThemeOptions.FirstOrDefault(t => t.Theme == _settings.Theme) ?? SystemThemeOption;
            CustomArchivePathInput = _archive.ArchiveRootPath;

            var savedEmail = _settings.SavedLoginEmail?.Trim();
            if (!string.IsNullOrWhiteSpace(savedEmail))
                LoginEmail = savedEmail;

            var decryptedPassword = AppSettingsStore.UnprotectPassword(_settings.ProtectedLoginPassword);
            if (!string.IsNullOrEmpty(decryptedPassword))
                LoginPassword = decryptedPassword;

            HasSavedCredentials = !string.IsNullOrWhiteSpace(savedEmail) || !string.IsNullOrEmpty(decryptedPassword);
            RememberCredentials = HasSavedCredentials;
            UpdateSettingsStatusTexts();
        }
        finally
        {
            _initializingSettings = false;
        }

        _queue.QueueChanged += (_, _) => RefreshQueueIndicators();
        StorageBar.Update(null, _queue.Projection);
        _ = LoadLocalCatalogAsync();
    }

    partial void OnSelectedThemeOptionChanged(ThemeOption value)
    {
        if (_initializingSettings || value is null)
            return;

        _settings = _settings with { Theme = value.Theme };
        PersistSettings();
        _onThemeChanged?.Invoke(value.Theme);
        StatusMessage = $"Theme changed to {value.DisplayName}.";
    }

    partial void OnDeviceSearchTextChanged(string value) => RebuildDeviceAndLibraryLists();
    partial void OnLibrarySearchTextChanged(string value) => RebuildDeviceAndLibraryLists();
    partial void OnSelectedLibraryCategoryFilterChanged(string value)
    {
        if (!_suppressFilterRebuild)
            RebuildDeviceAndLibraryLists();
    }
    partial void OnArchiveSearchTextChanged(string value) => RebuildArchiveList();
    partial void OnSelectedArchiveFamilyFilterChanged(FamilyFilterOption value)
    {
        if (!_suppressFilterRebuild)
            RebuildArchiveList();
    }
    partial void OnSelectedArchiveCategoryFilterChanged(string value)
    {
        if (!_suppressFilterRebuild)
            RebuildArchiveList();
    }

    [RelayCommand]
    private void CloseBookDetails() => SelectedDetailsBook = null;

    private void OpenBookDetails(BookItemViewModel item) => SelectedDetailsBook = item;

    [RelayCommand]
    private async Task LoadLocalCatalogAsync()
    {
        try
        {
            await _archive.HydrateMetadataFromCachedCatalogsAsync();
            _allCatalogBooks = await _archive.GetCatalogAsync();
            RefreshLibraryFilterOptions();
            RebuildDeviceAndLibraryLists();
            RebuildArchiveList();
        }
        catch (Exception ex)
        {
            AppendLog($"Catalog load error: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ConnectDeviceAsync()
    {
        if (IsBusy) return;
        BeginOperation("Connecting to LeapStart device...");
        try
        {
            var ct = _activeOperationCts!.Token;
            var device = await _transport.ConnectAsync(cancellationToken: ct);
            var installedIds = await _transport.GetInstalledPackageIdsAsync(ct);

            ConnectedDevice = device;
            IsConnected = true;
            var familyName = device.Family.ToDisplayName();
            DeviceBadgeText = string.Equals(device.ModelName, familyName, StringComparison.OrdinalIgnoreCase)
                ? device.ModelName
                : $"{device.ModelName} · {familyName}";
            DeviceSubtext = $"ID: {device.Id} · Firmware: {(string.IsNullOrWhiteSpace(device.FirmwareVersion) ? "—" : device.FirmwareVersion)} · Locale: {device.Locale}";
            UpdateBatteryIndicators(device);

            _queue.ResetForDevice(device, installedIds);
            RebuildDeviceAndLibraryLists();
            RefreshQueueIndicators();

            StatusMessage = device.IsBatteryLow
                ? $"Connected to {device.ModelName} ({installedIds.Count} books installed) · Low battery warning."
                : $"Connected to {device.ModelName} ({installedIds.Count} books installed).";
        }
        catch (Exception ex)
        {
            IsConnected = false;
            ConnectedDevice = null;
            DeviceBadgeText = "No Device Connected";
            DeviceSubtext = "Plug in a LeapStart via USB and click Connect.";
            UpdateBatteryIndicators(null);
            StatusMessage = $"Connection failed: {ex.Message}";
            AppendLog($"Connect failed: {ex.Message}");
        }
        finally
        {
            EndOperation();
        }
    }

    [RelayCommand]
    private async Task DisconnectDeviceAsync()
    {
        if (IsBusy) return;
        BeginOperation("Disconnecting device...");
        try
        {
            await _transport.DisconnectAsync();
            IsConnected = false;
            ConnectedDevice = null;
            DeviceBadgeText = "No Device Connected";
            DeviceSubtext = "Plug in a LeapStart via USB and click Connect.";
            UpdateBatteryIndicators(null);
            _queue.ResetForDevice(null);
            RebuildDeviceAndLibraryLists();
            RefreshQueueIndicators();
            StatusMessage = "Device disconnected.";
        }
        finally
        {
            EndOperation();
        }
    }

    [RelayCommand]
    private void ClearQueue()
    {
        _queue.ClearQueue();
        RebuildDeviceAndLibraryLists();
        RefreshQueueIndicators();
    }

    private void UpdateBatteryIndicators(ConnectedDevice? device)
    {
        if (device?.BatteryMillivolts is not { } mv)
        {
            HasBatteryReading = false;
            IsBatteryLow = false;
            BatteryBadgeText = string.Empty;
            BatteryWarningText = string.Empty;
            return;
        }

        HasBatteryReading = true;
        IsBatteryLow = device.IsBatteryLow;
        var voltsText = $"{mv / 1000.0:0.00}V";
        var pctText = device.BatteryPercent is { } pct ? $"{pct}%" : $"{mv} mV";
        BatteryBadgeText = device.IsBatteryLow
            ? $"Battery Low: {pctText} ({voltsText})"
            : $"Battery: {pctText} ({voltsText})";

        if (device.IsBatteryLow)
        {
            var cutoffVolts = device.LowBatteryThresholdMillivolts / 1000.0;
            BatteryWarningText =
                $"Battery too low ({voltsText} <= {cutoffVolts:0.00}V threshold). " +
                "Install fresh batteries before installing or removing books to avoid corrupting device storage.";
        }
        else
        {
            BatteryWarningText = string.Empty;
        }
    }

    [RelayCommand]
    private async Task ApplyBatchAsync()
    {
        if (IsBusy || !_queue.CanApply) return;
        BeginOperation("Applying batch changes (removals first, then installs)...");
        try
        {
            var ct = _activeOperationCts!.Token;
            var progress = new Progress<BatchExecutionProgress>(p =>
            {
                ProgressFraction = p.OverallFraction;
                ProgressLabel = $"[{p.CurrentStepIndex}/{p.TotalSteps}] {p.Stage}: {p.CurrentOperation.Package.Title}";
            });

            var result = await _pipeline.ExecuteAsync(_queue, progress, ct);
            ConnectedDevice = result.UpdatedDevice;
            UpdateBatteryIndicators(result.UpdatedDevice);
            RebuildDeviceAndLibraryLists();
            RefreshQueueIndicators();

            if (result.Succeeded)
            {
                StatusMessage = $"Batch complete: {result.CompletedOperations.Count} operation(s) applied and verified.";
            }
            else if (result.WasCancelled)
            {
                StatusMessage = $"Batch cancelled after {result.CompletedOperations.Count} operation(s). Inventory refreshed.";
            }
            else
            {
                StatusMessage = $"Batch finished with {result.FailedOperations.Count} error(s). Check diagnostic log.";
                foreach (var fail in result.FailedOperations)
                    AppendLog($"Failed {fail.Operation.Kind} {fail.Operation.PackageId}: {fail.ErrorMessage}");
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Batch failed: {ex.Message}";
            AppendLog($"Batch error: {ex.Message}");
        }
        finally
        {
            EndOperation();
        }
    }

    [RelayCommand]
    private async Task SyncCatalogAndCoversAsync()
    {
        if (IsBusy) return;
        BeginOperation("Syncing LeapFrog catalogs and cover images...");
        try
        {
            var ct = _activeOperationCts!.Token;
            var catProgress = new Progress<CatalogSyncProgress>(p =>
            {
                ProgressFraction = p.TotalItems > 0 ? (double)p.CompletedItems / p.TotalItems * 0.5 : 0;
                ProgressLabel = p.Message;
            });

            var synced = await _catalogSync.SyncCatalogsAsync(progress: catProgress, cancellationToken: ct);

            var coverProgress = new Progress<CatalogSyncProgress>(p =>
            {
                ProgressFraction = 0.5 + (p.TotalItems > 0 ? (double)p.CompletedItems / p.TotalItems * 0.5 : 0.5);
                ProgressLabel = p.Message;
            });

            var covers = await _catalogSync.DownloadMissingCoversAsync(progress: coverProgress, cancellationToken: ct);
            await LoadLocalCatalogAsync();
            StatusMessage = $"Catalog sync complete: {synced} books indexed, {covers} cover set(s) downloaded.";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Catalog sync cancelled.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Catalog sync failed: {ex.Message}";
            AppendLog($"Catalog sync error: {ex.Message}");
        }
        finally
        {
            EndOperation();
        }
    }

    [RelayCommand]
    private async Task ImportLeapFrogCacheAsync()
    {
        if (IsBusy) return;
        BeginOperation("Importing cached books from LeapFrog Connect 2...");
        try
        {
            var ct = _activeOperationCts!.Token;
            var imported = await _archive.ImportFromLeapFrogCacheAsync(LeapFrogEndpoints.DefaultWindowsCacheDirectory, ct);
            await LoadLocalCatalogAsync();
            StatusMessage = imported > 0
                ? $"Imported {imported} verified book package(s) from LeapFrog Connect cache."
                : "No new matching packages found in LeapFrog Connect cache (sync catalog first if empty).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Cache import failed: {ex.Message}";
            AppendLog($"Cache import error: {ex.Message}");
        }
        finally
        {
            EndOperation();
        }
    }

    [RelayCommand]
    private async Task SignInAsync()
    {
        if (IsBusy) return;

        var email = LoginEmail.Trim();
        var password = LoginPassword;
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            StatusMessage = "Enter your LeapFrog account email and password.";
            AuthStatusText = StatusMessage;
            return;
        }

        BeginOperation("Signing in to LeapFrog...");
        try
        {
            var ct = _activeOperationCts!.Token;
            var session = await _authClient.SignInAsync(email, password, ct);

            if (RememberCredentials)
            {
                _settings = _settings with
                {
                    SavedLoginEmail = email,
                    ProtectedLoginPassword = AppSettingsStore.ProtectPassword(password)
                };
                PersistSettings();
                HasSavedCredentials = true;
            }
            else
            {
                LoginPassword = string.Empty;
                if (HasSavedCredentials)
                {
                    _settings = _settings with
                    {
                        SavedLoginEmail = null,
                        ProtectedLoginPassword = null
                    };
                    PersistSettings();
                    HasSavedCredentials = false;
                }
            }
            UpdateSettingsStatusTexts();

            IsSignedIn = true;
            SignedInEmail = session.Email;
            AuthStatusText = $"Signed in as {session.Email} · CloudFront download session active";
            StatusMessage = $"Signed in to LeapFrog as {session.Email}. Ready to download missing books.";
            AppendLog($"Signed in to LeapFrog as {session.Email} (CloudFront download cookies acquired).");
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "LeapFrog sign-in cancelled.";
        }
        catch (Exception ex)
        {
            IsSignedIn = false;
            SignedInEmail = string.Empty;
            AuthStatusText = $"Sign-in failed: {ex.Message}";
            StatusMessage = AuthStatusText;
            AppendLog($"LeapFrog sign-in failed: {ex.Message}");
        }
        finally
        {
            EndOperation();
        }
    }

    [RelayCommand]
    private void SignOut()
    {
        _authClient.SignOut();
        IsSignedIn = false;
        SignedInEmail = string.Empty;
        if (!RememberCredentials && !HasSavedCredentials)
            LoginPassword = string.Empty;
        AuthStatusText = "Signed out. Sign in with your LeapFrog account to download books directly.";
        StatusMessage = "Signed out of LeapFrog.";
        AppendLog("Signed out of LeapFrog session.");
    }

    [RelayCommand]
    private async Task ApplyArchiveFolderAsync()
    {
        if (IsBusy) return;

        var rawInput = CustomArchivePathInput.Trim();
        string targetPath;
        try
        {
            targetPath = string.IsNullOrWhiteSpace(rawInput)
                ? DefaultArchiveFolderPath
                : Path.GetFullPath(rawInput);

            Directory.CreateDirectory(targetPath);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Invalid archive folder: {ex.Message}";
            ArchivePathStatusText = StatusMessage;
            AppendLog(StatusMessage);
            return;
        }

        _archive = new LocalBookArchive(targetPath);
        _catalogSync = new CatalogSyncService(_httpClient, _archive);
        OnPropertyChanged(nameof(ArchiveFolderPath));

        _settings = _settings with
        {
            CustomArchiveFolderPath = string.Equals(targetPath, DefaultArchiveFolderPath, StringComparison.OrdinalIgnoreCase)
                ? null
                : targetPath
        };
        PersistSettings();

        CustomArchivePathInput = _archive.ArchiveRootPath;
        UpdateSettingsStatusTexts();

        _localeFiltersInitialized = false;
        await LoadLocalCatalogAsync();
        StatusMessage = $"Archive folder updated to {_archive.ArchiveRootPath}.";
        AppendLog(StatusMessage);
    }

    [RelayCommand]
    private Task ResetArchiveFolderAsync()
    {
        CustomArchivePathInput = DefaultArchiveFolderPath;
        return ApplyArchiveFolderAsync();
    }

    public Task SetArchiveFolderFromPickerAsync(string folderPath)
    {
        CustomArchivePathInput = folderPath;
        return ApplyArchiveFolderAsync();
    }

    [RelayCommand]
    private void SaveCredentials()
    {
        var email = LoginEmail.Trim();
        var password = LoginPassword;
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
        {
            StatusMessage = "Enter both your LeapFrog email and password before saving.";
            SavedCredentialsStatusText = StatusMessage;
            return;
        }

        _settings = _settings with
        {
            SavedLoginEmail = email,
            ProtectedLoginPassword = AppSettingsStore.ProtectPassword(password)
        };
        PersistSettings();

        LoginEmail = email;
        RememberCredentials = true;
        HasSavedCredentials = true;
        UpdateSettingsStatusTexts();
        StatusMessage = "LeapFrog credentials saved securely for auto-fill.";
        AppendLog($"Saved encrypted LeapFrog credentials for {email}.");
    }

    [RelayCommand]
    private void ClearSavedCredentials()
    {
        _settings = _settings with
        {
            SavedLoginEmail = null,
            ProtectedLoginPassword = null
        };
        PersistSettings();

        RememberCredentials = false;
        HasSavedCredentials = false;
        LoginEmail = string.Empty;
        LoginPassword = string.Empty;
        UpdateSettingsStatusTexts();
        StatusMessage = "Saved LeapFrog credentials cleared.";
        AppendLog("Cleared saved LeapFrog credentials.");
    }

    private void PersistSettings()
    {
        try
        {
            _settingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            AppendLog($"Settings save error: {ex.Message}");
        }
    }

    private void UpdateSettingsStatusTexts()
    {
        ArchivePathStatusText = string.Equals(_archive.ArchiveRootPath, DefaultArchiveFolderPath, StringComparison.OrdinalIgnoreCase)
            ? $"Using default folder: {_archive.ArchiveRootPath}"
            : $"Using custom folder: {_archive.ArchiveRootPath}";

        if (HasSavedCredentials)
        {
            var protectionKind = OperatingSystem.IsWindows() ? "Windows DPAPI" : "local AES-GCM";
            SavedCredentialsStatusText = !string.IsNullOrWhiteSpace(_settings.SavedLoginEmail)
                ? $"Saved credentials for {_settings.SavedLoginEmail} (password encrypted with {protectionKind})."
                : $"Saved password stored securely with {protectionKind}.";
        }
        else
        {
            SavedCredentialsStatusText = "No saved LeapFrog credentials.";
        }
    }

    [RelayCommand]
    private async Task DownloadAllMissingBooksAsync()
    {
        if (IsBusy) return;

        if (!_authClient.IsSignedIn)
        {
            StatusMessage = "Sign in to your LeapFrog account in the panel above to download books directly, or use 'Import from LeapFrog Connect Cache'.";
            return;
        }

        BeginOperation("Preparing to download missing .lf2/.lf3 book packages...");
        try
        {
            var ct = _activeOperationCts!.Token;

            if (_allCatalogBooks.Count == 0)
            {
                StatusMessage = "Local catalog is empty — syncing LeapFrog catalogs first...";
                var synced = await _catalogSync.SyncCatalogsAsync(cancellationToken: ct);
                AppendLog($"Auto-synced {synced} catalog book(s) before bulk download.");
                await LoadLocalCatalogAsync();
            }

            var progress = new Progress<PackageDownloadProgress>(p =>
            {
                ProgressFraction = p.TotalPackages > 0 ? (double)p.CompletedPackages / p.TotalPackages : 0;
                ProgressLabel = p.CurrentBytesTotal is > 0
                    ? $"[{p.CompletedPackages}/{p.TotalPackages}] {p.PackageId} ({BookItemViewModel.FormatBytes(p.CurrentBytesDownloaded)} / {BookItemViewModel.FormatBytes(p.CurrentBytesTotal.Value)})"
                    : $"[{p.CompletedPackages}/{p.TotalPackages}] {p.PackageId}";
            });

            var summary = await _catalogSync.DownloadMissingPackagesAsync(
                progress: progress,
                cancellationToken: ct,
                cookieHeaderProvider: async (forceRefresh, token) =>
                {
                    if (forceRefresh)
                        AppendLog("Refreshing LeapFrog download session cookies...");
                    return await _authClient.GetValidCookieHeaderAsync(forceRefresh, token);
                });
            await LoadLocalCatalogAsync();

            if (summary.AuthenticationRequired)
            {
                IsSignedIn = _authClient.IsSignedIn;
                StatusMessage = _authClient.IsSignedIn
                    ? $"Download stopped on repeated HTTP 403 responses ({summary.Downloaded} downloaded, {summary.Failed} failed). Your account may not have entitlement for those packages — check Diagnostics."
                    : "LeapFrog session expired or rejected (HTTP 403). Please sign in again and retry.";
                if (!_authClient.IsSignedIn)
                    AuthStatusText = "Session expired. Please sign in again.";
                AppendLog(StatusMessage);
            }
            else
            {
                StatusMessage = $"Bulk download finished: {summary.Downloaded} downloaded, {summary.Skipped} already local, {summary.Failed} failed.";
            }

            foreach (var err in summary.Errors.Take(20))
                AppendLog($"Download error: {err}");
        }
        catch (OperationCanceledException)
        {
            await LoadLocalCatalogAsync();
            StatusMessage = "Bulk download cancelled (completed files were saved).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Bulk download failed: {ex.Message}";
            AppendLog($"Bulk download error: {ex.Message}");
        }
        finally
        {
            EndOperation();
        }
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsBusy) return;
        BeginOperation("Checking LeapFrog version dictionary for external updates...");
        try
        {
            var ct = _activeOperationCts!.Token;
            var components = await _updateChecker.CheckForUpdatesAsync(ct);
            var latest = LeapFrogUpdateChecker.GetLatestPerComponent(components);

            ExternalUpdates.Clear();
            foreach (var item in latest)
                ExternalUpdates.Add(item);

            UpdateStatusText = $"Checked {DateTime.Now:HH:mm:ss}: found {latest.Count} official component(s).";
            StatusMessage = UpdateStatusText;
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Update check failed: {ex.Message}";
            StatusMessage = UpdateStatusText;
            AppendLog(UpdateStatusText);
        }
        finally
        {
            EndOperation();
        }
    }

    [RelayCommand]
    private void CancelActiveOperation()
    {
        _activeOperationCts?.Cancel();
        StatusMessage = "Cancelling current operation...";
    }

    private void RefreshLibraryFilterOptions()
    {
        _suppressFilterRebuild = true;
        try
        {
            var categories = _allCatalogBooks
                .Select(b => CatalogMetadataHelper.GetCategoryDisplayName(b.SeriesKey, b.SeriesName))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(CatalogMetadataHelper.GetCategorySortOrder)
                .ThenBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var previousCategory = SelectedLibraryCategoryFilter;
            LibraryCategoryFilterOptions.Clear();
            LibraryCategoryFilterOptions.Add(CatalogMetadataHelper.AllCategoriesOption);
            foreach (var category in categories)
                LibraryCategoryFilterOptions.Add(category);

            SelectedLibraryCategoryFilter = LibraryCategoryFilterOptions.Contains(previousCategory)
                ? previousCategory
                : CatalogMetadataHelper.AllCategoriesOption;

            var previousArchiveCategory = SelectedArchiveCategoryFilter;
            ArchiveCategoryFilterOptions.Clear();
            ArchiveCategoryFilterOptions.Add(CatalogMetadataHelper.AllCategoriesOption);
            foreach (var category in categories)
                ArchiveCategoryFilterOptions.Add(category);

            SelectedArchiveCategoryFilter = ArchiveCategoryFilterOptions.Contains(previousArchiveCategory)
                ? previousArchiveCategory
                : CatalogMetadataHelper.AllCategoriesOption;

            var availableLocales = _allCatalogBooks
                .SelectMany(b => b.Locales)
                .Select(CatalogMetadataHelper.NormalizeLocaleCode)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => l!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(CatalogMetadataHelper.GetLocaleSortOrder)
                .ThenBy(l => l, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var previouslySelected = LibraryLocaleFilters
                .Where(f => f.IsSelected)
                .Select(f => f.Code)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var previouslySelectedArchive = ArchiveLocaleFilters
                .Where(f => f.IsSelected)
                .Select(f => f.Code)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var defaultLocale = !_localeFiltersInitialized && availableLocales.Count > 0
                ? CatalogMetadataHelper.ResolveDefaultLocale(availableLocales)
                : null;

            LibraryLocaleFilters.Clear();
            ArchiveLocaleFilters.Clear();
            foreach (var code in availableLocales)
            {
                var displayName = CatalogMetadataHelper.GetLocaleDisplayName(code);
                var isSelected = _localeFiltersInitialized
                    ? previouslySelected.Contains(code)
                    : string.Equals(code, defaultLocale, StringComparison.OrdinalIgnoreCase);

                LibraryLocaleFilters.Add(new LocaleFilterOptionViewModel(
                    code,
                    displayName,
                    isSelected,
                    () =>
                    {
                        if (!_suppressFilterRebuild)
                            RebuildDeviceAndLibraryLists();
                    }));

                // Archive keeps NO default language filter selection so the entire catalog shows by default.
                var archiveSelected = previouslySelectedArchive.Contains(code);
                ArchiveLocaleFilters.Add(new LocaleFilterOptionViewModel(
                    code,
                    displayName,
                    archiveSelected,
                    () =>
                    {
                        if (!_suppressFilterRebuild)
                            RebuildArchiveList();
                    }));
            }

            if (availableLocales.Count > 0)
                _localeFiltersInitialized = true;
        }
        finally
        {
            _suppressFilterRebuild = false;
        }
    }

    private void RebuildDeviceAndLibraryLists()
    {
        var catalogById = _allCatalogBooks.ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);

        DeviceBooks.Clear();
        if (ConnectedDevice is not null)
        {
            var devicePackages = _queue.InstalledPackageIds
                .Select(id => catalogById.TryGetValue(id, out var known)
                    ? known
                    : new BookPackage { Id = id, Family = ConnectedDevice.Family, Title = id })
                .Where(pkg => MatchesSearch(pkg, DeviceSearchText))
                .OrderBy(pkg => CatalogMetadataHelper.GetCategorySortOrder(
                    CatalogMetadataHelper.GetCategoryDisplayName(pkg.SeriesKey, pkg.SeriesName)))
                .ThenBy(pkg => pkg.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(pkg => pkg.Id, StringComparer.OrdinalIgnoreCase);

            foreach (var pkg in devicePackages)
            {
                DeviceBooks.Add(new BookItemViewModel(
                    pkg,
                    isInstalledOnDevice: true,
                    isDevicePaneItem: true,
                    isSelected: _queue.IsQueuedForRemoval(pkg.Id),
                    onSelectionChanged: (item, selected) =>
                    {
                        try { _queue.SetMarkedForRemoval(item.Package, selected); }
                        catch (Exception ex) { AppendLog(ex.Message); }
                    },
                    onOpenDetails: OpenBookDetails));
            }

            DevicePaneHeaderText = $"On Device ({_queue.InstalledPackageIds.Count} installed · check to remove)";
        }
        else
        {
            DevicePaneHeaderText = "On Device (check to remove)";
        }

        CompatibleLibraryBooks.Clear();
        var targetFamily = ConnectedDevice?.Family;
        var hasLocaleFilter = LibraryLocaleFilters.Count > 0;
        var selectedLocales = LibraryLocaleFilters
            .Where(l => l.IsSelected)
            .Select(l => l.Code)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var filterByCategory = !string.IsNullOrWhiteSpace(SelectedLibraryCategoryFilter) &&
                               !string.Equals(SelectedLibraryCategoryFilter, CatalogMetadataHelper.AllCategoriesOption, StringComparison.OrdinalIgnoreCase);

        var libraryPackages = _allCatalogBooks
            .Where(pkg =>
            {
                if (targetFamily.HasValue && pkg.Family != targetFamily.Value)
                    return false;

                if (_queue.InstalledPackageIds.Contains(pkg.Id))
                    return false;

                if (filterByCategory)
                {
                    var pkgCategory = CatalogMetadataHelper.GetCategoryDisplayName(pkg.SeriesKey, pkg.SeriesName);
                    if (!string.Equals(pkgCategory, SelectedLibraryCategoryFilter, StringComparison.OrdinalIgnoreCase))
                        return false;
                }

                if (hasLocaleFilter)
                {
                    if (selectedLocales.Count == 0 || pkg.Locales.Count == 0 || !pkg.Locales.Any(selectedLocales.Contains))
                        return false;
                }

                return MatchesSearch(pkg, LibrarySearchText);
            })
            .OrderBy(pkg => CatalogMetadataHelper.GetCategorySortOrder(
                CatalogMetadataHelper.GetCategoryDisplayName(pkg.SeriesKey, pkg.SeriesName)))
            .ThenBy(pkg => pkg.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pkg => pkg.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var pkg in libraryPackages)
        {
            CompatibleLibraryBooks.Add(new BookItemViewModel(
                pkg,
                isInstalledOnDevice: false,
                isDevicePaneItem: false,
                isSelected: _queue.IsQueuedForInstall(pkg.Id),
                onSelectionChanged: (item, selected) =>
                {
                    try { _queue.SetMarkedForInstall(item.Package, selected); }
                    catch (Exception ex) { AppendLog(ex.Message); }
                },
                onOpenDetails: OpenBookDetails));
        }

        LibraryPaneHeaderText = $"Local Library ({CompatibleLibraryBooks.Count} available · check to install)";
    }

    private void RebuildArchiveList()
    {
        ArchiveBooks.Clear();
        var targetFamily = SelectedArchiveFamilyFilter?.Family;
        var filterByCategory = !string.IsNullOrWhiteSpace(SelectedArchiveCategoryFilter) &&
                               !string.Equals(SelectedArchiveCategoryFilter, CatalogMetadataHelper.AllCategoriesOption, StringComparison.OrdinalIgnoreCase);
        var selectedLocales = ArchiveLocaleFilters
            .Where(l => l.IsSelected)
            .Select(l => l.Code)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var filtered = _allCatalogBooks
            .Where(pkg =>
            {
                if (targetFamily.HasValue && pkg.Family != targetFamily.Value)
                    return false;

                if (filterByCategory)
                {
                    var pkgCategory = CatalogMetadataHelper.GetCategoryDisplayName(pkg.SeriesKey, pkg.SeriesName);
                    if (!string.Equals(pkgCategory, SelectedArchiveCategoryFilter, StringComparison.OrdinalIgnoreCase))
                        return false;
                }

                // When no language checkbox is ticked, show all languages.
                if (selectedLocales.Count > 0 && (pkg.Locales.Count == 0 || !pkg.Locales.Any(selectedLocales.Contains)))
                    return false;

                return MatchesSearch(pkg, ArchiveSearchText);
            })
            .OrderBy(pkg => CatalogMetadataHelper.GetCategorySortOrder(
                CatalogMetadataHelper.GetCategoryDisplayName(pkg.SeriesKey, pkg.SeriesName)))
            .ThenBy(pkg => pkg.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pkg => pkg.Family)
            .ThenBy(pkg => pkg.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var pkg in filtered)
        {
            ArchiveBooks.Add(new BookItemViewModel(
                pkg,
                isInstalledOnDevice: _queue.InstalledPackageIds.Contains(pkg.Id),
                isDevicePaneItem: false,
                onOpenDetails: OpenBookDetails));
        }

        UpdateArchiveStats();
    }

    private void UpdateArchiveStats()
    {
        var downloaded = _allCatalogBooks.Count(b => b.HasLocalPackage && File.Exists(b.LocalFilePath));
        ArchiveStatsText = ArchiveBooks.Count == _allCatalogBooks.Count
            ? $"{_allCatalogBooks.Count} books in catalog · {downloaded} downloaded offline"
            : $"Showing {ArchiveBooks.Count} of {_allCatalogBooks.Count} books · {downloaded} downloaded offline";
    }

    private void RefreshQueueIndicators()
    {
        var projection = _queue.Projection;
        StorageBar.Update(ConnectedDevice, projection);
        CanApplyBatch = !IsBusy && _queue.CanApply;

        if (_queue.TotalQueuedCount == 0)
        {
            QueueSummaryText = "No changes queued. Check books to remove or install.";
        }
        else
        {
            QueueSummaryText =
                $"Removing {_queue.Removals.Count} (−{BookItemViewModel.FormatBytes(projection.WillFreeBytes)})  ·  " +
                $"Installing {_queue.Installs.Count} (+{BookItemViewModel.FormatBytes(projection.WillUseBytes)})  ·  " +
                $"Projected Free: {BookItemViewModel.FormatBytes(projection.ProjectedFreeBytes)}";
        }
    }

    private static bool MatchesSearch(BookPackage pkg, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        var category = CatalogMetadataHelper.GetCategoryDisplayName(pkg.SeriesKey, pkg.SeriesName);
        return pkg.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               pkg.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               pkg.Skills.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               pkg.Family.ToDisplayName().Contains(query, StringComparison.OrdinalIgnoreCase) ||
               pkg.Family.ToPackagePrefix().Contains(query, StringComparison.OrdinalIgnoreCase) ||
               pkg.Locales.Any(l => l.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private void BeginOperation(string message)
    {
        _activeOperationCts?.Dispose();
        _activeOperationCts = new CancellationTokenSource();
        IsBusy = true;
        CanApplyBatch = false;
        ProgressFraction = 0;
        ProgressLabel = message;
        StatusMessage = message;
    }

    private void EndOperation()
    {
        IsBusy = false;
        ProgressFraction = 0;
        ProgressLabel = string.Empty;
        CanApplyBatch = _queue.CanApply;
    }

    private void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        void Add()
        {
            if (DiagnosticLogs.Count >= 200)
                DiagnosticLogs.RemoveAt(0);
            DiagnosticLogs.Add(line);
        }

        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            Add();
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(Add);
    }

    public async ValueTask DisposeAsync()
    {
        _activeOperationCts?.Cancel();
        _activeOperationCts?.Dispose();
        await _transport.DisposeAsync();
        _authClient.Dispose();
        _httpClient.Dispose();
    }
}
