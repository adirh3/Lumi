using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services.MyLumi;

namespace Lumi.ViewModels;

/// <summary>A colour an emoji face can sit on.</summary>
public sealed record MyLumiAvatarColor(string Id, Color From, Color To)
{
    public IBrush Brush { get; } = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops = [new GradientStop(From, 0), new GradientStop(To, 1)],
    };
}

/// <summary>A way the companion can talk, as the setup and Settings offer it, with an emoji that shows it at a glance.</summary>
public sealed record MyLumiPersonality(string Id, string Title, string Description, string Sample, string Emoji);

/// <summary>One option on the setup sheet (a face, a colour, a manner), lit while it is the chosen one.</summary>
public sealed partial class MyLumiChoice : ObservableObject
{
    public MyLumiChoice(string id, string label, string? detail = null, IBrush? brush = null, string? emoji = null)
    {
        Id = id;
        Label = label;
        Detail = detail;
        Brush = brush;
        Emoji = emoji;
    }

    public string Id { get; }
    public string Label { get; }
    public string? Detail { get; }
    public IBrush? Brush { get; }
    public string? Emoji { get; }

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// Who My Lumi is to look at: its name, its face (Lumi's mark, an emoji on a colour, or a photo) and its
/// manner. The sidebar row, the chat header, Settings and the setup sheet all show the same profile.
/// </summary>
public sealed partial class MyLumiProfile : ObservableObject
{
    /// <summary>The companion as the user set it up; every window and chat surface shows this one.</summary>
    public static MyLumiProfile Current { get; } = new();

    // The phone draws the same colours, so they live with the remote protocol.
    public static IReadOnlyList<MyLumiAvatarColor> Colors { get; } = Lumi.Remote.Protocol.RemoteCompanionProfile.Colors
        .Select(static color => new MyLumiAvatarColor(color.Id, Color.Parse(color.From), Color.Parse(color.To)))
        .ToArray();

    public static IReadOnlyList<string> Glyphs { get; } =
        RemoteCompanionProfile.Glyphs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    [NotifyPropertyChangedFor(nameof(Initial))]
    [NotifyPropertyChangedFor(nameof(Sample))]
    private string _name = MyLumiSettings.DefaultName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesMark))]
    [NotifyPropertyChangedFor(nameof(UsesGlyph))]
    private string _glyph = MyLumiSettings.AvatarMark;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvatarBackground))]
    [NotifyPropertyChangedFor(nameof(AvatarColor))]
    private string _colorId = "violet";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Image))]
    [NotifyPropertyChangedFor(nameof(UsesMark))]
    [NotifyPropertyChangedFor(nameof(UsesGlyph))]
    [NotifyPropertyChangedFor(nameof(HasImage))]
    private string? _imagePath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PersonalityTitle))]
    [NotifyPropertyChangedFor(nameof(PersonalityEmoji))]
    [NotifyPropertyChangedFor(nameof(Sample))]
    private string _personality = MyLumiSettings.PersonalityWarm;

    private string? _loadedImagePath;
    private Bitmap? _image;
    private string? _thumbnailPath;
    private byte[]? _thumbnail;

    internal byte[]? RemoteThumbnail
    {
        get
        {
            if (string.Equals(_thumbnailPath, ImagePath, StringComparison.Ordinal))
                return _thumbnail;

            _thumbnailPath = ImagePath;
            _thumbnail = null;
            if (!string.IsNullOrWhiteSpace(ImagePath))
            {
                try
                {
                    using var input = File.OpenRead(ImagePath);
                    if (input.Length <= MyLumiPhoto.SourceBytesLimit)
                        _thumbnail = MyLumiPhoto.CreateThumbnail(input);
                    if (_thumbnail is null)
                        System.Diagnostics.Trace.TraceWarning("[My Lumi] Photo could not be resized for mobile.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    System.Diagnostics.Trace.TraceWarning($"[My Lumi] Photo could not be read for mobile: {ex.Message}");
                }
            }
            return _thumbnail;
        }
    }

    /// <summary>The name, or Lumi's when the user cleared it.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? MyLumiSettings.DefaultName : Name.Trim();

    public string Initial => DisplayName[..1].ToUpperInvariant();

    /// <summary>The face is Lumi's own mark, drawn in the accent.</summary>
    public bool UsesMark => Image is null && string.IsNullOrEmpty(Glyph);

    public bool UsesGlyph => Image is null && !string.IsNullOrEmpty(Glyph);

    public bool HasImage => Image is not null;

    public IBrush AvatarBackground => AvatarColor.Brush;

    /// <summary>The colour an emoji face sits on.</summary>
    public MyLumiAvatarColor AvatarColor => Colors.FirstOrDefault(color => color.Id == ColorId) ?? Colors[0];

    /// <summary>The photo the user chose, while its file can be read.</summary>
    public Bitmap? Image
    {
        get
        {
            if (string.Equals(_loadedImagePath, ImagePath, StringComparison.Ordinal))
                return _image;

            _loadedImagePath = ImagePath;
            _image = null;
            if (!string.IsNullOrWhiteSpace(ImagePath) && File.Exists(ImagePath))
            {
                try
                {
                    using var stream = File.OpenRead(ImagePath);
                    _image = Bitmap.DecodeToWidth(stream, 256, BitmapInterpolationMode.HighQuality);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    _image = null;
                }
            }

            return _image;
        }
    }

    public static IReadOnlyList<MyLumiPersonality> Personalities { get; } =
    [
        new(MyLumiSettings.PersonalityWarm, Loc.MyLumi_PersonalityWarm, Loc.MyLumi_PersonalityWarmDesc, Loc.MyLumi_SampleWarm, "🤗"),
        new(MyLumiSettings.PersonalityPlayful, Loc.MyLumi_PersonalityPlayful, Loc.MyLumi_PersonalityPlayfulDesc, Loc.MyLumi_SamplePlayful, "😜"),
        new(MyLumiSettings.PersonalityCrisp, Loc.MyLumi_PersonalityCrisp, Loc.MyLumi_PersonalityCrispDesc, Loc.MyLumi_SampleCrisp, "⚡"),
        new(MyLumiSettings.PersonalityProfessional, Loc.MyLumi_PersonalityProfessional, Loc.MyLumi_PersonalityProfessionalDesc, Loc.MyLumi_SampleProfessional, "💼"),
    ];

    public string PersonalityTitle => FindPersonality(Personality).Title;

    public string PersonalityEmoji => FindPersonality(Personality).Emoji;

    /// <summary>How the companion's first words would read in its manner, for the setup preview.</summary>
    public string Sample => string.Format(System.Globalization.CultureInfo.CurrentCulture, FindPersonality(Personality).Sample, DisplayName);

    public void Load(MyLumiSettings settings)
    {
        Name = settings.Name;
        Glyph = settings.AvatarGlyph;
        // A colour no longer offered shows (and is chosen) as the first one.
        ColorId = Colors.Any(color => color.Id == settings.AvatarColor) ? settings.AvatarColor : Colors[0].Id;
        ImagePath = settings.AvatarImagePath;
        Personality = settings.Personality;
    }

    public void CopyFrom(MyLumiProfile other)
    {
        Name = other.Name;
        Glyph = other.Glyph;
        ColorId = other.ColorId;
        ImagePath = other.ImagePath;
        Personality = other.Personality;
    }

    public void SaveTo(MyLumiSettings settings)
    {
        settings.Name = DisplayName;
        settings.AvatarGlyph = Glyph;
        settings.AvatarColor = ColorId;
        settings.AvatarImagePath = ImagePath;
        settings.Personality = Personality;
    }

    private static MyLumiPersonality FindPersonality(string id)
        => Personalities.FirstOrDefault(personality => personality.Id == id) ?? Personalities[0];
}
