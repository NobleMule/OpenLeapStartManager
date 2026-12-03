using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using OpenLeapStartManager.App.ViewModels;
using OpenLeapStartManager.Core.Services;

namespace OpenLeapStartManager.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public static void ApplyTheme(AppThemePreference theme)
    {
        if (Current is null)
            return;

        Current.RequestedThemeVariant = theme switch
        {
            AppThemePreference.Light => ThemeVariant.Light,
            AppThemePreference.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settingsStore = new AppSettingsStore();
            var initialSettings = settingsStore.Load();
            ApplyTheme(initialSettings.Theme);

            var viewModel = new MainWindowViewModel(
                settingsStore: settingsStore,
                onThemeChanged: ApplyTheme);

            desktop.MainWindow = new MainWindow
            {
                DataContext = viewModel
            };

            desktop.ShutdownRequested += async (_, _) =>
            {
                await viewModel.DisposeAsync();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
