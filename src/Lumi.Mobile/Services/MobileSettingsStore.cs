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

    /// <summary>Where this device can keep its copy of the PC's chats; null where it can't.</summary>
    IPhoneCopyStore? PhoneCopyStore => null;

    /// <summary>Where this device keeps the last screen and drafts; null where it can't.</summary>
    internal IMobileResumeStore? ResumeStore => this as IMobileResumeStore;
}

/// <summary>Remembers the screen, reading position and drafts of a pairing between launches.</summary>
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

/// <summary>
/// Where the user was reading: <paramref name="PastMessage"/> below the top of the turn that starts with
/// <paramref name="MessageId"/>. <paramref name="Offset"/> counts from the transcript's top and is only near it. It
/// serves a page that no longer has the message, and what earlier versions saved.
/// </summary>
internal sealed record MobileResumePosition(
    int EndMessageIndex, bool WasLatestWindow, double Offset, string? MessageId = null, double PastMessage = 0);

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
/// (<paramref name="Text"/>) for when that answer can no longer come.
/// </summary>
internal sealed record MobileResumeSteerEdit(
    Guid ChatId, string MessageId, string RequestId, DateTimeOffset AskedAt, string? Text = null);

/// <summary>What the phone remembers between launches.</summary>
public sealed class MobileConnectionSettings
{
    /// <summary>The computers this phone is paired with but not using. The one in use is in the fields below.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<RememberedComputer>? OtherComputers { get; set; }
    /// <summary>Older phones saved only whether to look on Wi-Fi.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DiscoverOnLocalNetwork
    {
        get => DiscoveryNetwork == RemoteNetwork.LocalNetwork;
        set => DiscoveryNetwork = value ? RemoteNetwork.LocalNetwork : RemoteNetwork.Tailscale;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public RemoteNetwork DiscoveryNetwork { get; set; }
    /// <summary>The computer in use, whatever its address becomes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? HostId { get; set; }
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

    /// <summary>The user agreed to keep a copy of their chats on this device. Off until they do.</summary>
    public bool KeepsChats { get; set; }

    /// <summary>The user answered the offer to keep chats on this device, either way; it is not offered again.</summary>
    public bool KeepChatsPromptAnswered { get; set; }

    /// <summary>The credential of every computer this device is paired with, in use or not.</summary>
    internal IEnumerable<string> PairingTokens =>
        (OtherComputers ?? []).Select(static computer => computer.Token).Prepend(Token).Where(static token => token.Length > 0);
}

public sealed class RememberedComputer
{
    public Guid? HostId { get; set; }
    public string BaseUrl { get; set; } = "";
    public string HostName { get; set; } = "";
    public string Token { get; set; } = "";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(MobileConnectionSettings))]
[JsonSerializable(typeof(MobileResumeState))]
internal sealed partial class MobileSettingsJsonContext : JsonSerializerContext;

/// <summary>
/// What the Android app and the simulator remember, under the platform app-data folder: a small JSON file for the
/// connections and settings, one per computer for its screen and drafts, and a folder for the copies of their chats.
/// </summary>
public sealed class MobileSettingsStore : IMobileSettingsStore, IMobileResumeStore
{
    private readonly string _root;
    private readonly string _path;

    public MobileSettingsStore(string? directory = null)
    {
        _root = directory
                ?? Environment.GetEnvironmentVariable("LUMI_MOBILE_DATA_DIR")
                ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "LumiMobile");

        Directory.CreateDirectory(_root);
        _path = Path.Combine(_root, "connection.json");
        PhoneCopyStore = new FilePhoneCopyStore(Path.Combine(_root, "chats"));
    }

    public IPhoneCopyStore? PhoneCopyStore { get; }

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
            SaveConnection(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"[Mobile] Could not save settings: {ex.Message}");
        }
    }

    internal void SaveConnection(MobileConnectionSettings settings)
    {
        var temporary = _path + ".new";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, MobileSettingsJsonContext.Default.MobileConnectionSettings));
        File.Move(temporary, _path, overwrite: true);
        DeleteResumesOfEndedPairings(settings);
    }

    private static string ResumeNameOf(string pairingToken) => $"resume-{PhoneCopy.ScopeOf(pairingToken)}.json";

    /// <summary>The screen and drafts of a computer leave with its pairing.</summary>
    private void DeleteResumesOfEndedPairings(MobileConnectionSettings settings)
    {
        var kept = settings.PairingTokens.Select(ResumeNameOf).ToHashSet();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "resume*"))
                if (!kept.Contains(Path.GetFileName(file)))
                    File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"[Mobile] Could not remove a computer's last screen and drafts: {ex.Message}");
        }
    }

    MobileResumeState? IMobileResumeStore.LoadResume(string pairingToken)
    {
        try
        {
            var path = Path.Combine(_root, ResumeNameOf(pairingToken));
            return File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllText(path), MobileSettingsJsonContext.Default.MobileResumeState)
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"[Mobile] Could not read the last screen and drafts: {ex.Message}");
            return null;
        }
    }

    bool IMobileResumeStore.SaveResume(string pairingToken, MobileResumeState state)
    {
        try
        {
            // Saved while the user types: a write cut short must not take the draft with it.
            var path = Path.Combine(_root, ResumeNameOf(pairingToken));
            var partial = path + ".partial";
            File.WriteAllText(partial, JsonSerializer.Serialize(state, MobileSettingsJsonContext.Default.MobileResumeState));
            File.Move(partial, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"[Mobile] Could not keep the last screen and drafts: {ex.Message}");
            return false;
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
