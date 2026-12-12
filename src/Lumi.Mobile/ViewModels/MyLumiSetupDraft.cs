using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MyLumiChoice(string id, string label, string? detail = null, IBrush? brush = null,
    string? glyph = null, string? meta = null) : ObservableObject
{
    public string Id { get; } = id;
    public string Label { get; } = label;
    public string? Detail { get; } = detail;
    /// <summary>A model's cost, in the quiet trailing column the model sheet gives it.</summary>
    public string? Meta { get; } = meta;
    public IBrush? Brush { get; } = brush;
    public string? Glyph { get; } = glyph;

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
/// My Lumi's sheet edits a copy of its face, name, manner and model. Only what changed is sent, so the PC keeps
/// anything this copy left alone.
/// </summary>
public sealed partial class MyLumiSetupDraft : ObservableObject, IDisposable
{
    private readonly RemoteMyLumiSettings _saved;
    private readonly IReadOnlyList<MyLumiChoice> _models;
    private readonly MyLumiChoice _markFace;
    private readonly MyLumiChoice _photoFace;
    private readonly IReadOnlyList<MyLumiChoice> _glyphFaces;
    private byte[]? _newPhoto;
    private Bitmap? _photo;
    private bool _pickedGlyph;
    private string? _glyph;
    private string _color;
    private string _manner;
    private string _model;

    public MyLumiSetupDraft(RemoteMyLumiSettings saved, Bitmap? photo, IReadOnlyList<MyLumiChoice> models)
    {
        _saved = saved;
        _photo = photo;
        _models = models;
        _name = string.IsNullOrWhiteSpace(saved.Profile.Name) ? "Lumi" : saved.Profile.Name;
        _glyph = saved.Profile.Glyph;
        _color = SavedColor;
        _manner = SavedManner;
        _model = saved.Model ?? "";
        _markFace = new MyLumiChoice("", Strings.Get("CompanionUseMark")) { Image = LumiAppIcon.Image };
        _photoFace = new MyLumiChoice("photo", Strings.Get("CompanionChoosePhoto")) { IsPhoto = true };
        _glyphFaces = RemoteCompanionProfile.Glyphs.Select(glyph => new MyLumiChoice(glyph, glyph, glyph: glyph)).ToArray();
        Faces = [_markFace, _photoFace, .. _glyphFaces];
        UpdateChoices();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    [NotifyPropertyChangedFor(nameof(Sample))]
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

    public bool IsEditing => _saved.IsEnabled;
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "Lumi" : Name.Trim();
    public string? Glyph => _photo is null ? _glyph : null;
    public bool UsesEmoji => _photo is null && !string.IsNullOrEmpty(_glyph);
    public bool UsesMark => _photo is null && string.IsNullOrEmpty(_glyph);
    public bool UsesPhoto => _photo is not null;
    public IImage? AvatarImage => _photo ?? (UsesMark ? LumiAppIcon.Image : null);
    public IBrush AvatarBackground => Colors.FirstOrDefault(choice => choice.Id == _color)?.Brush ?? Colors[0].Brush!;

    /// <summary>The light its face floats in: its own colour, or Lumi's behind the mark and a photo.</summary>
    public IBrush GlowBrush
    {
        get
        {
            var colors = RemoteCompanionProfile.Colors;
            var color = UsesEmoji ? colors.FirstOrDefault(candidate => candidate.Id == _color) ?? colors[0] : colors[0];
            var from = Color.Parse(color.From);
            var to = Color.Parse(color.To);
            return new RadialGradientBrush
            {
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(0x5C, from.R, from.G, from.B), 0),
                    new GradientStop(Color.FromArgb(0x24, to.R, to.G, to.B), 0.55),
                    new GradientStop(Color.FromArgb(0, to.R, to.G, to.B), 1)
                ]
            };
        }
    }

    public string Sample => Strings.Get("CompanionSample" + CompanionFace.MannerResourceSuffix(_manner), DisplayName);
    public string MannerTitle => Strings.Get("CompanionTalksLabel", DisplayName);
    public string ModelDescription => Strings.Get("CompanionModelDescription", DisplayName);

    /// <summary>The model it talks on; the default model also says which model that is now.</summary>
    public string ModelSummary => _models.FirstOrDefault(choice => choice.Id == _model) is not { } choice
        ? Strings.Get("ChatDefaultsUnavailable")
        : choice.Id.Length == 0 && choice.HasDetail ? $"{choice.Label} · {choice.Detail}" : choice.Label;

    /// <summary>Lumi's mark, a photo, then the emoji faces.</summary>
    public IReadOnlyList<MyLumiChoice> Faces { get; }

    public IReadOnlyList<MyLumiChoice> Colors { get; } = RemoteCompanionProfile.Colors
        .Select(color => new MyLumiChoice(color.Id, Strings.Get("CompanionColor_" + color.Id),
            brush: CompanionFace.From(new RemoteCompanionProfile { ColorId = color.Id }).Background)).ToArray();

    public IReadOnlyList<MyLumiChoice> Manners { get; } =
        new[] { ("warm", "🤗"), ("playful", "😜"), ("crisp", "⚡"), ("professional", "💼") }
            .Select(manner =>
            {
                var key = "CompanionManner" + CompanionFace.MannerResourceSuffix(manner.Item1);
                return new MyLumiChoice(manner.Item1, Strings.Get(key), Strings.Get(key + "Desc"), glyph: manner.Item2);
            }).ToArray();

    public IReadOnlyList<MyLumiChoice> Models => string.IsNullOrWhiteSpace(ModelSearch) ? _models :
        _models.Where(choice => choice.Label.Contains(ModelSearch.Trim(), StringComparison.CurrentCultureIgnoreCase) ||
            choice.Detail?.Contains(ModelSearch.Trim(), StringComparison.CurrentCultureIgnoreCase) == true).ToArray();
    public bool HasNoMatchingModels => Models.Count == 0;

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

    /// <summary>Lumi's mark or an emoji; the photo face is the view's, since only it reaches the photo picker.</summary>
    [RelayCommand]
    private void ChooseFace(MyLumiChoice choice)
    {
        if (!choice.IsPhoto)
            SetGlyph(string.IsNullOrEmpty(choice.Glyph) ? null : choice.Glyph);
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
    private void ChooseManner(MyLumiChoice choice)
    {
        _manner = choice.Id;
        UpdateChoices();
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
        NotifyChanges();
        ShowsModels = false;
    }

    private void NotifyFaceChanged()
    {
        UpdateChoices();
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(AvatarImage));
        OnPropertyChanged(nameof(AvatarBackground));
        OnPropertyChanged(nameof(GlowBrush));
        OnPropertyChanged(nameof(UsesEmoji));
        OnPropertyChanged(nameof(UsesMark));
        OnPropertyChanged(nameof(UsesPhoto));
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
        _photoFace.IsSelected = UsesPhoto;
        _photoFace.Image = _photo;
        foreach (var face in _glyphFaces)
            face.IsSelected = UsesEmoji && face.Id == _glyph;
        foreach (var choice in Colors)
            choice.IsSelected = choice.Id == _color;
        foreach (var choice in Manners)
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

    public void Dispose()
    {
        _photoFace.Image = null;
        _photo?.Dispose();
        _photo = null;
    }
}
