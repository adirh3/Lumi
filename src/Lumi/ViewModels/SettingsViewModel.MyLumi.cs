using CommunityToolkit.Mvvm.Input;

namespace Lumi.ViewModels;

/// <summary>Settings → Profile → My Lumi: who the companion is, the model it talks on, turning it on or off.</summary>
public partial class SettingsViewModel
{
    private MyLumiViewModel? _myLumi;

    /// <summary>The window's My Lumi, which owns its setup sheet and its chat.</summary>
    public MyLumiViewModel? MyLumi
    {
        get => _myLumi;
        set => SetProperty(ref _myLumi, value);
    }

    /// <summary>The model My Lumi talks on: the default chat model until one is chosen for it.</summary>
    public string MyLumiModel
    {
        get => string.IsNullOrWhiteSpace(_dataStore.Data.Settings.MyLumi.Model)
            ? PreferredModel
            : _dataStore.Data.Settings.MyLumi.Model!;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || value == MyLumiModel)
                return;

            _dataStore.Data.Settings.MyLumi.Model = value;
            Save();
            NotifyMyLumiModelChanged();
            MyLumi?.ApplyModel();
        }
    }

    public bool IsMyLumiModelModified => !string.IsNullOrWhiteSpace(_dataStore.Data.Settings.MyLumi.Model);

    [RelayCommand]
    private void RevertMyLumiModel()
    {
        if (!IsMyLumiModelModified)
            return;

        _dataStore.Data.Settings.MyLumi.Model = null;
        Save();
        NotifyMyLumiModelChanged();
        MyLumi?.ApplyModel();
    }

    internal void NotifyMyLumiModelChanged()
    {
        OnPropertyChanged(nameof(MyLumiModel));
        OnPropertyChanged(nameof(IsMyLumiModelModified));
    }
}
