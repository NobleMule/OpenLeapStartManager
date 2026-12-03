using OpenLeapStartManager.Core.Services;

namespace OpenLeapStartManager.Tests;

public class AppSettingsStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "olsm-settings-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsThemeArchivePathAndEncryptedCredentials()
    {
        var settingsPath = Path.Combine(_tempRoot, "nested", "settings.json");
        var store = new AppSettingsStore(settingsPath);
        const string secretPassword = "CorrectHorseBatteryStaple!99";

        var saved = new AppSettings
        {
            Theme = AppThemePreference.Light,
            CustomArchiveFolderPath = Path.Combine(_tempRoot, "CustomLibrary"),
            SavedLoginEmail = "reader@example.com",
            ProtectedLoginPassword = AppSettingsStore.ProtectPassword(secretPassword)
        };

        store.Save(saved);

        Assert.True(File.Exists(settingsPath));
        var rawJson = File.ReadAllText(settingsPath);
        Assert.DoesNotContain(secretPassword, rawJson, StringComparison.Ordinal);

        var loaded = store.Load();
        Assert.Equal(AppThemePreference.Light, loaded.Theme);
        Assert.Equal(saved.CustomArchiveFolderPath, loaded.CustomArchiveFolderPath);
        Assert.Equal("reader@example.com", loaded.SavedLoginEmail);
        Assert.Equal(secretPassword, AppSettingsStore.UnprotectPassword(loaded.ProtectedLoginPassword));
    }

    [Fact]
    public void Load_ReturnsDefaultsWhenFileMissingOrCorrupt()
    {
        var missingStore = new AppSettingsStore(Path.Combine(_tempRoot, "missing.json"));
        var fromMissing = missingStore.Load();
        Assert.Equal(AppThemePreference.System, fromMissing.Theme);
        Assert.Null(fromMissing.CustomArchiveFolderPath);
        Assert.Null(fromMissing.SavedLoginEmail);
        Assert.Null(fromMissing.ProtectedLoginPassword);

        Directory.CreateDirectory(_tempRoot);
        var corruptPath = Path.Combine(_tempRoot, "corrupt.json");
        File.WriteAllText(corruptPath, "{ not valid json !!!");

        var corruptStore = new AppSettingsStore(corruptPath);
        var fromCorrupt = corruptStore.Load();
        Assert.Equal(AppThemePreference.System, fromCorrupt.Theme);
        Assert.Null(fromCorrupt.SavedLoginEmail);
    }

    [Fact]
    public void ProtectAndUnprotectPassword_HandlesBlankAndTamperedPayloads()
    {
        Assert.Null(AppSettingsStore.ProtectPassword(null));
        Assert.Null(AppSettingsStore.ProtectPassword(string.Empty));
        Assert.Null(AppSettingsStore.UnprotectPassword(null));
        Assert.Null(AppSettingsStore.UnprotectPassword("   "));

        var protectedPw = AppSettingsStore.ProtectPassword("MySecret!123");
        Assert.NotNull(protectedPw);
        if (OperatingSystem.IsWindows())
        {
            Assert.StartsWith("dpapi:", protectedPw, StringComparison.Ordinal);
        }
        else
        {
            Assert.StartsWith("aes:", protectedPw, StringComparison.Ordinal);
        }

        Assert.Equal("MySecret!123", AppSettingsStore.UnprotectPassword(protectedPw));
        Assert.Null(AppSettingsStore.UnprotectPassword("dpapi:not_valid_base64!!!"));
        Assert.Null(AppSettingsStore.UnprotectPassword("unknownprefix:AAAA"));
    }
}
