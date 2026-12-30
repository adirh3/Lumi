namespace Lumi.Remote.Protocol;

using System.Net;
using System.Net.Sockets;

/// <summary>
/// Constants shared by the Lumi desktop remote server and every remote client.
/// </summary>
public static class RemoteProtocol
{
    /// <summary>Bumped whenever the wire shape changes incompatibly.</summary>
    public const int Version = 5;

    /// <summary>
    /// This pre-release protocol has one compatibility baseline. Additive features use capabilities;
    /// this number changes only for a genuinely incompatible wire contract.
    /// </summary>
    public const int MinimumMobileCompatibleVersion = Version;

    public static bool IsCompatibleVersion(int version) => version == Version;

    public static bool HasRequiredCapabilities(IEnumerable<string>? capabilities)
    {
        if (capabilities is null)
            return false;
        var offered = new HashSet<string>(capabilities, StringComparer.Ordinal);
        return Capabilities.Required.All(offered.Contains);
    }

    /// <summary>Default TCP port the desktop listener binds for LAN clients.</summary>
    public const int DefaultPort = 47653;

    /// <summary>UDP port used for the LAN discovery handshake.</summary>
    public const int DiscoveryPort = 47654;

    /// <summary>Magic prefix a client broadcasts to ask Lumi desktops to announce themselves.</summary>
    public const string DiscoveryProbe = "LUMI-DISCOVER-V3";

    /// <summary>Magic prefix prepended to the JSON beacon a desktop replies with.</summary>
    public const string DiscoveryBeacon = "LUMI-BEACON-V3 ";

    /// <summary>Header carrying the device token issued during pairing.</summary>
    public const string DeviceTokenHeader = "X-Lumi-Device-Token";

    /// <summary>Header carrying the stable client-generated device id.</summary>
    public const string DeviceIdHeader = "X-Lumi-Device-Id";

    /// <summary>Distinguishes Lumi pairing errors from a private gateway's expired sign-in.</summary>
    public const string ServerResponseHeader = "X-Lumi-Response";
    public const string ServerResponseValue = "remote";

    /// <summary>UTF-8 encoded leaf filename for a raw authenticated upload body.</summary>
    public const string UploadFileNameHeader = "X-Lumi-File-Name";

    /// <summary>How long a pairing code stays valid.</summary>
    public static readonly TimeSpan PairingCodeLifetime = TimeSpan.FromMinutes(5);
    /// <summary>How long a request to connect waits for the computer's owner.</summary>
    public static readonly TimeSpan PairingRequestLifetime = TimeSpan.FromMinutes(2);

    /// <summary>
    /// What a phone QR's link ends with, before its one-use invitation. A fragment never reaches a server, and the
    /// link the user can copy doesn't have it. The setup pages' scripts read it too.
    /// </summary>
    public const string InvitationFragment = "#lumi-pair=";
    public static bool IsPairingTicket(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    /// <summary>
    /// Detailed transcripts page by raw messages because every selected row can be rendered. Compact
    /// transcripts page by visible items instead: completed preambles and activity collapse to one
    /// work disclosure and must not consume the phone's conversation-history allowance individually.
    /// Retained work text still counts toward the source-text budget; live work stays chronological.
    /// Both modes keep raw-message cursor indexes so earlier pages remain gap- and overlap-free.
    /// </summary>
    public const int TranscriptWindowRawMessageLimit = 100;
    public const int InitialTranscriptWindowRawMessageLimit = 40;
    public const int CompactTranscriptWindowVisibleItemLimit = 400;
    public const int InitialCompactTranscriptWindowVisibleItemLimit = 48;

    /// <summary>
    /// Cumulative source-text budget for one transcript window. A single oversized message is still
    /// included so paging always advances; its projected strings are then truncated by the limits
    /// below.
    /// </summary>
    public const int TranscriptWindowTextBudgetCharacters = 128 * 1024;
    public const int CompactTranscriptWindowTextBudgetCharacters = 384 * 1024;

    public const int MobileUserTextLimit = 24 * 1024;
    public const int MobileAssistantTextLimit = 32 * 1024;
    public const int MobileReasoningTextLimit = 16 * 1024;
    public const int MobileTerminalTextLimit = 24 * 1024;
    public const int MobileToolInputLimit = 8 * 1024;
    public const int MobileToolOutputLimit = 24 * 1024;
    /// <summary>What an approval's card shows of a command. A longer one is read whole with its details.</summary>
    public const int MobileApprovalSubjectLimit = 1024;
    /// <summary>What a denial can tell Lumi to do instead.</summary>
    public const int MobileApprovalNoteLimit = 8 * 1024;
    public const int MobileQuestionTextLimit = 8 * 1024;
    public const int MobileQuestionOptionLimit = 4 * 1024;
    public const int MobileQuestionAnswerLimit = 8 * 1024;
    public const int MobileSourceSnippetLimit = 4 * 1024;
    public const int MobilePlanTextLimit = 24 * 1024;
    public const int MobileTranscriptTitleLimit = 4 * 1024;
    public const int MobileMetadataTextLimit = 2 * 1024;
    public const int MobileStatusTextLimit = 4 * 1024;
    public const int MobileIdentifierLimit = 512;
    public const int MobilePathLimit = 8 * 1024;
    public const int MobileUrlLimit = 8 * 1024;
    public const int MobileFileNameLimit = 1024;
    public const int MobileFileExtensionLimit = 128;
    public const int MobileSourceTitleLimit = 2 * 1024;
    public const int MobileStatusValueLimit = 512;

    public const int MobileQuestionOptionCountLimit = 32;
    public const int MobileSourceCountLimit = 100;
    public const int MobileAttachmentCountLimit = 24;
    public const int MobileInlineImageCountLimit = 8;
    public const int MobileToolCallCountLimit = 32;
    public const int MobileActivityToolCountLimit = 32;
    public const int MobileFileChangeCountLimit = 64;
    public const int MobileActivityToolInputLimit = 4 * 1024;
    public const int MobileActivityToolOutputLimit = 12 * 1024;
    /// <summary>
    /// A card's words in a transcript (more than a line of the widest card), the steps an opened card lists, and
    /// what a step was given or reported: in that list, then read alone. A console shows its last characters, as
    /// many as the desktop's does.
    /// </summary>
    public const int WorkCardTextLimit = 120;
    public const int WorkStepCountLimit = 120;
    public const int WorkStepListedTextLimit = 1024;
    public const int WorkStepTextLimit = 8 * 1024;
    public const int WorkConsoleTextLimit = 8 * 1024;
    public const int MobileStatusCollectionCountLimit = 32;
    /// <summary>Most rows of a kind a Workspace shows on another device.</summary>
    public const int WorkspaceRowLimit = 200;
    /// <summary>Most comments one message carries.</summary>
    public const int MobileCommentCountLimit = 32;
    public const int ChatPageSize = 120;
    public const int MaxChatPageSize = 240;
    public const int MobileLibraryPreviewLimit = 512;

    /// <summary>
    /// The line icons a launchpad starter can name (<see cref="RemoteLaunchpadStarter.Icon"/>), each one of Strata's
    /// icons on both ends. A phone draws a key it doesn't know as the last, <c>lightbulb</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> LaunchpadIcons =
    [
        "bookmark", "globe", "calendar", "people", "checklist", "target", "person", "tag", "overlap", "search",
        "question", "gift", "chat", "check-circle", "shield-check", "book", "mail", "reply", "wand", "share",
        "pencil", "document", "document-plus", "layers", "database", "folder", "files", "wallet", "retry", "bolt",
        "sliders", "plug", "shield", "copy", "bug", "beaker", "diff", "branch", "cube", "chats", "clock", "lightbulb"
    ];

    /// <summary>
    /// Hard UTF-8 JSON ceiling for a projected transcript. Detailed mode remains bounded by raw
    /// messages; compact mode is bounded by visible items and visible source text. Pathological
    /// metadata is compacted explicitly if the fully projected wire shape exceeds this independent
    /// response limit.
    /// </summary>
    public const int MobileTranscriptJsonByteLimit = 1_250_000;

    public const int MaxHandshakeJsonBytes = 64 * 1024;
    public const int MaxCommandResponseJsonBytes = 256 * 1024;
    public const int MaxSnapshotJsonBytes = 4 * 1024 * 1024;
    public const int MaxChatsJsonBytes = 3 * 1024 * 1024;
    public const int MaxLibraryJsonBytes = 4 * 1024 * 1024;
    public const int MaxLibraryItemJsonBytes = 2 * 1024 * 1024;
    public const int MaxFileSuggestionsJsonBytes = 128 * 1024;
    public const int MaxGitJsonBytes = 768 * 1024;
    public const int MaxChatDetailsJsonBytes = MaxGitJsonBytes;
    public const int GitFileLimit = 200;
    public const int GitDiffCharacterLimit = 96 * 1024;
    public const int GitDiffLineLimit = 2000;
    public const int MaxActivityJsonBytes = 768 * 1024;
    public const long MaxMarkdownImageBytes = 20L * 1024 * 1024;
    // Snapshot/library payloads are compact single-line JSON. The SSE reader and queue must accept
    // every payload the protocol permits, plus the small event/data framing overhead.
    public const int MaxSseLineBytes = MaxSnapshotJsonBytes + 1024;
    public const int MaxSseFrameBytes = MaxSnapshotJsonBytes + 16 * 1024;

    public const string MobileTruncationMarker =
        "\n\n[truncated on mobile; open desktop for full output]";

    /// <summary>Keeps a wire string within a mobile-safe ceiling while making data loss explicit.</summary>
    public static string? TruncateForMobile(string? value, int maxCharacters)
    {
        if (value is null || value.Length <= maxCharacters)
            return value;

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxCharacters, MobileTruncationMarker.Length);

        var prefixLength = maxCharacters - MobileTruncationMarker.Length;
        if (prefixLength > 0 && char.IsHighSurrogate(value[prefixLength - 1]))
            prefixLength--;

        return string.Concat(
            value.AsSpan(0, prefixLength),
            MobileTruncationMarker.AsSpan());
    }

    /// <summary>True for Tailscale's IPv4 CGNAT and IPv6 ULA address ranges.</summary>
    public static bool IsTailscaleAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 100 && bytes[1] is >= 64 and <= 127;
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return false;

        var bytesV6 = address.GetAddressBytes();
        return bytesV6[0] == 0xfd
               && bytesV6[1] == 0x7a
               && bytesV6[2] == 0x11
               && bytesV6[3] == 0x5c
               && bytesV6[4] == 0xa1
               && bytesV6[5] == 0xe0;
    }

    public static class Routes
    {
        /// <summary>Unauthenticated: reports protocol version, host name and pairing state.</summary>
        public const string Hello = "/lumi/hello";

        /// <summary>The user's other available computers, which only a computer can look up on some networks.</summary>
        public const string Computers = "/lumi/computers";

        /// <summary>Unauthenticated: exchanges a pairing code for a long-lived device token.</summary>
        public const string Pair = "/lumi/pair";

        /// <summary>Authenticated phone renewal on the desktop's active private Dev Tunnel.</summary>
        public const string TunnelAccess = "/lumi/tunnel-access";
        /// <summary>Browser handoff for an invited or already paired native phone.</summary>
        public const string TunnelSignIn = "/lumi/tunnel-sign-in";

        /// <summary>Authenticated snapshot of everything the client needs to render.</summary>
        public const string Snapshot = "/lumi/snapshot";

        /// <summary>Authenticated Server-Sent Events stream of live updates.</summary>
        public const string Events = "/lumi/events";

        /// <summary>
        /// Authenticated Server-Sent Events stream carrying only phone notifications. It sends no
        /// snapshot and stays quiet between notifications, so a phone can keep it open in the
        /// background for as long as notifications are on.
        /// </summary>
        public const string Notifications = "/lumi/notifications";
        /// <summary>Updates which live entities the current device wants pushed over SSE.</summary>
        public const string Subscription = "/lumi/subscription";

        /// <summary>Authenticated chat list.</summary>
        public const string Chats = "/lumi/chats";

        /// <summary>Authenticated full editable library item.</summary>
        public const string LibraryItem = "/lumi/library-item";

        /// <summary>Authenticated bounded file autocomplete for an explicit chat or project.</summary>
        public const string FileSuggestions = "/lumi/file-suggestions";
        public const string PromptCompletion = "/lumi/prompt-completion";
        public const string SideQuestion = "/lumi/side-question";
        public const string GitChanges = "/lumi/git-changes";
        public const string GitDiff = "/lumi/git-diff";
        public const string BrowserTicket = "/lumi/browser/ticket";
        public const string BrowserLive = "/lumi/browser/live";
        public const string BrowserDownload = "/lumi/browser/download";

        /// <summary>Authenticated transcript read: <c>/lumi/transcript?chatId=...</c></summary>
        public const string Transcript = "/lumi/transcript";

        /// <summary>
        /// Authenticated read of what a chat's header opens: <c>?chatId=...&amp;part=facts|context|running|checkout</c>.
        /// <c>refresh=true</c> asks the chat's session for the context again; <c>open=</c> names the running tasks whose
        /// output the phone shows. An answer that is still busy is asked for again. Its Workspace is <c>part=workspace</c>
        /// (<see cref="Capabilities.WorkspaceV1"/>), <c>strategy</c> reads the page shared by related chats, and
        /// <c>edit|skill</c> reads what one of the rows opens (<c>item=</c>).
        /// </summary>
        public const string ChatDetails = "/lumi/chat-details";

        /// <summary>Authenticated technical details for one compact activity summary.</summary>
        public const string Activity = "/lumi/activity";
        public const string Sources = "/lumi/sources";
        public const string MarkdownImage = "/lumi/markdown-image";

        /// <summary>
        /// Authenticated picture of one option in an answer's explorer, by chat, message, block and
        /// option identity: the option's own image, else its link's preview, which the desktop finds
        /// so a phone never reads the pages itself.
        /// </summary>
        public const string ExplorerPicture = "/lumi/explorer-picture";

        /// <summary>Authenticated announced-file download by chat/message identity.</summary>
        public const string File = "/lumi/file";

        /// <summary>Authenticated command endpoint: <c>{ action, arguments }</c>.</summary>
        public const string Command = "/lumi/command";

        /// <summary>
        /// Authenticated file upload: a raw <c>application/octet-stream</c> body with the leaf
        /// filename in <see cref="UploadFileNameHeader"/>, returning the absolute path on the PC.
        ///
        /// <para>Lumi reads files by path — it runs on the PC and has the filesystem. So attaching
        /// something from the phone means getting the bytes onto the PC first and then telling Lumi
        /// where they landed. Raw bytes avoid the several-hundred-megabyte base64/JSON peak that can
        /// otherwise kill a phone near the upload ceiling.</para>
        /// </summary>
        public const string Upload = "/lumi/upload";

        /// <summary>
        /// Authenticated dictation: a raw body of the phone's audio as it records (<see cref="RemoteVoice"/>), in
        /// numbered pieces of one dictation (<see cref="RemoteVoice.Query"/>). The PC transcribes on its own speech
        /// model while the user speaks and answers the last piece with the words heard.
        /// </summary>
        public const string Voice = "/lumi/voice";
    }

    /// <summary>
    /// Additive protocol features. Clients enable behavior by capability rather than assuming every
    /// future server version has an identical feature set.
    /// </summary>
    public static class Capabilities
    {
        public const string ScopedEventsV1 = "scoped-events-v1";
        public const string CompactTranscriptV1 = "compact-transcript-v1";
        public const string FileSuggestionsV1 = "file-suggestions-v1";
        public const string PromptCompletionV1 = "prompt-completion-v1";
        public const string GitChangesV1 = "git-changes-v1";
        public const string LiveBrowserV1 = "live-browser-v1";
        public const string InteractiveResponsesV1 = "interactive-responses-v1";
        public const string MessageEditingV1 = "message-editing-v1";
        public const string ChatReadStateV1 = "chat-read-state-v1";

        /// <summary>
        /// A latest-window transcript request may carry the <see cref="RemoteTranscript.TranscriptVersion"/>
        /// the phone already shows (<c>known=</c>). An identical projection is answered with
        /// <see cref="RemoteTranscript.IsUnchanged"/> and the live status only.
        /// </summary>
        public const string ConditionalTranscriptV1 = "conditional-transcript-v1";

        /// <summary>
        /// A background subscription stays quiet, and switching it back to foreground makes the
        /// desktop push a ping immediately, so a phone can keep its stream through a short app switch
        /// and still prove the stream is alive when it returns.
        /// </summary>
        public const string ResumePingV1 = "resume-ping-v1";

        /// <summary>
        /// The settings carry the desktop picker's rows (<see cref="RemoteSettings.ModelOptions"/>) and
        /// <see cref="Actions.PinModel"/> pins or unpins a model, so the phone shares the desktop's pins.
        /// </summary>
        public const string ModelPinsV1 = "model-pins-v1";

        /// <summary>
        /// Replies and questions reach the phone while the user is away from the PC: the desktop serves
        /// <see cref="Routes.Notifications"/> to the app, pushes to a browser that handed it a push
        /// subscription (<see cref="Actions.RegisterWebPush"/>), and <see cref="Actions.TestNotification"/>
        /// sends one now.
        /// </summary>
        public const string PhoneNotificationsV1 = "phone-notifications-v1";

        /// <summary>The desktop serves options' pictures for explorers at <see cref="Routes.ExplorerPicture"/>.</summary>
        public const string ExplorerPicturesV1 = "explorer-pictures-v1";

        /// <summary>
        /// The new chat's launchpad reaches the phone whole (<see cref="RemoteNewChatExperience.Tabs"/>, For you per
        /// place, the starters with Just chat among them, their icons and the default model, the new starter card's
        /// places), and the phone keeps, names, hides or retunes starters and tells the PC which conversation starters it
        /// picks (<see cref="Actions.KeepSetup"/>, <see cref="Actions.HideSetup"/>, <see cref="Actions.RetuneSetup"/>,
        /// <see cref="Actions.UseStarter"/>). A PC with the earlier launchpad sent tabs without starter icons.
        /// </summary>
        public const string LaunchpadV2 = "launchpad-v2";
        public const string ScopedPayloadsV1 = "scoped-payloads-v1";

        /// <summary>
        /// Per-message execution strategies (<see cref="RunOptions"/>: Autopilot, Parallel, Research) travel on chat
        /// status drafts, sent user messages, <see cref="Actions.ConfigureChat"/>, and <see cref="Actions.SendMessage"/>.
        /// </summary>
        public const string RunOptionsV1 = "run-options-v1";
        public const string ChatReferencesV1 = "chat-references-v1";

        /// <summary>
        /// My Lumi reaches the phone as a chat of bubbles: <see cref="RemoteChat.IsCompanion"/> and
        /// <see cref="RemoteChat.Companion"/> name it, its transcript (<see cref="RemoteTranscript.IsCompanion"/>) holds
        /// only the messages it shows, with their reactions, edits and quotes, and <see cref="Actions.ReactToMessage"/>
        /// reacts to one. A phone without it shows the same chat as an ordinary one.
        /// </summary>
        public const string CompanionChatV1 = "companion-chat-v1";

        /// <summary>Meet, edit and turn off My Lumi from a paired device, using the PC's saved profile.</summary>
        public const string CompanionSetupV1 = "companion-setup-v1";

        /// <summary>
        /// Chats nest one level as on the PC: a sub-chat names its parent (<see cref="RemoteChat.ParentChatId"/>), a
        /// parent counts its sub-chats (<see cref="RemoteChat.SubChatCount"/>), and each family comes in one page. The
        /// phone starts sub-chats (<see cref="Actions.CreateSubChat"/>), moves one to the top level
        /// (<see cref="Actions.PromoteSubChat"/>), and deletes a parent with the sub-chats its confirmation counted
        /// (<see cref="Actions.DeleteChat"/> with <c>subChatCount</c>).
        /// </summary>
        public const string SubChatsV1 = "sub-chats-v1";
        /// <summary>Project-scoped filter counts, any-of tags, status and status grouping on the paged chat list.</summary>
        public const string ChatFiltersV1 = "chat-filters-v1";
        /// <summary>The inbox counts active and paused chats and offers the desktop's two bulk actions.</summary>
        public const string BulkChatPauseV1 = "bulk-chat-pause-v1";
        /// <summary>Every chat can be marked as read at once (<see cref="Actions.MarkAllChatsRead"/>), as from the desktop's inbox.</summary>
        public const string MarkAllReadV1 = "mark-all-read-v1";

        /// <summary>
        /// The PC turns the phone's voice into text: the phone streams what it records to <see cref="Routes.Voice"/>,
        /// asks whether the speech model is ready (<see cref="Actions.VoiceStatus"/>) and has the PC download it
        /// (<see cref="Actions.InstallVoice"/>).
        /// </summary>
        public const string VoiceInputV1 = "voice-input-v1";
        public const string ChatDefaultsV1 = "chat-defaults-v1";

        /// <summary>
        /// The phone replies to an answer, or to words of it (<see cref="RemoteCommand.ReplyTo"/>), and comments on parts
        /// of answers (<see cref="RemoteCommand.Comments"/>, which a message can carry with no words of its own); the PC
        /// frames them for the model as its own composer does. A user message shows what it quoted
        /// (<see cref="RemoteTranscriptItem.QuoteText"/>, <see cref="RemoteTranscriptItem.Comments"/>).
        /// </summary>
        public const string RepliesCommentsV1 = "replies-comments-v1";
        public const string SideQuestionsV1 = "side-questions-v1";

        /// <summary>
        /// The desktop can be one of the user's devices: it keeps one <see cref="RemoteHello.HostId"/>, can be listed on
        /// the network, lets its owner allow a connection by comparing a number (<see cref="RemotePairMethod.Request"/>),
        /// and works with another desktop, whose windows each hold their own subscription
        /// (<see cref="RemoteEventSubscription.WindowId"/>).
        /// </summary>
        public const string DevicesV1 = "devices-v1";
        /// <summary>Desktop file previews can request the document's explicitly shared resources.</summary>
        public const string FilePreviewV1 = "file-preview-v1";

        /// <summary>
        /// Lumi's work reaches the phone as the desktop's own cards: a compact transcript asked for with
        /// <c>work=cards</c> gives each run of work its <see cref="RemoteTranscriptItem.Cards"/> and each fold as one card,
        /// and <see cref="Routes.Activity"/> asked the same way reads what one card holds, or one of its steps with all of it
        /// (<c>step=</c>), or what one of the files it lists became (<c>diff=</c> with its place in that list). What grows
        /// while a card is open is streamed (<see cref="RemoteEventSubscription.OpenWork"/>). A refresh can also leave out
        /// whole turns and the first rows of a long one (<see cref="RemoteTranscriptBaseline"/>).
        /// </summary>
        public const string WorkCardsV1 = "work-cards-v1";

        /// <summary>
        /// A chat's header is the desktop's: its status sums up what runs (<see cref="RemoteChatStatus.Running"/>), what its
        /// pills open is read at <see cref="Routes.ChatDetails"/>, and the phone can compact it
        /// (<see cref="Actions.CompactContext"/>) and pause or resume it (<see cref="Actions.SetChatPaused"/>).
        /// </summary>
        public const string ChatHeaderV1 = "chat-header-v1";

        /// <summary>
        /// A chat's Workspace can be read (<see cref="RemoteWorkspace"/> at <see cref="Routes.ChatDetails"/>), and
        /// <see cref="Routes.Activity"/> tells where any of a chat's messages shows (<see cref="PlaceOfMessage"/>) and reads an
        /// agent by the message that gave it the work.
        /// </summary>
        public const string WorkspaceV1 = "workspace-v1";

        public static IReadOnlyList<string> Required { get; } = [ScopedEventsV1];
        public static IReadOnlyList<string> Server { get; } =
        [
            ScopedEventsV1,
            CompactTranscriptV1,
            FileSuggestionsV1,
            PromptCompletionV1,
            GitChangesV1,
            InteractiveResponsesV1,
            ConditionalTranscriptV1,
            ResumePingV1,
            ModelPinsV1,
            MessageEditingV1,
            ChatReadStateV1,
            PhoneNotificationsV1,
            ExplorerPicturesV1,
            LaunchpadV2,
            ScopedPayloadsV1,
            RunOptionsV1,
            ChatReferencesV1,
            CompanionChatV1,
            CompanionSetupV1,
            SubChatsV1,
            ChatFiltersV1,
            BulkChatPauseV1,
            MarkAllReadV1,
            VoiceInputV1,
            ChatDefaultsV1,
            RepliesCommentsV1,
            SideQuestionsV1,
            DevicesV1,
            FilePreviewV1,
            WorkCardsV1,
            ChatHeaderV1,
            WorkspaceV1
        ];
    }

    public static class ChatDefaults
    {
        public const string Model = "model";
        public const string Quality = "quality";
        public const string ResponseDetail = "responseDetail";
        public const string SuggestFollowUps = "suggestFollowUps";
    }

    public static class MyLumiOperations
    {
        public const string Meet = "meet";
        public const string Edit = "edit";
        public const string TurnOff = "turn_off";
        public const string DismissInvite = "dismiss_invite";
    }

    /// <summary>
    /// Canonical per-message execution strategy tokens shared across desktop and mobile.
    /// Autopilot and Parallel may combine. Research and chat strategies are exclusive.
    /// </summary>
    public static class RunOptions
    {
        public const string Autopilot = "Autopilot";
        public const string Parallel = "Parallel";
        public const string Research = "Research";
        public const string Factory = "Factory";

        public static string? Canonicalize(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            return raw.Trim() switch
            {
                var value when value.Equals(Autopilot, StringComparison.OrdinalIgnoreCase) => Autopilot,
                var value when value.Equals(Parallel, StringComparison.OrdinalIgnoreCase) => Parallel,
                var value when value.Equals(Research, StringComparison.OrdinalIgnoreCase) => Research,
                var value when value.Equals(Factory, StringComparison.OrdinalIgnoreCase) => Factory,
                _ => null
            };
        }

        public static List<string> Normalize(IEnumerable<string?>? values)
        {
            if (values is null)
                return [];

            var hasAutopilot = false;
            var hasParallel = false;
            var hasResearch = false;
            foreach (var raw in values)
            {
                switch (Canonicalize(raw))
                {
                    case Autopilot: hasAutopilot = true; break;
                    case Parallel: hasParallel = true; break;
                    case Research: hasResearch = true; break;
                    case Factory: return [Factory];
                }
            }

            if (hasResearch)
                return [Research];

            var result = new List<string>(2);
            if (hasAutopilot) result.Add(Autopilot);
            if (hasParallel) result.Add(Parallel);
            return result;
        }

        public static string Format(IEnumerable<string?>? values) =>
            string.Join('\n', Normalize(values));

        public static List<string> Parse(string? raw) =>
            string.IsNullOrWhiteSpace(raw)
                ? []
                : Normalize(raw.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    /// <summary>
    /// Snapshot sections a client can already hold. A request names the versions it has
    /// (<c>known=chats:v,library:v,settings:v</c>) and the desktop omits matching sections, listing
    /// them in <see cref="RemoteSnapshot.UnchangedSections"/>.
    /// </summary>
    public static class SnapshotSections
    {
        public const string Chats = "chats";
        public const string Library = "library";
        public const string Settings = "settings";

        /// <summary>Upper bound for a client-supplied <c>known=</c> query value.</summary>
        public const int MaxKnownQueryLength = 256;

        public static string FormatKnown(IReadOnlyDictionary<string, string> versions) =>
            string.Join(',', versions
                .Where(static pair => IsSection(pair.Key) && IsVersion(pair.Value))
                .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => $"{pair.Key}:{pair.Value}"));

        public static Dictionary<string, string> ParseKnown(string? value)
        {
            var versions = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(value) || value.Length > MaxKnownQueryLength)
                return versions;

            foreach (var entry in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var separator = entry.IndexOf(':');
                if (separator <= 0)
                    continue;

                var section = entry[..separator];
                var version = entry[(separator + 1)..];
                if (IsSection(section) && IsVersion(version))
                    versions[section] = version;
            }

            return versions;
        }

        private static bool IsSection(string value) => value is Chats or Library or Settings;

        private static bool IsVersion(string value) =>
            value.Length is > 0 and <= 64 && value.All(static character => char.IsAsciiLetterOrDigit(character));
    }

    /// <summary>
    /// Phone streaming cadence requested through <see cref="RemoteEventSubscription.StreamIntervalMs"/>.
    /// Zero keeps the desktop's own cadence; the desktop clamps larger values.
    /// </summary>
    public const int MobileStreamIntervalMs = 150;
    public const int MaxStreamIntervalMs = 1000;

    /// <summary>Upper bound for a client-supplied transcript version token.</summary>
    public const int MaxTranscriptVersionLength = 128;

    /// <summary>Largest upload the desktop will accept, so a phone cannot exhaust its disk.</summary>
    public const long MaxUploadBytes = 64L * 1024 * 1024;
    public const long MaxUploadBytesPerDevice = 256L * 1024 * 1024;
    public const long MaxUploadBytesTotal = 1024L * 1024 * 1024;

    /// <summary>Largest produced file the phone will download into its app cache.</summary>
    public const long MaxDownloadBytes = 64L * 1024 * 1024;
    public const long MaxDesktopPreviewBytes = 256L * 1024 * 1024;

    /// <summary>The answers an approval card can offer.</summary>
    public static class ApprovalAnswers
    {
        public const string Allow = "allow";
        public const string AllowForChat = "allow_chat";
        public const string AllowForProject = "allow_project";
        public const string TurnOffSandbox = "sandbox_off";
        public const string Deny = "deny";
    }

    /// <summary>Command verbs accepted by <see cref="Routes.Command"/>.</summary>
    public static class Actions
    {
        /// <summary>
        /// Notifications reach a phone itself, and the speech model is downloaded for a phone's dictation.
        /// A paired computer may send every other action.
        /// </summary>
        public static bool IsPhoneOnly(string action) => action is
            TestNotification or RegisterWebPush or UnregisterWebPush or InstallVoice or CancelVoiceInstall;

        public const string CreateChat = "create_chat";
        /// <summary>
        /// Acknowledges a visible transcript without activating the desktop surface.
        /// A deliberate reopen can acknowledge a matching <c>mobileUnreadMark</c>.
        /// </summary>
        public const string OpenChat = "open_chat";
        public const string SetChatUnread = "set_chat_unread";
        public const string DeleteChat = "delete_chat";
        public const string RenameChat = "rename_chat";
        public const string PinChat = "pin_chat";
        public const string SetAllChatsPaused = "set_all_chats_paused";
        public const string MarkAllChatsRead = "mark_all_chats_read";
        /// <summary>Pauses the chat (<c>paused=true</c>), or resumes a paused or interrupted one.</summary>
        public const string SetChatPaused = "set_chat_paused";
        /// <summary>Discards only the pause identified by the chat status's pauseId.</summary>
        public const string CancelPausedTask = "cancel_paused_task";
        /// <summary>
        /// Starts summarizing the chat's older history to make room in its context window, as Compact now does. The answer
        /// doesn't wait for it: the context part of <see cref="Routes.ChatDetails"/> stays busy until it is done.
        /// </summary>
        public const string CompactContext = "compact_context";
        /// <summary>
        /// Starts a sub-chat under <c>chatId</c>'s family (a sub-chat's parent when <c>chatId</c> is one) without opening it
        /// on the PC. It takes the parent's project, agent, model and checkout; its result's <c>ChatId</c> is the sub-chat.
        /// </summary>
        public const string CreateSubChat = "create_sub_chat";
        /// <summary>Moves the sub-chat <c>chatId</c> out of its family to the top level, as Move to Top Level does.</summary>
        public const string PromoteSubChat = "promote_sub_chat";
        public const string SendMessage = "send_message";
        public const string QueueMessage = "queue_message";
        public const string SendSteeredNow = "send_steered_now";
        /// <summary>
        /// Takes a message (<c>messageId</c>) still on its way into the running reply back into the queue, to be
        /// sent after the reply, as Move to queue beside it on the PC does. Offered while
        /// <see cref="RemoteTranscriptItem.CanWithdraw"/>.
        /// </summary>
        public const string QueueSteeredMessage = "queue_steered_message";
        /// <summary>Takes such a message (<c>messageId</c>) back unsent, as Cancel beside it on the PC does.</summary>
        public const string RemoveSteeredMessage = "remove_steered_message";
        /// <summary>
        /// Takes such a message (<c>messageId</c>) back unsent for the phone's composer, in one step that never
        /// leaves it where it could be sent, and returns it whole in <see cref="RemoteCommandResult.Text"/>.
        /// Offered while <see cref="RemoteTranscriptItem.CanEditSteer"/>. Asking again with the same request id
        /// after a lost answer gets the same answer, message included.
        /// </summary>
        public const string EditSteeredMessage = "edit_steered_message";
        /// <summary>Steers a queued message (<c>messageId</c>) into the running reply now.</summary>
        public const string SteerQueuedMessage = "steer_queued_message";
        /// <summary>
        /// Takes a queued message (<c>messageId</c>) out of the queue without sending it. It succeeds
        /// whenever the message has left the queue unsent, so asking again after a lost answer still
        /// succeeds; it fails once the message has been sent.
        /// </summary>
        public const string RemoveQueuedMessage = "remove_queued_message";
        /// <summary>
        /// Returns a queued message (<c>messageId</c>) whole in <see cref="RemoteCommandResult.Text"/>
        /// and leaves it queued. Edit on the phone copies the message this way before
        /// <see cref="RemoveQueuedMessage"/> takes it out, so a lost answer cannot lose it.
        /// </summary>
        public const string GetQueuedMessage = "get_queued_message";
        public const string EditMessage = "edit_message";
        /// <summary>Retries the terminal failure identified by errorId, never an edit of a user message.</summary>
        public const string RetryError = "retry_error";
        public const string StopGeneration = "stop_generation";
        public const string RevokeDevice = "revoke_device";
        public const string AnswerQuestion = "answer_question";
        /// <summary>
        /// Answers what waits for approval (<c>approvalId</c>) with one of the <see cref="ApprovalAnswers"/> its card offers
        /// (<c>answer</c>). A denial can carry a <c>note</c> that tells Lumi what to do instead. How the request stands then
        /// comes back in <see cref="RemoteCommandResult.Approval"/>; one that already has an answer fails.
        /// </summary>
        public const string AnswerApproval = "answer_approval";
        /// <summary>Returns an approval's details (<c>approvalId</c>) in <see cref="RemoteCommandResult.Text"/>.</summary>
        public const string GetApprovalDetails = "get_approval_details";
        public const string UpdateInteraction = "update_interaction";

        /// <summary>
        /// Sets composer configuration on the open chat — model, reasoning effort, context-window
        /// tier, agent, project, and skill / MCP attachment. Only the arguments present are applied,
        /// so the phone can change one picker without echoing the whole configuration back.
        /// </summary>
        public const string ConfigureChat = "configure_chat";

        /// <summary>Continues the running reply on its queued model. Requires <c>chatId</c> and <c>model</c>.</summary>
        public const string SwitchModelNow = "switch_model_now";

        public const string ConfigureFeature = "configure_feature";

        /// <summary>
        /// Pins (<c>pinned=true</c>) or unpins a <c>model</c> in the model picker. Pins are the
        /// desktop's app-wide favorites, listed first in every picker on the PC and the phone.
        /// </summary>
        public const string PinModel = "pin_model";
        public const string SetChatDefault = "set_chat_default";

        /// <summary>
        /// Sends a test notification to the requesting phone at once, whether or not the user is at the
        /// PC, so the phone can prove the whole path works.
        /// </summary>
        public const string TestNotification = "test_notification";

        /// <summary>
        /// Hands the PC this browser's Web Push subscription (<c>endpoint</c>, <c>p256dh</c>, <c>auth</c>),
        /// made with <see cref="RemoteSettings.WebPushKey"/>. The PC then pushes notifications to it
        /// through the browser's own push service; registering again replaces it.
        /// </summary>
        public const string RegisterWebPush = "register_web_push";

        /// <summary>Forgets the requesting browser's Web Push subscription.</summary>
        public const string UnregisterWebPush = "unregister_web_push";

        /// <summary>
        /// Keeps a starter on new chats (<c>kept=true</c>, after the user's others) or lets it go (<c>kept=false</c>). It
        /// is named whole: <c>projectId</c>, <c>agentId</c>, <c>worktree</c>, and its <c>model</c> and <c>effort</c> unless
        /// it starts with the default model; the phone names a model and effort as the model picker shows them
        /// (<c>model</c>, and <c>quality</c>, empty for a model without efforts), and a draft on the PC's default model is
        /// kept on the default model unless <c>ownModel=true</c> says the model was chosen for the starter. Keeping a
        /// recipe kept already keeps it once; a starter made in the new starter sheet, under its <c>name</c> and
        /// <c>icon</c> (one of <see cref="RemoteProtocol.LaunchpadIcons"/>; empty for its place's), joins any other kept
        /// the same way. A kept starter is also named by its <c>id</c> (<see cref="RemoteChatSetup.Id"/>), which picks it
        /// out from another kept the same way.
        /// </summary>
        public const string KeepSetup = "keep_setup";

        /// <summary>Stops suggesting a learned starter's place, named as for <see cref="KeepSetup"/>. Just chat stays.</summary>
        public const string HideSetup = "hide_setup";

        /// <summary>
        /// Changes a starter, named as for <see cref="KeepSetup"/>, from now on, which keeps a learned one: its checkout
        /// (<c>toWorktree</c>), its model (<c>toModel</c>, with the effort this computer picks for it, or
        /// <c>toDefaultModel=true</c>), its effort as the model picker names it (<c>toQuality</c>, for <c>toModel</c> or
        /// the model it has; a Copilot Fusion tier is one), its name (<c>toName</c>; empty for its place's) and its icon
        /// (<c>toIcon</c>, one of <see cref="RemoteProtocol.LaunchpadIcons"/>; empty for its place's badge). A kept
        /// starter named by its <c>id</c> changes as the PC holds it, so only what is asked changes.
        /// </summary>
        public const string RetuneSetup = "retune_setup";

        /// <summary>The user picked a starter (<c>id</c>) for a new chat in a project (<c>projectId</c>) or none.</summary>
        public const string UseStarter = "use_starter";

        /// <summary>
        /// Reacts to a message in My Lumi (<c>chatId</c>, <c>messageId</c>) with an <c>emoji</c>; the same emoji
        /// again takes the reaction back. Lumi hears of a reaction to its own words with the next message.
        /// </summary>
        public const string ReactToMessage = "react_to_message";
        public const string ConfigureMyLumi = "configure_my_lumi";

        /// <summary>Whether the PC's speech model is ready for dictation: <see cref="RemoteCommandResult.Voice"/>.</summary>
        public const string VoiceStatus = "voice_status";

        /// <summary>
        /// Starts the speech model's one-time download on the PC, which carries on without the phone; asking again
        /// while it runs changes nothing. Answers like <see cref="VoiceStatus"/>.
        /// </summary>
        public const string InstallVoice = "install_voice";

        /// <summary>Stops a download <see cref="InstallVoice"/> started, leaving nothing half-saved.</summary>
        public const string CancelVoiceInstall = "cancel_voice_install";
    }

    /// <summary>Discriminators for <see cref="RemoteNotification.Kind"/>.</summary>
    public static class NotificationKinds
    {
        /// <summary>Lumi finished a reply.</summary>
        public const string Reply = "reply";

        /// <summary>Lumi asked a question.</summary>
        public const string Question = "question";

        /// <summary>Lumi waits for a form or a pick from a shortlist.</summary>
        public const string Input = "input";

        /// <summary>Lumi waits for an approval, which is given on the PC.</summary>
        public const string Approval = "approval";

        /// <summary>A test the user asked for.</summary>
        public const string Test = "test";
    }

    /// <summary>
    /// How often the desktop writes a ping to a quiet notification stream. A phone holds this stream
    /// in the background and every ping wakes its radio, so pings are rare: they only prove the stream
    /// is alive. A network change on the phone reconnects at once without waiting for one.
    /// </summary>
    public static readonly TimeSpan NotificationPingInterval = TimeSpan.FromMinutes(15);

    /// <summary>
    /// A notification stream silent for this long is treated as dead and reopened: two missed pings,
    /// with room for a phone that Android let sleep through one.
    /// </summary>
    public static readonly TimeSpan NotificationSilenceDeadline = TimeSpan.FromMinutes(35);

    public const int MobileNotificationTextLimit = 1024;
    public const int MobileNotificationTitleLimit = 256;

    /// <summary>
    /// Most suggested messages a reply's notification offers, and the most characters in each. A suggestion
    /// is sent as written, so a longer one is left out rather than cut; this fits the user's usual replies,
    /// which Lumi reuses word for word.
    /// </summary>
    public const int MobileNotificationSuggestionCount = 3;
    public const int MobileNotificationSuggestionLimit = 160;

    /// <summary>Most notifications a phone is sent at once; older ones give way to newer.</summary>
    public const int MobileNotificationCountLimit = 24;

    /// <summary>Event names emitted on the SSE stream.</summary>
    public static class Events
    {
        /// <summary>Full snapshot, always sent first on a fresh stream.</summary>
        public const string Snapshot = "snapshot";

        /// <summary>Chat list / grouping changed.</summary>
        public const string Chats = "chats";

        /// <summary>Busy / streaming / status / token usage of a chat changed.</summary>
        public const string ChatStatus = "chat-status";

        public const string ChatCopilotUsage = "chat-copilot-usage";

        /// <summary>A chat transcript changed and should be refetched.</summary>
        public const string TranscriptInvalidated = "transcript-invalidated";
        public const string FilePreview = "file-preview";

        /// <summary>Hot streaming text for the active assistant message.</summary>
        public const string StreamDelta = "stream-delta";

        /// <summary>A library collection (projects/skills/lumis/...) changed.</summary>
        public const string Library = "library";

        /// <summary>Copilot connection state changed.</summary>
        public const string Connection = "connection";

        /// <summary>Keep-alive comment ping.</summary>
        public const string Ping = "ping";
        public const string ChatListState = "chat-list-state";
        public const string Launchpad = "launchpad";

        /// <summary>
        /// Every notification still waiting: <see cref="RemoteNotificationSync"/>. First on a
        /// notification stream; the phone takes down any it shows that are not listed.
        /// </summary>
        public const string NotificationSync = "notification-sync";

        /// <summary>A new or changed notification: <see cref="RemoteNotification"/>.</summary>
        public const string Notification = "notification";

        /// <summary>Notifications dealt with elsewhere: <see cref="RemoteNotificationDismissal"/>.</summary>
        public const string NotificationsDismissed = "notifications-dismissed";
    }

    /// <summary>Library resource names accepted by <see cref="Actions.ConfigureFeature"/>.</summary>
    public static class Resources
    {
        public const string Projects = "projects";
        public const string Skills = "skills";
        public const string Lumis = "lumis";
        public const string Mcps = "mcps";
        public const string Memories = "memories";
        public const string Jobs = "jobs";
    }

    /// <summary>
    /// In place of a step of a card (<c>step=</c> at <see cref="Routes.Activity"/>): asks where a message shows, which can be
    /// among the steps of a card or behind a fold. One that shows nothing itself, such as an intent, is where the next one is.
    /// </summary>
    public const string PlaceOfMessage = "place";

    /// <summary>What a <see cref="RemoteWorkCard"/> is.</summary>
    public static class WorkCardKinds
    {
        public const string Reasoning = "reasoning";
        /// <summary>One finished step, as a chip that opens onto its details.</summary>
        public const string Step = "step";
        /// <summary>One step while it is at work, as its own row (<see cref="RemoteWorkCard.Steps"/>).</summary>
        public const string StepAtWork = "step-at-work";
        /// <summary>Steps taken together.</summary>
        public const string Group = "group";
        /// <summary>An agent at part of the work, as a line of its own (<see cref="RemoteWorkCard.Agents"/>).</summary>
        public const string Agent = "agent";
        /// <summary>Agents at work together, as one card.</summary>
        public const string Agents = "agents";
        /// <summary>A skill Lumi loaded there, by its name; <see cref="RemoteWorkCard.Meta"/> says what it does.</summary>
        public const string Skill = "skill";
        /// <summary>A chat Lumi started or wrote to there (<see cref="RemoteWorkCard.ChatId"/>).</summary>
        public const string Chat = "chat";
        /// <summary>The desktop's history row over earlier work, "Worked for 2m 14s · 1 failed", which opens onto its rows.</summary>
        public const string Fold = "fold";
    }

    /// <summary>Discriminators for <see cref="RemoteTranscriptItem.Kind"/>.</summary>
    public static class ItemKinds
    {
        public const string User = "user";
        public const string Assistant = "assistant";
        public const string Reasoning = "reasoning";
        public const string ToolGroup = "tool-group";
        public const string Tool = "tool";
        public const string Terminal = "terminal";
        public const string Question = "question";
        public const string Input = "input";
        public const string Error = "error";
        public const string Typing = "typing";
        public const string Activity = "activity";

        /// <summary>A file Lumi produced and announced, shown as a tappable attachment chip.</summary>
        public const string File = "file";

        /// <summary>A chat My Lumi started or handed work to, as a card that opens it (<c>LinkedChatId</c>, <c>Label</c>).</summary>
        public const string Chat = "chat";
    }
}
