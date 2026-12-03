using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using OpenLeapStartManager.App.ViewModels;

namespace OpenLeapStartManager.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void OnModalBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender) && DataContext is MainWindowViewModel vm)
        {
            vm.CloseBookDetailsCommand.Execute(null);
        }
    }

    private async void OnBrowseArchiveFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Offline Book Archive Folder",
            AllowMultiple = false
        });

        if (folders.Count > 0 &&
            folders[0].TryGetLocalPath() is { } localPath &&
            !string.IsNullOrWhiteSpace(localPath))
        {
            await vm.SetArchiveFolderFromPickerAsync(localPath);
        }
    }
}
