#if DEBUG || LUMI_MOBILE_SMOOTHNESS
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;

namespace Lumi.Mobile.Smoothness;

/// <summary>A deterministic, paged PC in memory. No model, pairing, disk profile or real network is used.</summary>
internal sealed class MobileSmoothnessFixture : HttpMessageHandler
{
    internal const string Version = "mobile-smoothness-v14";
    internal const int MaxDelayMs = 10_000;
    internal const int ChatCount = 1800;
    internal const int TurnCount = 6000;
    internal const int ModelCount = 72;
    private static readonly DateTimeOffset Date = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] Kinds = ["plain", "rich", "code", "mixed"];
    private static readonly string[] Capabilities =
    [
        RemoteProtocol.Capabilities.ScopedEventsV1,
        RemoteProtocol.Capabilities.CompactTranscriptV1,
        RemoteProtocol.Capabilities.WorkCardsV1,
        RemoteProtocol.Capabilities.ConditionalTranscriptV1,
        RemoteProtocol.Capabilities.ModelPinsV1,
        RemoteProtocol.Capabilities.ChatReferencesV1,
        RemoteProtocol.Capabilities.ChatDefaultsV1
    ];

    internal const string SentUserId = "sent-user";
    internal const string ReplyStart = "The chat stays in place.";
    internal const string ReplyEnd = "\n\nThe latest answer is **ready**.";
    /// <summary>The PC keeps answering this one, so a chat can be left while its reply is still arriving.</summary>
    internal const string LongMessage = "Keep answering while I look around.";
    /// <summary>
    /// The PC takes steps for this one, and an answer with a list, a table and code arrives in pieces. Its turn ends as an
    /// agent's does: the steps fold away above it. It leaves the sent bubble on screen, which a run follows to the end.
    /// </summary>
    internal const string WorkMessage = "Look into it, fix it and report back.";
    private static readonly string[] WorkReply =
    [
        "\n\n- Preserve the reader's position\n- Keep asynchronous work scoped to the chat",
        "\n\n| Check | Result |\n|---|---|\n| Layout | Preserved |\n| Paging | Bounded |",
        "\n\n```csharp\nreturn await BuildAsync();\n```"
    ];
    private static string[] ReplyParts(string message) => message == WorkMessage ? WorkReply : [ReplyEnd];
    internal static string FinalReply(string message) => ReplyStart + string.Concat(ReplyParts(message));
    private const int LongAnswerLimit = 16_000;
    private enum Phase { Confirm, Start, Append, Finish }
    private sealed record Reply(Guid ChatId, string RequestId, string Message, Phase Phase, int Part);
    private readonly Channel<Reply> _updates = Channel.CreateBounded<Reply>(16);
    private volatile Reply? _reply;
    private volatile string? _longAnswer;
    private Guid? _watchedChat;

    internal static Guid ChatId(int index) => new(index + 1, 0, 0, new byte[8]);
    private static Guid ProjectId(int index) => new(index + 1, 1, 0, new byte[8]);

    private readonly int _subscriptionDelayMs;
    private readonly int _transcriptDelayMs;

    private MobileSmoothnessFixture(string query)
    {
        foreach (var part in query.Split('?', '&'))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2
                || !int.TryParse(pair[1], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var value))
                continue;
            switch (pair[0])
            {
                case "subscription-ms":
                    _subscriptionDelayMs = Math.Min(value, MaxDelayMs);
                    break;
                case "transcript-ms":
                    _transcriptDelayMs = Math.Min(value, MaxDelayMs);
                    break;
            }
        }
    }

    internal static MobileShellViewModel CreateShell() => CreateShell("");

    /// <summary>
    /// The page's query tunes the run: subscription-ms=N or transcript-ms=N answer those routes N ms late, as a PC
    /// across a real network would.
    /// </summary>
    internal static MobileShellViewModel CreateShell(string query)
    {
        var fixture = new MobileSmoothnessFixture(query);
        var shell = new MobileShellViewModel(
            new LumiRemoteClient("smoothness-fixture", "Smoothness fixture", fixture),
            store: new MemorySettings());
        // Each activation starts with the same bounded window, including after a warmup send.
        shell.Chat.ChatSurfaceReset += () =>
        {
            fixture._reply = null;
            fixture._longAnswer = null;
        };
        return shell;
    }

    private sealed class MemorySettings : IMobileSettingsStore
    {
        public MobileConnectionSettings Load() => new()
        {
            DeviceId = "smoothness-fixture",
            DeviceName = "Smoothness fixture",
            BaseUrl = "http://127.0.0.1:47699",
            Token = "in-memory-fixture-only",
            HostName = "Benchmark PC",
            Theme = "Dark",
            Language = "en",
            NotificationsPromptAnswered = true,
            WebAppInstallPromptAnswered = true,
            KeepChatsPromptAnswered = true
        };

        public void Save(MobileConnectionSettings settings) { }
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri ?? throw new InvalidDataException("Missing fixture route.");
        if (uri.Host != "127.0.0.1" || uri.Port != 47699)
            throw new InvalidDataException($"A benchmark attempted to leave its fixture: {uri}.");
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(part => part[0], part => Uri.UnescapeDataString(part.ElementAtOrDefault(1) ?? ""));

        int Number(string key, int fallback) => query.TryGetValue(key, out var value)
            ? int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : fallback;

        switch (uri.AbsolutePath)
        {
            case RemoteProtocol.Routes.Hello:
                return Json(new RemoteHello
                {
                    HostName = "Benchmark PC", UserName = "Benchmark", IsPaired = true,
                    InstanceId = Version, Capabilities = [.. Capabilities]
                }, RemoteJsonContext.Default.RemoteHello);
            case RemoteProtocol.Routes.Snapshot:
                return Json(Snapshot(), RemoteJsonContext.Default.RemoteSnapshot);
            case RemoteProtocol.Routes.Events:
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new EventStream(this, Encoding.UTF8.GetBytes(
                        new RemoteEventFrame(RemoteProtocol.Events.Snapshot,
                            JsonSerializer.Serialize(Snapshot(), RemoteJsonContext.Default.RemoteSnapshot)).ToWire())))
                    {
                        Headers = { ContentType = new("text/event-stream") }
                    }
                };
            case RemoteProtocol.Routes.Subscription:
                if (_subscriptionDelayMs > 0)
                    await Task.Delay(_subscriptionDelayMs, cancellationToken);
                var scope = JsonSerializer.Deserialize(await request.Content!.ReadAsByteArrayAsync(cancellationToken),
                    RemoteJsonContext.Default.RemoteEventSubscription);
                _watchedChat = scope is { IsChatCovered: false } ? scope.ChatId : null;
                return Json(new RemoteCommandResult { Ok = true }, RemoteJsonContext.Default.RemoteCommandResult);
            case RemoteProtocol.Routes.Chats:
                return Json(ChatPage(Number("offset", 0), Number("limit", 50),
                    query.GetValueOrDefault("q"),
                    query.TryGetValue("projectId", out var project) ? Guid.Parse(project) : null),
                    RemoteJsonContext.Default.RemoteChatPage);
            case RemoteProtocol.Routes.Transcript:
                if (_transcriptDelayMs > 0)
                    await Task.Delay(_transcriptDelayMs, cancellationToken);
                return Json(CurrentTranscript(Guid.Parse(query["chatId"]), Number("limit", 48),
                    query.ContainsKey("beforeMessageIndex") ? Number("beforeMessageIndex", 0) : null,
                    query.GetValueOrDefault("known")),
                    RemoteJsonContext.Default.RemoteTranscript);
            case RemoteProtocol.Routes.Command:
                var bytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                var command = JsonSerializer.Deserialize(bytes, RemoteJsonContext.Default.RemoteCommand)
                    ?? throw new InvalidDataException("Missing fixture command.");
                if (command.Action == RemoteProtocol.Actions.SendMessage)
                {
                    if (command.GetGuid("chatId") is not { } id || command.RequestId is not { Length: > 0 } requestId
                        || command.Get("message") is not { Length: > 0 } message)
                        throw new InvalidDataException("A benchmark send needs a chat, request id and message.");
                    foreach (var phase in message == LongMessage ? [Phase.Confirm, Phase.Start] : Enum.GetValues<Phase>())
                        for (var part = 0; part < (phase == Phase.Append ? ReplyParts(message).Length : 1); part++)
                            await _updates.Writer.WriteAsync(new(id, requestId, message, phase, part), cancellationToken);
                }
                else if (command.Action is not (RemoteProtocol.Actions.OpenChat
                    or RemoteProtocol.Actions.ConfigureChat or RemoteProtocol.Actions.PinModel))
                    throw new InvalidDataException($"Unexpected benchmark command: {command.Action}.");
                return Json(new RemoteCommandResult { Ok = true, RequestId = command.RequestId },
                    RemoteJsonContext.Default.RemoteCommandResult);
            default:
                throw new InvalidDataException($"Unexpected benchmark route: {uri.AbsolutePath}.");
        }
    }

    private RemoteTranscript CurrentTranscript(Guid chatId, int limit, int? before, string? known)
    {
        if (before is not null || _reply is not { } reply || reply.ChatId != chatId)
            return Transcript(chatId, limit, before, known);

        // A version from the opening read must never suppress the send or its next phase.
        var page = Transcript(chatId, limit);
        var finished = reply.Phase == Phase.Finish;
        page.Revision = 2 + (int)reply.Phase;
        var answer = reply.Phase switch
        {
            Phase.Start => _longAnswer ?? ReplyStart,
            Phase.Append => ReplyStart + string.Concat(ReplyParts(reply.Message).Take(reply.Part + 1)),
            _ => FinalReply(reply.Message)
        };
        page.TranscriptVersion = $"{page.TranscriptVersion}:{reply.RequestId}:{page.Revision}:{answer.Length}";
        page.Status.IsBusy = !finished;
        page.Status.IsStreaming = !finished && reply.Phase != Phase.Confirm;
        if (known == page.TranscriptVersion)
        {
            page.IsUnchanged = true;
            page.Turns.Clear();
            return page;
        }

        var sent = new RemoteTranscriptTurn
        {
            IsSettled = finished, FinalAnswerId = finished ? "sent-answer" : null,
            HasWorkCards = true,
            Items = [new()
            {
                Id = SentUserId, RequestId = reply.RequestId, Kind = RemoteProtocol.ItemKinds.User,
                Text = reply.Message, Timestamp = Date.AddSeconds(TurnCount * 2)
            }]
        };
        if (reply.Phase != Phase.Confirm)
        {
            sent.Items.AddRange(finished ? [Fold("sent-fold", "Worked for 1s")]
                : reply.Message == WorkMessage
                    ? [Work("sent-edit", "Changed the panel", "4/4 done"), Work("sent-check", "Ran the checks", "2/2 done")]
                    : [Work("sent-work", "Checked the viewport", "2/2 done")]);
            sent.Items.Add(new()
            {
                Id = "sent-answer", Kind = RemoteProtocol.ItemKinds.Assistant, IsStreaming = !finished,
                Text = answer,
                Author = "Lumi", Timestamp = Date.AddSeconds(TurnCount * 2 + 2)
            });
        }

        // The compact PC admits whole exchanges. Adding work after acknowledgement can roll
        // another old exchange off the page while the same sent bubble is still on screen.
        page.Turns.Add(sent);
        while (page.Turns.Count > 1 && page.Turns.Sum(turn => turn.Items.Count) > limit)
        {
            page.Turns.RemoveAt(0);
            page.WindowStartMessageIndex += 2;
        }
        // RemoteProjector numbers turns within each returned page. Only the item ids survive a roll.
        for (var i = 0; i < page.Turns.Count; i++)
            page.Turns[i].Id = $"turn-{i}";
        page.WindowEndMessageIndex += sent.Items.Count;
        page.TotalRawMessageCount = page.WindowEndMessageIndex;
        return page;
    }

    private async Task<byte[]> NextEventAsync(CancellationToken token)
    {
        // As on a real PC, an answer goes on while the phone shows something else, and only its text stops travelling.
        while (_longAnswer is { Length: < LongAnswerLimit } text && _reply is { } open)
        {
            await Task.Delay(RemoteProtocol.MobileStreamIntervalMs, token);
            if (!ReferenceEquals(_longAnswer, text))
                continue;
            var part = text.Length % 5 == 0 ? "\n\nAnother **step** follows." : " It keeps going a little further.";
            _longAnswer = text + part;
            if (_watchedChat == open.ChatId)
                return Delta(open.ChatId, text.Length, part);
        }

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(25));
        Reply reply;
        try { reply = await _updates.Reader.ReadAsync(wait.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Encoding.UTF8.GetBytes(new RemoteEventFrame("ping", "{}").ToWire());
        }

        // Confirmation and the first answer each trigger a read. Leave room for its simulated
        // round trip before issuing the next phase so the phone sees the same workload. An agent's turn
        // rests before it ends, so what its end costs isn't mixed with the last piece of the answer.
        var delay = reply.Phase == Phase.Confirm || reply is { Phase: Phase.Finish, Message: WorkMessage }
            ? 400 : RemoteProtocol.MobileStreamIntervalMs;
        if (reply is { Phase: Phase.Start or Phase.Append, Part: 0 })
            delay += _transcriptDelayMs;
        await Task.Delay(delay, token);
        _reply = reply;
        if (reply.Phase == Phase.Append)
        {
            var parts = ReplyParts(reply.Message);
            return Delta(reply.ChatId, ReplyStart.Length + parts.Take(reply.Part).Sum(static part => part.Length), parts[reply.Part]);
        }
        if (reply is { Phase: Phase.Start, Message: LongMessage })
            _longAnswer = ReplyStart;
        return Encoding.UTF8.GetBytes(new RemoteEventFrame(RemoteProtocol.Events.TranscriptInvalidated,
            JsonSerializer.Serialize(new RemoteTranscriptInvalidated
            {
                ChatId = reply.ChatId, RevisionEpoch = Version, Revision = 2 + (int)reply.Phase
            }, RemoteJsonContext.Default.RemoteTranscriptInvalidated)).ToWire());
    }

    private static byte[] Delta(Guid chatId, int offset, string text) => Encoding.UTF8.GetBytes(
        new RemoteEventFrame(RemoteProtocol.Events.StreamDelta, JsonSerializer.Serialize(new RemoteStreamDelta
        {
            ChatId = chatId, ItemId = "sent-answer", Offset = offset, Text = text
        }, RemoteJsonContext.Default.RemoteStreamDelta)).ToWire());

    private static HttpResponseMessage Json<T>(T value, JsonTypeInfo<T> type)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value, type))
            {
                Headers = { ContentType = new("application/json") }
            }
        };
        response.Headers.Add(RemoteProtocol.ServerResponseHeader, RemoteProtocol.ServerResponseValue);
        return response;
    }

    internal static RemoteChatPage ChatPage(int offset, int limit, string? query = null, Guid? projectId = null)
    {
        var matching = Enumerable.Range(0, ChatCount).Where(index =>
            (projectId is null || ProjectId(index % 20) == projectId)
            && (string.IsNullOrWhiteSpace(query) || Title(index).Contains(query, StringComparison.OrdinalIgnoreCase)));
        var count = matching.Count();
        var rows = matching.Skip(offset).Take(Math.Clamp(limit, 1, RemoteProtocol.MaxChatPageSize))
            .Select(index => new RemoteChat
            {
                Id = ChatId(index), Title = Title(index), ProjectId = ProjectId(index % 20),
                ProjectName = $"Project {index % 20 + 1}", MessageCount = TurnCount * 2,
                UpdatedAt = Date.AddMinutes(-index), LastModelUsed = "gpt-6.1-sol",
                Preview = $"Conversation {index + 1}: a deterministic, bounded mobile workload."
            }).ToList();
        return new RemoteChatPage
        {
            Offset = offset, TotalCount = count, HasMore = offset + rows.Count < count,
            Query = query, ProjectId = projectId,
            Groups = [new() { Label = "Benchmark conversations", Chats = rows }]
        };
    }

    private static string Title(int index) => index < Kinds.Length
        ? $"Benchmark {Kinds[index]} transcript" : $"Conversation {index + 1:0000}";

    internal static RemoteSnapshot Snapshot()
    {
        var models = Enumerable.Range(0, ModelCount).Select(index => new RemoteModelOption
        {
            Model = index == 0 ? "gpt-6.1-sol" : $"benchmark-model-{index:00}",
            DisplayName = index == 0 ? "GPT-6.1 Sol" : $"Model {index:00}",
            ProviderName = index < 24 ? "GitHub Copilot" : $"Account {index / 12}",
            Account = index < 24 ? null : $"Account {index / 12}",
            IsPinned = index is 0 or 24, Cost = "1x", ContextSize = "400K"
        }).ToList();
        return new RemoteSnapshot
        {
            HostName = "Benchmark PC", IsConnected = true, Capabilities = [.. Capabilities],
            Chats = ChatPage(0, 50),
            Settings = new()
            {
                UserName = "Benchmark", PreferredModel = "gpt-6.1-sol",
                ResponseDetail = "Balanced", SuggestFollowUps = true,
                DefaultModelChoices = models.Select(model => model.Model).ToList(),
                AvailableModels = models.Select(model => model.Model).ToList(),
                ModelOptions = models,
                ModelReasoningEfforts = ["gpt-6.1-sol=low,medium,high"],
                ModelContextWindowTiers = ["gpt-6.1-sol=Default,Long"],
                ModelDefaults = [new() { Model = "gpt-6.1-sol", Quality = "medium", ContextWindowTier = "Default" }]
            },
            Library = new()
            {
                Projects = Enumerable.Range(0, 20).Select(index => new RemoteProject
                {
                    Id = ProjectId(index), Name = $"Project {index + 1}",
                    Instructions = "Deterministic benchmark project."
                }).ToList(),
                Skills = Enumerable.Range(0, 30).Select(index => new RemoteSkill
                {
                    Id = ChatId(index + ChatCount), Name = $"Skill {index + 1}",
                    Description = "A representative reusable capability", IconGlyph = "S"
                }).ToList(),
                Jobs = Enumerable.Range(0, 20).Select(index => new RemoteJob
                {
                    Id = ChatId(index + ChatCount * 2), Name = $"Job {index + 1}",
                    Description = "A representative scheduled task", IsEnabled = true,
                    ScheduleSummary = "Every day", LastRunStatus = "Completed", TriggerType = "time"
                }).ToList()
            }
        };
    }

    /// <summary>
    /// A window of the chat. The latest one has a version: as the desktop does, a phone that names it as
    /// <paramref name="known"/> already shows it, and gets its status back without the turns.
    /// </summary>
    internal static RemoteTranscript Transcript(Guid chatId, int limit, int? before = null, string? known = null)
    {
        var index = Enumerable.Range(0, ChatCount).FirstOrDefault(i => ChatId(i) == chatId, -1);
        if (index < 0)
            throw new InvalidDataException($"Unknown fixture chat: {chatId}.");
        var kind = Kinds[index % Kinds.Length];
        var end = Math.Clamp((before ?? TurnCount * 2) / 2, 1, TurnCount);
        var count = Math.Clamp(limit / (kind is "rich" or "mixed" ? 3 : 2), 1, 24);
        var start = Math.Max(0, end - count);
        var version = end == TurnCount ? $"{Version}:{index}:{start}:{end}" : null;
        if (before is null && version is not null && string.Equals(known, version, StringComparison.Ordinal))
        {
            return new()
            {
                ChatId = chatId, Title = Title(index), Revision = 1, RevisionEpoch = Version,
                IsLatestWindow = true, IsUnchanged = true, TranscriptVersion = version, Status = Status(chatId, index)
            };
        }

        var turns = Enumerable.Range(start, end - start).Select(turn =>
        {
            var items = new List<RemoteTranscriptItem>
            {
                new()
                {
                    Id = $"{index}-user-{turn}", Kind = RemoteProtocol.ItemKinds.User,
                    Text = $"Explain step {turn + 1} and its trade-offs.", Timestamp = Date.AddSeconds(turn * 2)
                }
            };
            if (kind == "rich")
                items.Add(Fold($"{index}-fold-{turn}", "Worked for 12s"));
            items.Add(new()
            {
                Id = $"{index}-answer-{turn}", Kind = RemoteProtocol.ItemKinds.Assistant,
                Text = Answer(kind, turn), Author = "Lumi", Model = "gpt-6.1-sol",
                Timestamp = Date.AddSeconds(turn * 2 + 1)
            });
            var answerId = items[^1].Id;
            if (kind == "mixed")
                items.Add(MixedItem(index, turn));
            return new RemoteTranscriptTurn
            {
                Id = $"turn-{turn - start}", FinalAnswerId = answerId, IsSettled = true, Items = items,
                HasWorkCards = true,
                FileChangeCount = kind == "rich" ? 1 : 0,
                FileChanges = kind == "rich"
                    ? [new() { Path = "Views\\Chat.axaml", FileName = "Chat.axaml", Operation = "Modified", LinesAdded = 18, LinesRemoved = 6 }]
                    : null
            };
        }).ToList();
        return new()
        {
            ChatId = chatId, Title = Title(index), Revision = 1, RevisionEpoch = Version,
            WindowStartMessageIndex = start * 2, WindowEndMessageIndex = end * 2,
            TotalRawMessageCount = TurnCount * 2, HasEarlierMessages = start > 0,
            HasLaterMessages = end < TurnCount, IsLatestWindow = end == TurnCount, TranscriptVersion = version,
            Turns = turns, Status = Status(chatId, index)
        };
    }

    private static RemoteChatStatus Status(Guid chatId, int index) => new()
    {
        ChatId = chatId, Model = "gpt-6.1-sol", ProjectId = ProjectId(index % 20),
        ProjectName = $"Project {index % 20 + 1}", HasUnreadMessages = false,
        Quality = "medium", QualityLevels = ["low", "medium", "high"],
        ContextWindowTier = "Default", ContextWindowTiers = ["Default", "Long"]
    };

    private static string Answer(string kind, int turn)
    {
        if (kind == "mixed")
            return $"### Step {turn + 1}\n\nA short answer before the next transcript card. "
                + "**Keep the reader's place** when this content appears.\n\n"
                + (turn % 3 == 0 ? "| Check | Result |\n|---|---|\n| Layout | Preserved |\n| Paging | Bounded |"
                    : turn % 3 == 1 ? "```csharp\nawait RenderAsync(viewport);\nreturn frame;\n```"
                    : "- Measure cold presentation\n- Keep the same actions and appearance");
        var text = $"### Step {turn + 1}\n\n" + string.Concat(Enumerable.Repeat(
            "A **bounded transcript** keeps real markdown wrapping, `inline code`, and readable content "
            + "on screen while the thumb moves. Preserve the existing appearance and behavior. ", 5));
        if (kind == "plain")
            return text.Replace("**", "").Replace("`", "");
        if (kind == "rich")
            return text + "\n\n- Preserve the reader's position\n- Keep asynchronous work scoped to the chat\n\n"
                + "| Check | Result |\n|---|---|\n| Layout | Preserved |\n| Paging | Bounded |\n\n"
                + "> Measure the content that actually appears.\n\n```csharp\nreturn await BuildAsync();\n```";
        return text + "\n\n```csharp\n" + string.Concat(Enumerable.Range(0, 120).Select(line =>
            $"var frame{line} = RenderFrame({turn}, {line}, viewport, cancellationToken);\n")) + "```";
    }

    private static RemoteTranscriptItem Work(string id, string label, string meta) => new()
    {
        Id = $"row-{id}", Kind = RemoteProtocol.ItemKinds.Activity, Status = "Completed",
        Cards = [new() { Id = id, Label = label, Meta = meta, Icon = "mixed" }]
    };

    private static RemoteTranscriptItem Fold(string id, string label) => new()
    {
        Id = $"row-{id}", Kind = RemoteProtocol.ItemKinds.Activity, Status = "Completed",
        Cards = [new() { Id = id, Kind = RemoteProtocol.WorkCardKinds.Fold, Label = label }]
    };

    private static RemoteTranscriptItem MixedItem(int index, int turn)
    {
        var item = new RemoteTranscriptItem { Id = $"{index}-card-{turn}", Status = "Completed" };
        switch (turn % 6)
        {
            case 0:
                item.Kind = RemoteProtocol.ItemKinds.Question;
                item.Question = new()
                {
                    QuestionId = item.Id, Text = "Which part should we work on next?",
                    Options = ["Scrolling", "Keyboard", "Chat switching"], IsAnswered = true, Answer = "Scrolling"
                };
                break;
            case 1:
                item.Kind = RemoteProtocol.ItemKinds.Input;
                item.InputRequest = new()
                {
                    Status = "Submitted",
                    Definition = """{"id":"review","title":"Review preferences","fields":[{"id":"area","label":"Area","value":"Mobile"},{"id":"priority","label":"Priority","type":"select","options":["Normal","High"],"value":"High"}]}"""
                };
                break;
            case 2:
                item = Work(item.Id, "Finished 2 actions", "2/2 done");
                item.Cards!.Insert(0, new() { Id = item.Id + "-thought", Kind = RemoteProtocol.WorkCardKinds.Reasoning, Meta = "Reading the transcript layout before checking it." });
                break;
            case 3:
                item = Work(item.Id, "Run focused checks", "dotnet test \u00b7 4.2s");
                item.Cards![0].Kind = RemoteProtocol.WorkCardKinds.Step;
                item.Cards[0].Icon = "terminal";
                break;
            case 4:
                item.Kind = RemoteProtocol.ItemKinds.File;
                item.Attachments = [new() { Path = "report.txt", FileName = "report.txt", Extension = ".txt" }];
                break;
            default:
                item = Work(item.Id, "Checked the implementation", "8/8 done");
                break;
        }
        return item;
    }

    private sealed class EventStream(MobileSmoothnessFixture pc, byte[] bootstrap) : Stream
    {
        private byte[] _chunk = bootstrap;
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position == _chunk.Length)
            {
                _chunk = await pc.NextEventAsync(cancellationToken);
                _position = 0;
            }
            var count = Math.Min(buffer.Length, _chunk.Length - _position);
            _chunk.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
#endif
