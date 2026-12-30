using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Lumi.Models;
using Lumi.Remote.Protocol;

namespace Lumi.Mobile.Services;

/// <summary>
/// The parts of a snapshot to show. A part has changed when what the phone shows can differ from it, which includes the
/// first time the PC confirms a part the phone showed from its own copy.
/// </summary>
internal readonly record struct SnapshotParts(
    RemoteChatPage? Chats,
    bool ChatsChanged,
    RemoteLibrary? Library,
    bool LibraryChanged,
    RemoteSettings? Settings,
    bool SettingsChanged);

/// <summary>
/// What this phone knows about its PC: the lists and catalogs of the PC's last snapshot, and the conversations read here.
/// Screens show it first and the PC then confirms or corrects it, so opening Lumi or a chat waits for neither the network
/// nor the PC. It is always a copy: whatever changes something (a send, an answer, an edit) waits for the PC.
/// <para>Once the user keeps chats on this phone it is also stored (<see cref="IPhoneCopyStore"/>), one scope per
/// pairing, and the scopes of other computers stay beside it; until then it lasts as long as its session. Everything here
/// is the same on every platform.</para>
/// </summary>
internal sealed class PhoneCopy(IPhoneCopyStore? store = null, TimeProvider? time = null)
{
    /// <summary>What conversations may take, and their pictures; the chats left alone longest go first.</summary>
    internal const long TextBudget = 64L * 1024 * 1024;
    internal const long PictureBudget = 64L * 1024 * 1024;
    internal const int MaxPictureBytes = 8 * 1024 * 1024;
    internal const int WindowsInMemory = 6;

    /// <summary>
    /// A chat that left the phone's list may have been deleted while the phone was away, which the PC cannot tell it
    /// later. Its copy stays only while the user keeps coming back to it.
    /// </summary>
    internal static readonly TimeSpan UnlistedChatsStay = TimeSpan.FromDays(7);

    // Changed whenever stored entries stop meaning the same: the old scope is then dropped and read again from the PC.
    private const string Format = "v1";

    // What this build of the app reads of the PC's answers. Another build may have stored less than the PC sent, so what
    // it stored is shown and then asked for whole, never confirmed by the version it was stored with.
    private static readonly string Reader = typeof(RemoteSnapshot).Module.ModuleVersionId.ToString("N")[..8];
    private const string HostSection = "host";
    private const string LaunchpadSection = "launchpad";

    // A reply that is still coming rewrites its window every second or so; storing each would wear the phone's storage.
    private static readonly TimeSpan StoreSettledAfter = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StoreWorkingAfter = TimeSpan.FromSeconds(30);

    internal long TextLimit { get; init; } = TextBudget;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, Section> _sections = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unconfirmedSections = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Conversation> _conversations = [];
    private readonly Dictionary<string, long> _sizes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingWrite> _pending = new(StringComparer.Ordinal);
    private Task _work = Task.CompletedTask;
    private ITimer? _flushTimer;
    private DateTimeOffset? _flushDue;
    private string? _scope;

    // The last call to keep or forget. Storage answers later, and by then the choice may have changed.
    private int _choice;

    // The PC's content version ("" once a live update changed the part here) and its JSON exactly as sent: rows on
    // screen change in place, so an unchanged part must be read again from what the PC sent.
    private sealed record Section(string Version, byte[] Json);

    private sealed class Conversation
    {
        /// <summary>The latest window as the PC sent it, for the chats read last.</summary>
        public RemoteTranscript? Window;

        /// <summary>The state of the chat the window shows, as its row in the chat list tells it.</summary>
        public string Stamp = "";
        public DateTimeOffset UsedAt;

        /// <summary>Stored pages of earlier messages: where the one that ends before a message starts.</summary>
        public readonly Dictionary<int, int> Pages = [];
    }

    private sealed record PendingWrite(string Tag, Func<byte[]> Content);

    /// <summary>The copy outlives the app.</summary>
    public bool IsKept
    {
        get
        {
            lock (_gate)
                return _scope is not null;
        }
    }

    /// <summary>Raised on any thread when what is stored grew or shrank.</summary>
    public event Action? StoredChanged;

    public (int Chats, long Bytes) Stored
    {
        get
        {
            lock (_gate)
                return (_sizes.Keys.Count(static name => name.StartsWith("chat.", StringComparison.Ordinal)), _sizes.Values.Sum());
        }
    }

    /// <summary>The scope of a pairing: a new token is another pairing, whose copy never mixes with this one's.</summary>
    public static string ScopeOf(string pairingToken) => $"{Format}-{HashOf(pairingToken, 16)}";

    /// <summary>What the files made for showing a pairing's pictures start with, outside the copy.</summary>
    public static string PictureFilesOf(string pairingToken) => HashOf(pairingToken, 8) + "-";

    /// <summary>
    /// Every scope a device keeps: its PC's, and those of the other computers it can switch to. The user's choice covers
    /// them all.
    /// </summary>
    public static string[] ScopesOf(MobileConnectionSettings connection) =>
        connection.KeepsChats ? [.. connection.PairingTokens.Select(ScopeOf)] : [];

    /// <summary>The copy a session starts with: the one kept for its PC, or an empty one that lasts this run.</summary>
    public static async Task<PhoneCopy> OpenAsync(IMobileSettingsStore settings, MobileConnectionSettings connection)
    {
        var copy = new PhoneCopy(settings.PhoneCopyStore);
        if (connection is { KeepsChats: true, Token.Length: > 0 })
            await copy.KeepAsync(connection).ConfigureAwait(false);
        else
            // The app may have been closed, or storage may have failed, before the last copy was gone.
            _ = copy.ForgetAsync(kept: ScopesOf(connection));
        return copy;
    }

    /// <summary>Keeps the copy of the PC in use from now on, beside those of the other computers.</summary>
    public Task KeepAsync(MobileConnectionSettings connection) => KeepAsync(ScopeOf(connection.Token), ScopesOf(connection));

    /// <summary>
    /// Keeps the copy in <paramref name="scope"/> from now on, starting from what is stored there. What this run already
    /// read is newer, and is stored too.
    /// </summary>
    /// <param name="kept">Every scope that stays; without it, only this one.</param>
    public async Task KeepAsync(string scope, IReadOnlyCollection<string>? kept = null)
    {
        if (store is null)
            return;

        // Opening takes its turn like every other use of storage: the copy of a pairing that ended is gone by then.
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int choice;
        Task before;
        lock (_gate)
        {
            choice = ++_choice;
            before = _work;
            _work = turn.Task;
        }

        try
        {
            await before.ConfigureAwait(false);
            IReadOnlyList<PhoneCopyEntry> entries = [];
            var stored = new Dictionary<string, Section>(StringComparer.Ordinal);
            try
            {
                entries = await store.OpenAsync(scope).ConfigureAwait(false);
                foreach (var name in entries.Select(static entry => entry.Name))
                    if (SectionOf(name) is { } section && await store.ReadAsync(scope, name).ConfigureAwait(false) is { } content)
                        stored[section] = new Section(VersionOf(content.Tag) ?? "", content.Bytes);
            }
            catch (Exception ex)
            {
                // The app opens as it would without a copy, and fills it again from the PC.
                Trace.TraceWarning($"[Mobile] Could not read the phone's copy: {ex}");
            }

            lock (_gate)
            {
                // Turned off, or paired with another PC, while storage was answering.
                if (choice != _choice)
                    return;

                _scope = scope;
                foreach (var entry in entries)
                    IndexLocked(entry);
                foreach (var (name, section) in _sections)
                    QueueLocked(NameOf(name), TagOf(section.Version), () => section.Json, StoreSettledAfter);
                foreach (var (name, section) in stored)
                    _sections.TryAdd(name, section);
                foreach (var (chatId, conversation) in _conversations)
                    if (conversation.Window is { } window)
                        QueueLocked(NameOf(chatId), TagOf(conversation.Stamp), () => Serialize(window), StoreSettledAfter);
                _ = Enqueue(() => store.KeepOnlyAsync(kept ?? [scope]));
            }
        }
        finally
        {
            turn.SetResult();
        }
    }

    /// <summary>Forgets this PC, here and in storage: the pairing ended, or the user stopped keeping chats.</summary>
    /// <param name="keepInMemory">The user only stopped keeping chats: what this run shows stays until it ends.</param>
    /// <param name="kept">The scopes of the computers that stay, if any.</param>
    public Task ForgetAsync(bool keepInMemory = false, IReadOnlyCollection<string>? kept = null)
    {
        lock (_gate)
        {
            _choice++;
            _scope = null;
            _pending.Clear();
            _sizes.Clear();
            StopTimerLocked();
            if (keepInMemory)
            {
                foreach (var chatId in _conversations.Where(static pair => pair.Value.Window is null).Select(static pair => pair.Key).ToArray())
                    _conversations.Remove(chatId);
                foreach (var conversation in _conversations.Values)
                    conversation.Pages.Clear();
            }
            else
            {
                _sections.Clear();
                _unconfirmedSections.Clear();
                _conversations.Clear();
            }
            if (store is null)
                return _work;
        }

        return Enqueue(async () =>
        {
            await store.KeepOnlyAsync(kept ?? []).ConfigureAwait(false);
            StoredChanged?.Invoke();
        });
    }

    /// <summary>
    /// Stores what is waiting, and nothing after it: this session ended, and its PC can be forgotten from the next one while
    /// an answer is still on its way here.
    /// </summary>
    public async Task CloseAsync()
    {
        await FlushAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _choice++;
            _scope = null;
            _pending.Clear();
            StopTimerLocked();
        }
    }

    // ── The PC's lists and catalogs ──────────────────────────────────────────────────────────

    /// <summary>
    /// A desktop window can show the last screen while it reconnects. Keep only the snapshot sections and
    /// the open chat's latest window, never the old session, its callbacks, other chats or a storage handle.
    /// </summary>
    internal PhoneCopy ForComputerSwitch(Guid chatId)
    {
        var copy = new PhoneCopy();
        lock (_gate)
        {
            // Sections and windows as received are immutable; the new session owns its own indexes.
            foreach (var (name, section) in _sections)
                copy._sections.Add(name, section);
            if (_conversations.TryGetValue(chatId, out var held) && held.Window is { } window)
                copy._conversations[chatId] = new Conversation { Window = window, Stamp = held.Stamp, UsedAt = held.UsedAt };
        }
        return copy;
    }

    /// <summary>The parts held at a version of the PC's, which a connection names so unchanged ones don't travel.</summary>
    public IReadOnlyDictionary<string, string> KnownSections
    {
        get
        {
            lock (_gate)
                return _sections.Where(static pair => pair.Value.Version.Length > 0)
                    .ToDictionary(static pair => pair.Key, static pair => pair.Value.Version, StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// The PC's last snapshot, to show until it answers. What was running or waiting on the user then is not known now.
    /// Null when this phone holds none.
    /// </summary>
    public RemoteSnapshot? ReadSnapshot()
    {
        lock (_gate)
        {
            if (ReadLocked(HostSection, RemoteJsonContext.Default.RemoteSnapshot) is not { } snapshot || ReadChats() is not { } chats)
                return null;

            snapshot.Chats = chats;
            snapshot.Library = ReadLocked(RemoteProtocol.SnapshotSections.Library, RemoteJsonContext.Default.RemoteLibrary) ?? new();
            // What the phone kept may be the catalog alone; the Library page asks the PC for the rest when it opens.
            snapshot.LibraryCatalogOnly = true;
            snapshot.Settings = ReadLocked(RemoteProtocol.SnapshotSections.Settings, RemoteJsonContext.Default.RemoteSettings) ?? new();
            snapshot.NewChat = ReadLocked(LaunchpadSection, RemoteJsonContext.Default.RemoteNewChatExperience);
            _unconfirmedSections.UnionWith(_sections.Keys);
            return snapshot;
        }
    }

    /// <summary>The chats the phone knows. What was running, waiting or counted then is the PC's to say.</summary>
    public RemoteChatPage? ReadChats()
    {
        lock (_gate)
        {
            if (ReadLocked(RemoteProtocol.SnapshotSections.Chats, RemoteJsonContext.Default.RemoteChatPage) is not { } page)
                return null;
            page.Inbox = null;
            foreach (var chat in page.Groups.SelectMany(static group => group.Chats))
                chat.IsRunning = chat.IsSessionActive = chat.IsAwaitingInput = false;
            return page;
        }
    }

    /// <summary>
    /// Takes a snapshot from the PC into the copy and says what to show: its own parts, and the phone's copy of those the
    /// PC reported unchanged. A part the phone doesn't hold after all is null, and asked for whole next time.
    /// </summary>
    public SnapshotParts Take(RemoteSnapshot snapshot)
    {
        lock (_gate)
        {
            var unchanged = snapshot.UnchangedSections ?? [];
            RemoteChatPage? chats = null;
            RemoteLibrary? library = null;
            var chatsChanged = false;
            var libraryChanged = false;
            if (!snapshot.IsPartial)
            {
                KeepLocked(HostSection, "", JsonSerializer.SerializeToUtf8Bytes(new RemoteSnapshot
                {
                    ProtocolVersion = snapshot.ProtocolVersion,
                    Capabilities = snapshot.Capabilities,
                    HostName = snapshot.HostName
                }, RemoteJsonContext.Default.RemoteSnapshot));
                if (!snapshot.ChatsOmitted)
                    chats = Resolve(RemoteProtocol.SnapshotSections.Chats, snapshot.Chats, snapshot.ChatsVersion,
                        RemoteJsonContext.Default.RemoteChatPage, out chatsChanged);
                library = Resolve(RemoteProtocol.SnapshotSections.Library, snapshot.Library, snapshot.LibraryVersion,
                    RemoteJsonContext.Default.RemoteLibrary, out libraryChanged);
            }

            var settings = Resolve(RemoteProtocol.SnapshotSections.Settings, snapshot.Settings, snapshot.SettingsVersion,
                RemoteJsonContext.Default.RemoteSettings, out var settingsChanged);
            return new SnapshotParts(chats, chatsChanged, library, libraryChanged, settings, settingsChanged);

            T? Resolve<T>(string section, T incoming, string? version, JsonTypeInfo<T> type, out bool changed) where T : class
            {
                if (!unchanged.Contains(section, StringComparer.Ordinal))
                {
                    changed = true;
                    KeepLocked(section, version ?? "", JsonSerializer.SerializeToUtf8Bytes(incoming, type));
                    _unconfirmedSections.Remove(section);
                    return incoming;
                }

                var held = ReadLocked(section, type);
                changed = held is not null && _unconfirmedSections.Remove(section);
                if (held is null)
                    ForgetVersionLocked(section);
                return held;
            }
        }
    }

    /// <summary>A live update changed a part in place: what the phone holds is no longer a version of the PC's.</summary>
    public void ForgetVersion(string section)
    {
        lock (_gate)
            ForgetVersionLocked(section);
    }

    /// <summary>The chat list as live updates left it on this phone.</summary>
    public void StoreChats(RemoteChatPage page)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(page, RemoteJsonContext.Default.RemoteChatPage);
        lock (_gate)
            KeepLocked(RemoteProtocol.SnapshotSections.Chats, "", json);
    }

    public void StoreLibrary(RemoteLibrary library)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(library, RemoteJsonContext.Default.RemoteLibrary);
        lock (_gate)
            KeepLocked(RemoteProtocol.SnapshotSections.Library, "", json);
    }

    public void StoreLaunchpad(RemoteNewChatExperience launchpad)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(launchpad, RemoteJsonContext.Default.RemoteNewChatExperience);
        lock (_gate)
            KeepLocked(LaunchpadSection, "", json);
    }

    private T? ReadLocked<T>(string section, JsonTypeInfo<T> type) where T : class
    {
        if (!_sections.TryGetValue(section, out var held))
            return null;
        try
        {
            return JsonSerializer.Deserialize(held.Json, type);
        }
        catch (JsonException ex)
        {
            Trace.TraceWarning($"[Mobile] The phone's copy of {section} can't be read: {ex.Message}");
            _sections.Remove(section);
            return null;
        }
    }

    private void KeepLocked(string section, string version, byte[] json)
    {
        if (_sections.TryGetValue(section, out var held) && held.Version == version && held.Json.AsSpan().SequenceEqual(json))
            return;

        _sections[section] = new Section(version, json);
        QueueLocked(NameOf(section), TagOf(version), () => json, StoreSettledAfter);
    }

    private void ForgetVersionLocked(string section)
    {
        if (_sections.TryGetValue(section, out var held))
            _sections[section] = held with { Version = "" };
    }

    // ── Conversations ────────────────────────────────────────────────────────────────────────

    /// <summary>A chat's state as its row tells it: a copy with the row's stamp shows the chat as the PC last listed it.</summary>
    public static string StampOf(RemoteChat chat) =>
        string.Create(CultureInfo.InvariantCulture, $"{chat.UpdatedAt.UtcTicks:x}.{chat.MessageCount}");

    /// <summary>The phone has the chat, in memory or in storage.</summary>
    public bool Holds(Guid chatId)
    {
        lock (_gate)
            return _conversations.ContainsKey(chatId);
    }

    public bool IsCurrent(RemoteChat chat)
    {
        lock (_gate)
            return _conversations.TryGetValue(chat.Id, out var held) && held.Stamp == StampOf(chat);
    }

    /// <summary>The latest window exactly as the PC sent it, whose rows the PC can leave out of its next answer.</summary>
    public RemoteTranscript? HeldWindow(Guid chatId)
    {
        lock (_gate)
            return _conversations.GetValueOrDefault(chatId)?.Window;
    }

    /// <summary>The latest window exactly as the PC sent it, from storage if need be, for a read that isn't the user's.</summary>
    public async ValueTask<RemoteTranscript?> ReadHeldAsync(Guid chatId) =>
        HeldWindow(chatId) ?? (Holds(chatId) ? await ReadTranscriptAsync(chatId, NameOf(chatId)).ConfigureAwait(true) : null);

    /// <summary>
    /// The chat's latest window, to show until the PC confirms it. Work that was going on is shown as it stood, not as
    /// running: only the PC knows whether it still is. Completes at once for the chats read last.
    /// </summary>
    public async ValueTask<RemoteTranscript?> ReadLatestAsync(Guid chatId)
    {
        RemoteTranscript? window;
        lock (_gate)
        {
            if (!_conversations.TryGetValue(chatId, out var held))
                return null;
            window = held.Window;
        }

        window ??= await ReadTranscriptAsync(chatId, NameOf(chatId)).ConfigureAwait(true);
        if (window is null)
            return null;

        lock (_gate)
        {
            if (_conversations.TryGetValue(chatId, out var held))
            {
                // Read from the PC meanwhile, which is newer than what was stored.
                window = held.Window ??= window;
                var now = _time.GetUtcNow();
                // Storage dates a chat by its last write, so one the user keeps opening is written again now and then.
                if (now - held.UsedAt > TimeSpan.FromDays(1))
                    QueueLocked(NameOf(chatId), TagOf(held.Stamp), () => Serialize(window), StoreSettledAfter);
                held.UsedAt = now;
                LimitMemoryLocked();
            }
        }
        return Settle(window);
    }

    /// <summary>The page of messages before one, if it was read on this phone.</summary>
    public async ValueTask<RemoteTranscript?> ReadPageAsync(Guid chatId, int beforeMessageIndex) =>
        HoldsPage(chatId, beforeMessageIndex)
            ? await ReadTranscriptAsync(chatId, NameOf(chatId, beforeMessageIndex)).ConfigureAwait(true)
            : null;

    public bool HoldsPage(Guid chatId, int beforeMessageIndex)
    {
        lock (_gate)
            return _conversations.GetValueOrDefault(chatId)?.Pages.ContainsKey(beforeMessageIndex) == true;
    }

    /// <summary>
    /// Takes a chat's latest window from the PC. <paramref name="stamp"/> is the chat's row when it was asked for: a chat
    /// that moved on since then has another, and is read again.
    /// </summary>
    /// <param name="isAhead">
    /// Read before the user asked for the chat: it goes to storage, and takes no place from the chats in use.
    /// </param>
    public void Store(RemoteTranscript window, string? stamp, bool isAhead = false)
    {
        if (window.ChatId == Guid.Empty)
            return;
        if (window.Turns.Count == 0)
        {
            Remove(window.ChatId);
            return;
        }

        // The composer's choices come with every answer of the PC's; kept per chat they would outweigh the conversation.
        window.Status.HasComposerCatalogs = false;
        window.Status.AvailableAgents = [];
        window.Status.AvailableSkills = [];
        window.Status.AvailableMcps = [];
        window.Status.AvailableProjects = [];
        window.Status.RunOptions = [];
        // What waits for approval is only ever the PC's to say.
        window.Status.Approvals = null;
        lock (_gate)
        {
            if (isAhead && _scope is null)
                return;
            var isNew = !_conversations.TryGetValue(window.ChatId, out var held);
            if (isNew)
                _conversations[window.ChatId] = held = new Conversation();
            if (isNew || !isAhead)
                held!.UsedAt = _time.GetUtcNow();
            if (!isAhead || held!.Window is not null)
                held!.Window = window;
            held.Stamp = stamp ?? "";
            DropPagesLocked(window, held);
            QueueLocked(NameOf(window.ChatId), TagOf(held.Stamp), () => Serialize(window),
                window.Status.IsBusy || window.Status.IsStreaming ? StoreWorkingAfter : StoreSettledAfter);
            LimitMemoryLocked();
        }
    }

    /// <summary>Takes a page of earlier messages, by the message it was asked to end before.</summary>
    public void StorePage(RemoteTranscript page, int beforeMessageIndex)
    {
        lock (_gate)
        {
            // Pages are worth storing only for a chat the phone has, and never held in memory.
            if (_scope is null || page.WindowStartMessageIndex >= beforeMessageIndex
                || !_conversations.TryGetValue(page.ChatId, out var held))
                return;
            page.Status.Approvals = null;
            held.Pages[beforeMessageIndex] = page.WindowStartMessageIndex;
            QueueLocked(NameOf(page.ChatId, beforeMessageIndex), page.WindowStartMessageIndex.ToString(CultureInfo.InvariantCulture),
                () => Serialize(page), StoreSettledAfter);
        }
    }

    /// <summary>The PC confirmed a window the phone holds; the row that asked may be newer than the one it was stored with.</summary>
    public void Confirm(RemoteTranscript window, string? stamp)
    {
        lock (_gate)
        {
            if (stamp is null || !_conversations.TryGetValue(window.ChatId, out var held) || held.Stamp == stamp)
                return;
            held.Stamp = stamp;
            QueueLocked(NameOf(window.ChatId), TagOf(stamp), () => Serialize(window), StoreSettledAfter);
        }
    }

    /// <summary>A chat deleted on the PC, or no longer there, leaves the phone with its pages and pictures.</summary>
    public void Remove(Guid chatId)
    {
        lock (_gate)
            RemoveLocked(chatId);
    }

    /// <summary>
    /// Lets go of chats the PC no longer lists. <paramref name="isWholeList"/> says the list names every chat there is;
    /// otherwise a chat that is only further down stays while the user comes back to it.
    /// </summary>
    public void KeepListed(IReadOnlySet<Guid> listed, bool isWholeList)
    {
        lock (_gate)
        {
            var before = _time.GetUtcNow() - UnlistedChatsStay;
            foreach (var chatId in _conversations
                         .Where(pair => !listed.Contains(pair.Key) && (isWholeList || pair.Value.UsedAt < before))
                         .Select(static pair => pair.Key).ToArray())
                RemoveLocked(chatId);
        }
    }

    private async ValueTask<RemoteTranscript?> ReadTranscriptAsync(Guid chatId, string name)
    {
        string? scope;
        PendingWrite? pending;
        lock (_gate)
        {
            scope = _scope;
            pending = _pending.GetValueOrDefault(name);
        }

        try
        {
            var stored = pending is not null ? new PhoneCopyContent(pending.Tag, pending.Content())
                : scope is not null && store is not null ? await store.ReadAsync(scope, name).ConfigureAwait(true)
                : null;
            if (stored is not null
                && JsonSerializer.Deserialize(stored.Bytes, RemoteJsonContext.Default.RemoteTranscript) is { } transcript
                && transcript.ChatId == chatId)
            {
                if (VersionOf(stored.Tag) is null)
                    transcript.TranscriptVersion = null;
                return transcript;
            }
        }
        catch (JsonException ex)
        {
            Trace.TraceWarning($"[Mobile] A conversation in the phone's copy is damaged: {ex.Message}");
        }
        catch (Exception ex)
        {
            // Storage didn't answer. What it holds may be fine, so the chat stays for the next time.
            Trace.TraceWarning($"[Mobile] A conversation in the phone's copy can't be read now: {ex.Message}");
            return null;
        }

        // Gone from storage (a browser may clear it) or damaged: the PC has it.
        lock (_gate)
            RemoveLocked(chatId);
        return null;
    }

    // Pages are of use only while they lead back from the latest window. Once the chat moves on, or an edit cuts it, the
    // window starts elsewhere and the pages before it are asked for again.
    private void DropPagesLocked(RemoteTranscript window, Conversation held)
    {
        var connected = new HashSet<int>();
        for (var before = window.WindowStartMessageIndex; held.Pages.TryGetValue(before, out var start); before = start)
            connected.Add(before);
        var dropped = held.Pages.Keys.Where(before => !connected.Contains(before)).ToArray();
        foreach (var before in dropped)
            held.Pages.Remove(before);
        DeleteLocked(dropped.Select(before => NameOf(window.ChatId, before)).ToArray());
    }

    private void RemoveLocked(Guid chatId)
    {
        _conversations.Remove(chatId);
        var names = _sizes.Keys.Concat(_pending.Keys).Where(name => ChatOf(name) == chatId).Distinct().ToArray();
        DeleteLocked(names);
    }

    private void LimitMemoryLocked()
    {
        foreach (var (chatId, held) in _conversations
                     .Where(static pair => pair.Value.Window is not null)
                     .OrderByDescending(static pair => pair.Value.UsedAt)
                     .Skip(WindowsInMemory)
                     .ToArray())
        {
            var name = NameOf(chatId);
            if (_pending.ContainsKey(name))
                continue;
            if (_sizes.ContainsKey(name))
                held.Window = null;
            else
                RemoveLocked(chatId);
        }
    }

    /// <summary>
    /// The window with nothing left running. Its rows then differ from the PC's, so it carries no version: the PC sends
    /// the window whole instead of confirming rows that only look finished.
    /// </summary>
    private static RemoteTranscript Settle(RemoteTranscript window)
    {
        if (!window.Turns.Exists(static turn => turn.Items.Exists(static item => IsUnfinished(item))))
            return window;

        // The stored window is shared, so its rows are never changed.
        var settled = JsonSerializer.Deserialize(Serialize(window), RemoteJsonContext.Default.RemoteTranscript)!;
        settled.TranscriptVersion = null;
        foreach (var item in settled.Turns.SelectMany(static turn => turn.Items))
        {
            item.IsStreaming = false;
            item.JobRunChecking = null;
            if (IsLinkedChatAtWork(item))
                item.LinkedChatState = nameof(ChatListState.Idle);
            if (item.Status == InProgress)
                item.Status = Completed;
            foreach (var tool in item.Tools ?? [])
                if (tool.Status == InProgress)
                    tool.Status = Completed;
            foreach (var card in item.Cards ?? [])
            {
                card.IsActive = card.IsOpen = false;
                foreach (var step in card.Steps ?? [])
                {
                    step.StartedAt = null;
                    step.IsInBackground = step.IsOpen = false;
                    if (step.Status == InProgress)
                        step.Status = null;
                }
                foreach (var agent in card.Agents ?? [])
                {
                    if (agent.Status != InProgress)
                        continue;
                    agent.Status = null;
                    agent.StatusText = "";
                    agent.StartedAt = null;
                }
            }
        }
        return settled;
    }

    private const string InProgress = "InProgress";
    private const string Completed = "Completed";

    private static bool IsUnfinished(RemoteTranscriptItem item) =>
        item.IsStreaming || item.Status == InProgress || item.JobRunChecking == true || IsLinkedChatAtWork(item)
        || item.Tools?.Exists(static tool => tool.Status == InProgress) == true;

    /// <summary>As in the list, the chat My Lumi's card opens isn't at work until the PC says so.</summary>
    private static bool IsLinkedChatAtWork(RemoteTranscriptItem item) =>
        item.LinkedChatState is nameof(ChatListState.Working) or nameof(ChatListState.NeedsYouNow) or nameof(ChatListState.Background);

    private static byte[] Serialize(RemoteTranscript window) =>
        JsonSerializer.SerializeToUtf8Bytes(window, RemoteJsonContext.Default.RemoteTranscript);

    // ── Pictures ─────────────────────────────────────────────────────────────────────────────

    /// <summary>A picture in an answer, by its place there. The name holds no text from the PC.</summary>
    public static string PictureName(Guid chatId, Guid messageId, string place) =>
        $"picture.{chatId:N}.{messageId:N}.{HashOf(place, 8)}";

    /// <summary>A stored picture, tagged with its content type.</summary>
    public async Task<PhoneCopyContent?> ReadPictureAsync(string name)
    {
        string? scope;
        lock (_gate)
        {
            if (_pending.TryGetValue(name, out var pending))
                return new PhoneCopyContent(pending.Tag, pending.Content());
            scope = _scope is not null && _sizes.ContainsKey(name) ? _scope : null;
        }
        if (scope is null || store is null)
            return null;

        try
        {
            return await store.ReadAsync(scope, name).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] A picture in the phone's copy can't be read: {ex.Message}");
            return null;
        }
    }

    public void StorePicture(string name, string contentType, byte[] bytes)
    {
        lock (_gate)
        {
            // Pictures stay with their chat, and go with it.
            if (bytes.Length is > 0 and <= MaxPictureBytes && ChatOf(name) is { } chatId && _conversations.ContainsKey(chatId))
                QueueLocked(name, contentType, () => bytes, StoreSettledAfter);
        }
    }

    // ── Storage ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Stores what is waiting now: the app is leaving the screen and may not come back.</summary>
    public Task FlushAsync()
    {
        lock (_gate)
        {
            StopTimerLocked();
            if (_scope is not { } scope || store is null || _pending.Count == 0)
                return _work;

            var writes = _pending.ToArray();
            return Enqueue(async () =>
            {
                foreach (var (name, write) in writes)
                {
                    lock (_gate)
                    {
                        // Deleted, replaced or forgotten while it waited its turn.
                        if (_scope != scope || !ReferenceEquals(_pending.GetValueOrDefault(name), write))
                            continue;
                    }

                    var content = write.Content();
                    var isStored = true;
                    try
                    {
                        await store.WriteAsync(scope, name, write.Tag, content).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // The phone is full, or its browser refuses storage (a private window).
                        Trace.TraceWarning($"[Mobile] Could not store {name}: {ex.Message}");
                        isStored = false;
                    }
                    lock (_gate)
                    {
                        if (_scope != scope || !ReferenceEquals(_pending.GetValueOrDefault(name), write))
                            continue;
                        _pending.Remove(name);
                        if (isStored)
                            _sizes[name] = content.Length;
                        else
                            LoseLocked(name);
                    }
                }

                lock (_gate)
                {
                    LimitStorageLocked();
                    LimitMemoryLocked();
                }
                StoredChanged?.Invoke();
            });
        }
    }

    private void QueueLocked(string name, string tag, Func<byte[]> content, TimeSpan delay)
    {
        if (_scope is null)
            return;

        _pending[name] = new PendingWrite(tag, content);
        var due = _time.GetUtcNow() + delay;
        if (_flushDue is { } planned && planned <= due)
            return;
        _flushDue = due;
        _flushTimer?.Dispose();
        _flushTimer = _time.CreateTimer(_ => _ = FlushAsync(), null, delay, Timeout.InfiniteTimeSpan);
    }

    private void StopTimerLocked()
    {
        _flushDue = null;
        _flushTimer?.Dispose();
        _flushTimer = null;
    }

    private void DeleteLocked(IReadOnlyCollection<string> names)
    {
        if (names.Count == 0)
            return;

        foreach (var name in names)
        {
            _pending.Remove(name);
            _sizes.Remove(name);
        }
        if (_scope is { } scope && store is not null)
            _ = Enqueue(async () =>
            {
                await store.DeleteAsync(scope, names).ConfigureAwait(false);
                StoredChanged?.Invoke();
            });
    }

    // What couldn't be stored lasts as long as memory holds it, and an older copy of it goes: it would pass for this one.
    private void LoseLocked(string name)
    {
        if (ChatOf(name) is { } chatId && _conversations.TryGetValue(chatId, out var held))
            foreach (var before in held.Pages.Keys.Where(before => NameOf(chatId, before) == name).ToArray())
                held.Pages.Remove(before);
        if (_sizes.ContainsKey(name))
            DeleteLocked([name]);
    }

    private void LimitStorageLocked()
    {
        var pictures = _sizes.Where(static pair => pair.Key.StartsWith("picture.", StringComparison.Ordinal)).ToArray();
        var excess = pictures.Sum(static pair => pair.Value) - PictureBudget;
        if (excess > 0)
        {
            var going = new List<string>();
            foreach (var (name, size) in pictures.OrderBy(pair => UsedAtLocked(pair.Key)))
            {
                if (excess <= 0)
                    break;
                going.Add(name);
                excess -= size;
            }
            DeleteLocked(going);
        }

        excess = _sizes.Where(static pair => ChatOf(pair.Key) is not null && !pair.Key.StartsWith("picture.", StringComparison.Ordinal))
            .Sum(static pair => pair.Value) - TextLimit;
        // The chat used last stays however large it is.
        foreach (var chatId in _conversations.OrderByDescending(static pair => pair.Value.UsedAt).Skip(1)
                     .Select(static pair => pair.Key).Reverse().ToArray())
        {
            if (excess <= 0)
                break;
            excess -= _sizes.Where(pair => ChatOf(pair.Key) == chatId && !pair.Key.StartsWith("picture.", StringComparison.Ordinal))
                .Sum(static pair => pair.Value);
            RemoveLocked(chatId);
        }
    }

    private DateTimeOffset UsedAtLocked(string name) =>
        ChatOf(name) is { } chatId && _conversations.TryGetValue(chatId, out var held) ? held.UsedAt : default;

    // Storage is touched one operation at a time and in order, so a chat's deletion always follows the write before it.
    private Task Enqueue(Func<Task> work)
    {
        lock (_gate)
            return _work = RunAsync(_work, work);

        static async Task RunAsync(Task previous, Func<Task> work)
        {
            await previous.ConfigureAwait(false);
            try
            {
                await Task.Run(work).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Storage can be full or refused (a private window); the copy goes on in memory.
                Trace.TraceWarning($"[Mobile] Could not store the phone's copy: {ex.Message}");
            }
        }
    }

    // ── Names ────────────────────────────────────────────────────────────────────────────────
    //
    // section.<name>, chat.<id>, page.<id>.<before>, picture.<id>.<message>.<place>

    private void IndexLocked(PhoneCopyEntry entry)
    {
        _sizes[entry.Name] = entry.Size;
        if (ChatOf(entry.Name) is not { } chatId)
            return;

        var parts = entry.Name.Split('.');
        if (parts[0] == "chat")
        {
            if (!_conversations.TryGetValue(chatId, out var held))
                _conversations[chatId] = held = new Conversation();
            if (held.Window is null)
                held.Stamp = VersionOf(entry.Tag) ?? "";
            held.UsedAt = held.UsedAt > entry.WrittenAt ? held.UsedAt : entry.WrittenAt;
        }
        else if (parts is ["page", _, var cursor]
                 && int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var before)
                 && int.TryParse(entry.Tag, NumberStyles.None, CultureInfo.InvariantCulture, out var start)
                 && start < before)
        {
            if (!_conversations.TryGetValue(chatId, out var held))
                _conversations[chatId] = held = new Conversation();
            held.Pages[before] = start;
        }
    }

    private static string HashOf(string text, int bytes) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, bytes)).ToLowerInvariant();

    /// <summary>The tag of an entry that is only as good as the build that stored it: a section, or a chat's window.</summary>
    private static string TagOf(string version) => $"{Reader} {version}";

    /// <summary>Null for an entry another build stored.</summary>
    private static string? VersionOf(string tag) =>
        tag.StartsWith(Reader + " ", StringComparison.Ordinal) ? tag[(Reader.Length + 1)..] : null;

    private static string NameOf(string section) => $"section.{section}";

    private static string NameOf(Guid chatId) => $"chat.{chatId:N}";

    private static string NameOf(Guid chatId, int beforeMessageIndex) =>
        string.Create(CultureInfo.InvariantCulture, $"page.{chatId:N}.{beforeMessageIndex}");

    private static string? SectionOf(string name) =>
        name.StartsWith("section.", StringComparison.Ordinal) ? name["section.".Length..] : null;

    private static Guid? ChatOf(string name) =>
        name.Split('.') is [not "section", var id, ..] && Guid.TryParseExact(id, "N", out var chatId) ? chatId : null;
}
