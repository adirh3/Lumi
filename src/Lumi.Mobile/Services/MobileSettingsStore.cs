using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Services;

public interface IMobileSettingsStore
{
    MobileConnectionSettings Load();

    void Save(MobileConnectionSettings settings);

    Task SavePairingAsync(MobileConnectionSettings settings)
    {
        Save(settings);
        return Task.CompletedTask;
    }
}

internal interface IMobileResumeStore
{
    MobileResumeState? LoadResume(string pairingToken);
    bool SaveResume(string pairingToken, MobileResumeState state);
}

internal sealed record MobileResumeState(
    MobilePage Page,
    LibraryScope LibraryScope,
    SettingsSection SettingsSection,
    bool IsChatListOpen,
    Guid ChatId,
    string Draft,
    MobileResumePosition? Position,
    IReadOnlyList<MobileResumeQueuedEdit>? QueuedEdits = null,
    Dictionary<Guid, string>? RecoveryDrafts = null,
    Dictionary<Guid, RemoteChatReference[]>? DraftChatReferences = null,
    IReadOnlyList<MobileResumeSteerEdit>? SteerEdits = null);

internal sealed record MobileResumePosition(int EndMessageIndex, bool WasLatestWindow, double Offset);

/// <summary>
/// A queued message's Edit that holds the phone's copy until the PC confirms taking the message out,
/// with the request that asks it, so a reload (signing in to the tunnel again, say) can ask the same
/// question instead of losing the only copy of a message the PC already took out.
/// </summary>
internal sealed record MobileResumeQueuedEdit(
    Guid ChatId,
    Guid MessageId,
    string RequestId,
    string Copy,
    string Text,
    int AttachmentCount);

/// <summary>
/// A steered message's Edit whose answer hasn't arrived. The PC takes the message out and hands it over in one
/// answer, so a reload keeps the request that asks for that answer again, and the phone's copy of the message
/// (<paramref name="Text"/>) for when that answer can no longer come. <paramref name="HandedOver"/>: the text
/// already went to a chat that wasn't open, whose draft lasts only until a reload, so the reload hands it over again.
/// </summary>
internal sealed record MobileResumeSteerEdit(
    Guid ChatId, string MessageId, string RequestId, DateTimeOffset AskedAt, string? Text = null,
    bool HandedOver = false);

/// <summary>What the phone remembers between launches.</summary>
public sealed class MobileConnectionSettings
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Token { get; set; } = "";
    public string HostName { get; set; } = "";

    /// <summary>
    /// "System", "Light" or "Dark". A string rather than the enum so an unrecognised value from a
    /// newer build degrades to the default instead of failing to deserialise the whole file.
    /// </summary>
    public string Theme { get; set; } = "System";

    /// <summary>Empty follows the device at startup; explicit choices use a supported UI culture code.</summary>
    public string Language { get; set; } = "";

    /// <summary>The accent palette's id, as the desktop names its palettes. Unknown ids show Lumi's own.</summary>
    public string AccentColor { get; set; } = "lumi";

    /// <summary>Lumi's text size, in percent of the phone's own; on top of the phone's font size.</summary>
    public int TextSize { get; set; } = 100;

    /// <summary>"Off", "Subtle", "Balanced" or "Vivid": how brightly Lumi's glow shines behind the chat.</summary>
    public string Glow { get; set; } = "Balanced";

    /// <summary>Lets the glow drift and breathe while Lumi works, which costs battery; off by default.</summary>
    public bool AnimateGlowWhileWorking { get; set; }

    /// <summary>Send with Enter on this device instead of inserting a new line.</summary>
    public bool SendWithEnter { get; set; }

    /// <summary>Docked sidebar collapsed on a tablet or unfolded foldable.</summary>
    public bool IsSidebarCollapsed { get; set; }

    public bool ChatListGroupByStatus { get; set; }

    /// <summary>The PC may notify this phone while the user is away from it. Off until the user turns it on.</summary>
    public bool NotificationsEnabled { get; set; }

    /// <summary>The user answered the offer to turn notifications on, either way; it is not offered again.</summary>
    public bool NotificationsPromptAnswered { get; set; }

    /// <summary>The Home Screen suggestion was answered; Settings can still open it again.</summary>
    public bool WebAppInstallPromptAnswered { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(MobileConnectionSettings))]
[JsonSerializable(typeof(MobileResumeState))]
internal sealed partial class MobileSettingsJsonContext : JsonSerializerContext;

/// <summary>
/// Tiny JSON store under the platform app-data folder. Deliberately mirrors Lumi desktop's
/// "one small JSON file, no database" convention.
/// </summary>
public sealed class MobileSettingsStore : IMobileSettingsStore
{
    private readonly string _path;

    public MobileSettingsStore(string? directory = null)
    {
        var root = directory
                   ?? Environment.GetEnvironmentVariable("LUMI_MOBILE_DATA_DIR")
                   ?? Path.Combine(
                       Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                       "LumiMobile");

        Directory.CreateDirectory(root);
        _path = Path.Combine(root, "connection.json");
    }

    public MobileConnectionSettings Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize(
                    File.ReadAllText(_path),
                    MobileSettingsJsonContext.Default.MobileConnectionSettings);

                if (loaded is not null)
                    return EnsureIdentity(loaded);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"[Mobile] Could not read settings: {ex.Message}");
        }

        return EnsureIdentity(new MobileConnectionSettings());
    }

    public void Save(MobileConnectionSettings settings)
    {
        try
        {
            File.WriteAllText(
                _path,
                JsonSerializer.Serialize(settings, MobileSettingsJsonContext.Default.MobileConnectionSettings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"[Mobile] Could not save settings: {ex.Message}");
        }
    }

    private static MobileConnectionSettings EnsureIdentity(MobileConnectionSettings settings)
    {
        if (settings.DeviceId.Length == 0)
            settings.DeviceId = Guid.NewGuid().ToString("n");

        if (settings.DeviceName.Length == 0)
            settings.DeviceName = DefaultDeviceName();

        return settings;
    }

    private static string DefaultDeviceName()
    {
        if (MobilePlatformServices.DeviceNameOverride is { Length: > 0 } platformName)
            return platformName;

        try
        {
            var machine = Environment.MachineName;
            return string.IsNullOrWhiteSpace(machine) ? Strings.Get("Phone") : machine;
        }
        catch (InvalidOperationException)
        {
            return Strings.Get("Phone");
        }
    }
}
