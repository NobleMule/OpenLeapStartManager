using CommunityToolkit.Mvvm.ComponentModel;

namespace OpenLeapStartManager.App.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    [ObservableProperty]
    private string _statusMessage = "No LeapStart device connected. Ready for Phase 2–5 integration.";
}
