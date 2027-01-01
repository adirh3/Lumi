using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MyLumiChoice(string id, string label, string? detail = null, IBrush? brush = null,
    string? emoji = null, string? meta = null) : ObservableObject, ICompanionChoice
{
    public string Id { get; } = id;
    public string Label { get; } = label;
    public string? Detail { get; } = detail;
    /// <summary>A model's cost, in the quiet trailing column the model sheet gives it.</summary>
    public string? Meta { get; } = meta;
    public IBrush? Brush { get; } = brush;
    public string? Emoji { get; } = emoji;

    /// <summary>The face that is a photo: picking it opens the phone's photo picker.</summary>
    public bool IsPhoto { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsCamera))]
    private IImage? _image;

    [ObservableProperty] private bool _isSelected;

    /// <summary>The photo face before there is a photo: a camera says what it does.</summary>
    public bool ShowsCamera => IsPhoto && Image is null;
    public bool HasDetail => !string.IsNullOrEmpty(Detail);
    public bool HasMeta => !string.IsNullOrEmpty(Meta);
}

/// <summary>
/// My Lumi's setup on the PC: a copy of its face, name, manner and model to change, in the phone's sheet or, in a
/// desktop's window, the desktop's dialog. Only what changed is sent, so the PC keeps anything this copy left alone.
/// </summary>
public sealed partial class MyLumiSetupDraft : ObservableObject, ICompanionSetup, ICompanionProfile, IDisposable
{
    private readonly MobileShellViewModel _shell;
    private readonly RemoteMyLumiSettings _saved;
    private readonly IReadOnlyList<MyLumiChoice> _models;
    private readonly MyLumiChoice _markFace;
    private readonly MyLumiChoice _photoFace;
    private byte[]? _newPhoto;
    private Bitmap? _photo;
    private bool _pickedGlyph;
    private string? _glyph;
    private string _color;
    private string _manner;
    private string _model;

    public MyLumiSetupDraft(MobileShellViewModel shell, RemoteMyLumiSettings saved, Bitmap? photo, IReadOnlyList<MyLumiChoice> models)
    {
        _shell = shell;
        _shell.PropertyChanged += OnShellPropertyChanged;
        _saved = saved;
        _photo = photo;
        _models = models;
        _name = string.IsNullOrWhiteSpace(saved.Profile.Name) ? "Lumi" : saved.Profile.Name;
        _glyph = saved.Profile.Glyph;
        _color = SavedColor;
        _manner = SavedManner;
        _model = saved.Model ?? "";
        _markFace = new MyLumiChoice("", Strings.Get("MyLumi_SetupMark")) { Image = LumiAppIcon.Image };
        _photoFace = new MyLumiChoice("photo", Strings.Get("MyLumi_SetupPhoto")) { IsPhoto = true };
        Glyphs = RemoteCompanionProfile.Glyphs.Select(glyph => new MyLumiChoice(glyph, glyph, emoji: glyph)).ToArray();
        Faces = [_markFace, _photoFace, .. Glyphs];
        UpdateChoices();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    [NotifyPropertyChangedFor(nameof(Sample))]
    [NotifyPropertyChangedFor(nameof(AbilitiesTitle))]
    [NotifyPropertyChangedFor(nameof(MannerTitle))]
    [NotifyPropertyChangedFor(nameof(ModelDescription))]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    [NotifyPropertyChangedFor(nameof(ShowsSave))]
    private string _name;

    [ObservableProperty] private bool _showsModels;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Models))]
    [NotifyPropertyChangedFor(nameof(HasNoMatchingModels))]
    private string _modelSearch = "";

    /// <summary>What the sheet also shows of the open chat, and turning My Lumi off.</summary>
    public MobileShellViewModel Shell => _shell;
    public IContextWindow? ChatUsage => _shell.ShowsMyLumiChatState ? _shell.Chat.Header : null;
    public bool IsSetupOpen => _shell.IsMyLumiSetupOpen;
    public bool IsEditing => _saved.IsEnabled;
    public bool CanChangeSetup => _shell.CanChangeMyLumiDraft;
    public bool CanConfirmSetup => _shell.CanEditMyLumi;
    public string SetupError => _shell.MyLumiError;
    public string SetupHeadline => Strings.Get(IsEditing ? "MyLumi_SetupEditTitle" : "MyLumi_SetupHeadline");
    public string SetupSubtitle => Strings.Get(IsEditing ? "MyLumi_SetupEditSubtitle" : "MyLumi_SetupSubtitle");
    public string SetupCancelLabel => Strings.Get(IsEditing ? "Cancel" : "MyLumi_SetupLater");
    public string SetupConfirmLabel => _shell.MyLumiSaveLabel;
    public string AbilitiesTitle => Strings.Get("MyLumi_SetupAbilitiesTitle", DisplayName);
    public ICommand CancelSetupCommand => _shell.CloseMyLumiSetupCommand;
    public ICommand ConfirmSetupCommand => _shell.SaveMyLumiCommand;
    ICompanionProfile ICompanionSetup.Draft => this;
    IReadOnlyList<ICompanionChoice> ICompanionSetup.Glyphs => Glyphs;
    IReadOnlyList<ICompanionChoice> ICompanionSetup.Colors => Colors;
    IReadOnlyList<ICompanionChoice> ICompanionSetup.Personalities => Personalities;
    ICommand ICompanionSetup.UseMarkCommand => UseMarkCommand;
    ICommand ICompanionSetup.ChooseGlyphCommand => ChooseFaceCommand;
    ICommand ICompanionSetup.ChooseColorCommand => ChooseColorCommand;
    ICommand ICompanionSetup.ChoosePersonalityCommand => ChoosePersonalityCommand;

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "Lumi" : Name.Trim();
    public string? Glyph => _photo is null ? _glyph : null;
    public bool UsesGlyph => _photo is null && !string.IsNullOrEmpty(_glyph);
    public bool UsesMark => _photo is null && string.IsNullOrEmpty(_glyph);
    public bool HasImage => _photo is not null;
    public IImage? Image => _photo;

    /// <summary>What the sheet's one avatar draws: the photo, Lumi's mark, or nothing under an emoji.</summary>
    public IImage? AvatarImage => _photo ?? (UsesMark ? LumiAppIcon.Image : null);
    public CompanionColor AvatarColor => CompanionFace.Colors.FirstOrDefault(color => color.Id == _color) ?? CompanionFace.Colors[0];
    public IBrush AvatarBackground => AvatarColor.Brush;
    public string PersonalityTitle => ChosenManner.Label;
    public string PersonalityEmoji => ChosenManner.Emoji ?? "";
    private MyLumiChoice ChosenManner => Personalities.FirstOrDefault(choice => choice.Id == _manner) ?? Personalities[0];
    public string Sample => Strings.Get("MyLumi_Sample" + CompanionFace.MannerResourceSuffix(_manner), DisplayName);
    public string MannerTitle => Strings.Get("CompanionTalksLabel", DisplayName);
    public string ModelDescription => Strings.Get("CompanionModelDescription", DisplayName);

    /// <summary>The model it talks on; the default model also says which model that is now.</summary>
    public string ModelSummary => _models.FirstOrDefault(choice => choice.Id == _model) is not { } choice
        ? Strings.Get("ChatDefaultsUnavailable")
        : choice.Id.Length == 0 && choice.HasDetail ? $"{choice.Label} · {choice.Detail}" : choice.Label;

    /// <summary>Lumi's mark, a photo, then the emoji faces.</summary>
    public IReadOnlyList<MyLumiChoice> Faces { get; }
    public IReadOnlyList<MyLumiChoice> Glyphs { get; }

    public IReadOnlyList<MyLumiChoice> Colors { get; } = CompanionFace.Colors
        .Select(color => new MyLumiChoice(color.Id, Strings.Get("CompanionColor_" + color.Id), brush: color.Brush)).ToArray();

    public IReadOnlyList<MyLumiChoice> Personalities { get; } =
        new[] { ("warm", "🤗"), ("playful", "😜"), ("crisp", "⚡"), ("professional", "💼") }
            .Select(manner =>
            {
                var key = "MyLumi_Personality" + CompanionFace.MannerResourceSuffix(manner.Item1);
                return new MyLumiChoice(manner.Item1, Strings.Get(key), Strings.Get(key + "Desc"), emoji: manner.Item2);
            }).ToArray();

    public IReadOnlyList<MyLumiChoice> Models => string.IsNullOrWhiteSpace(ModelSearch) ? _models :
        _models.Where(choice => choice.Label.Contains(ModelSearch.Trim(), StringComparison.CurrentCultureIgnoreCase) ||
            choice.Detail?.Contains(ModelSearch.Trim(), StringComparison.CurrentCultureIgnoreCase) == true).ToArray();
    public bool HasNoMatchingModels => Models.Count == 0;

    /// <summary>The model as the desktop's dialog picks it, from a list of its own.</summary>
    public MyLumiChoice? SelectedModel
    {
        get => _models.FirstOrDefault(choice => choice.Id == _model);
        set
        {
            if (value is not null && value.Id != _model)
                ChooseModel(value);
        }
    }

    /// <summary>Something differs from what the PC has.</summary>
    public bool HasChanges => NameChanged || ColorChanged || MannerChanged || ModelChanged || _newPhoto is not null || GlyphChanged;

    /// <summary>Meeting it always ends in hello; an edit offers Save once something changed.</summary>
    public bool ShowsSave => !IsEditing || HasChanges;

    private string SavedColor => _saved.Profile.ColorId ?? RemoteCompanionProfile.Colors[0].Id;
    private string SavedManner => _saved.Profile.Personality ?? "warm";
    private bool NameChanged => DisplayName != _saved.Profile.Name;
    private bool ColorChanged => _color != SavedColor;
    private bool MannerChanged => _manner != SavedManner;
    private bool ModelChanged => _model != (_saved.Model ?? "");
    private bool GlyphChanged => _pickedGlyph && (_saved.Photo is not null || _glyph != _saved.Profile.Glyph);

    /// <summary>Lumi's mark or an emoji; a photo comes from <see cref="PickPhotoAsync"/>.</summary>
    [RelayCommand]
    private void ChooseFace(MyLumiChoice choice)
    {
        if (!choice.IsPhoto)
            SetGlyph(string.IsNullOrEmpty(choice.Emoji) ? null : choice.Emoji);
    }

    [RelayCommand]
    private void UseMark() => SetGlyph(null);

    /// <summary>The photo picker is the view's, since only a view reaches it.</summary>
    public async Task PickPhotoAsync(Func<Task<IStorageFile?>> pick)
    {
        IStorageFile? photo = null;
        try
        {
            await _shell.PickMyLumiPhotoAsync(async () =>
            {
                photo = await pick();
                return photo is null ? null : await photo.OpenReadAsync();
            });
        }
        finally
        {
            photo?.Dispose();
        }
    }

    private void SetGlyph(string? glyph)
    {
        var previous = _photo;
        _photo = null;
        _newPhoto = null;
        _glyph = glyph;
        _pickedGlyph = true;
        NotifyFaceChanged();
        previous?.Dispose();
    }

    internal void SetPhoto(byte[] bytes, Bitmap bitmap)
    {
        var previous = _photo;
        _photo = bitmap;
        _newPhoto = bytes;
        NotifyFaceChanged();
        previous?.Dispose();
    }

    [RelayCommand]
    private void ChooseColor(MyLumiChoice choice)
    {
        _color = choice.Id;
        NotifyFaceChanged();
    }

    [RelayCommand]
    private void ChoosePersonality(MyLumiChoice choice)
    {
        _manner = choice.Id;
        UpdateChoices();
        OnPropertyChanged(nameof(PersonalityTitle));
        OnPropertyChanged(nameof(PersonalityEmoji));
        OnPropertyChanged(nameof(Sample));
        NotifyChanges();
    }

    [RelayCommand]
    private void OpenModels()
    {
        ModelSearch = "";
        ShowsModels = true;
    }

    [RelayCommand]
    private void CloseModels() => ShowsModels = false;

    [RelayCommand]
    private void ChooseModel(MyLumiChoice choice)
    {
        _model = choice.Id;
        UpdateChoices();
        OnPropertyChanged(nameof(ModelSummary));
        OnPropertyChanged(nameof(SelectedModel));
        NotifyChanges();
        ShowsModels = false;
    }

    private void NotifyFaceChanged()
    {
        UpdateChoices();
        OnPropertyChanged(nameof(UsesGlyph));
        OnPropertyChanged(nameof(UsesMark));
        OnPropertyChanged(nameof(HasImage));
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(Image));
        OnPropertyChanged(nameof(AvatarImage));
        OnPropertyChanged(nameof(AvatarColor));
        OnPropertyChanged(nameof(AvatarBackground));
        NotifyChanges();
    }

    private void NotifyChanges()
    {
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(ShowsSave));
    }

    private void UpdateChoices()
    {
        _markFace.IsSelected = UsesMark;
        _photoFace.IsSelected = HasImage;
        _photoFace.Image = _photo;
        foreach (var face in Glyphs)
            face.IsSelected = UsesGlyph && face.Id == _glyph;
        foreach (var choice in Colors)
            choice.IsSelected = choice.Id == _color;
        foreach (var choice in Personalities)
            choice.IsSelected = choice.Id == _manner;
        foreach (var choice in _models)
            choice.IsSelected = choice.Id == _model;
    }

    internal RemoteCommand BuildSave()
    {
        var command = new RemoteCommand(RemoteProtocol.Actions.ConfigureMyLumi).With("operation",
            IsEditing ? RemoteProtocol.MyLumiOperations.Edit : RemoteProtocol.MyLumiOperations.Meet);
        if (NameChanged)
            command.With("name", DisplayName);
        if (ColorChanged)
            command.With("color", _color);
        if (MannerChanged)
            command.With("manner", _manner);
        if (ModelChanged)
            command.With("model", _model);
        if (_newPhoto is not null)
            command.With("photo", Convert.ToBase64String(_newPhoto));
        else if (GlyphChanged)
            command.With("glyph", _glyph ?? "");
        return command;
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MobileShellViewModel.ShowsMyLumiChatState):
                OnPropertyChanged(nameof(ChatUsage));
                break;
            case nameof(MobileShellViewModel.IsMyLumiSetupOpen):
                OnPropertyChanged(nameof(IsSetupOpen));
                break;
            case nameof(MobileShellViewModel.MyLumiSaveLabel):
                OnPropertyChanged(nameof(SetupConfirmLabel));
                break;
            case nameof(MobileShellViewModel.MyLumiError):
                OnPropertyChanged(nameof(SetupError));
                break;
            case nameof(MobileShellViewModel.CanChangeMyLumiDraft):
                OnPropertyChanged(nameof(CanChangeSetup));
                break;
            case nameof(MobileShellViewModel.CanEditMyLumi):
                OnPropertyChanged(nameof(CanConfirmSetup));
                break;
        }
    }

    public void Dispose()
    {
        _shell.PropertyChanged -= OnShellPropertyChanged;
        _photoFace.Image = null;
        _photo?.Dispose();
        _photo = null;
    }
}
