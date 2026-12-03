using CommunityToolkit.Mvvm.ComponentModel;
using OpenLeapStartManager.Core.Models;
using OpenLeapStartManager.Core.Services;

namespace OpenLeapStartManager.App.ViewModels;

public sealed record FamilyFilterOption(string DisplayName, DeviceFamily? Family)
{
    public override string ToString() => DisplayName;
}

public sealed record ThemeOption(string DisplayName, AppThemePreference Theme)
{
    public override string ToString() => DisplayName;
}

public sealed partial class LocaleFilterOptionViewModel : ObservableObject
{
    private readonly Action _onChanged;

    public string Code { get; }
    public string DisplayName { get; }

    [ObservableProperty]
    private bool _isSelected;

    public LocaleFilterOptionViewModel(string code, string displayName, bool isSelected, Action onChanged)
    {
        Code = code;
        DisplayName = displayName;
        _isSelected = isSelected;
        _onChanged = onChanged;
    }

    partial void OnIsSelectedChanged(bool value) => _onChanged();
}
