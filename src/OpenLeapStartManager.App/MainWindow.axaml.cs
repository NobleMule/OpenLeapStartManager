using Avalonia.Controls;
using Avalonia.Input;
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
}
