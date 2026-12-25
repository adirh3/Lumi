using Avalonia.Media;
using Lumi.Mobile.Localization;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Xunit;

namespace Lumi.Mobile.Tests;

public sealed class MobileDesktopParityTests
{
    [Fact]
    public void LiveListMovesChatsBetweenBucketsAndKeepsLoadedRowsAndIdentity()
    {
        var now = DateTimeOffset.Now;
        var recent = new RemoteChat { Id = Guid.NewGuid(), Title = "Recent", UpdatedAt = now };
        var older = new RemoteChat { Id = Guid.NewGuid(), Title = "Older", UpdatedAt = now.AddDays(-1) };
        var tail = new RemoteChat { Id = Guid.NewGuid(), Title = "Loaded tail", UpdatedAt = now.AddDays(-9) };
        var list = new ChatListViewModel(new RecordingSink());
        list.Apply(new RemoteChatPage
        {
            TotalCount = 3,
            HasMore = true,
            Groups =
            [
                new RemoteChatGroup { Label = "Today", Chats = [recent] },
                new RemoteChatGroup { Label = "Yesterday", Chats = [older] }
            ]
        });
        list.Apply(new RemoteChatPage
        {
            Offset = 2,
            TotalCount = 3,
            Groups = [new RemoteChatGroup { Label = "Older", Chats = [tail] }]
        }, reset: false);
        var olderRow = list.Groups.SelectMany(group => group.Chats).Single(chat => chat.Id == older.Id);
        var tailRow = list.Groups.SelectMany(group => group.Chats).Single(chat => chat.Id == tail.Id);
        list.SelectedChatId = older.Id;

        list.ApplyLive(new RemoteChatPage
        {
            TotalCount = 3,
            HasMore = true,
            Groups = [new RemoteChatGroup
            {
                Label = "Today",
                Chats =
                [
                    new RemoteChat { Id = older.Id, Title = older.Title, UpdatedAt = now.AddMinutes(1), HasUnreadMessages = true },
                    recent
                ]
            }]
        });

        Assert.Equal(["Today", "Older"], list.Groups.Select(group => group.Label));
        Assert.Equal([older.Id, recent.Id, tail.Id], list.Groups.SelectMany(group => group.Chats).Select(chat => chat.Id));
        Assert.Same(olderRow, list.Groups[0].Chats[0]);
        Assert.Same(tailRow, list.Groups[1].Chats[0]);
        Assert.True(olderRow.IsSelected);
        Assert.True(olderRow.HasUnreadMessages);
        Assert.False(list.HasMoreChats);

        list.ApplyLive(new RemoteChatPage
        {
            TotalCount = 3,
            Groups =
            [
                new RemoteChatGroup { Label = "Pinned", Chats = [new RemoteChat
                {
                    Id = recent.Id, Title = recent.Title, UpdatedAt = now, IsPinned = true
                }] },
                new RemoteChatGroup { Label = "Today", Chats = [new RemoteChat
                {
                    Id = older.Id, Title = older.Title, UpdatedAt = now.AddMinutes(1)
                }] }
            ]
        });
        Assert.Equal(["Pinned", "Today", "Older"], list.Groups.Select(group => group.Label));
        Assert.False(olderRow.HasUnreadMessages);
        Assert.Equal(3, list.VisibleChatCount);
    }

    [Fact]
    public void NewLiveRowsKeepDesktopOrderInsteadOfBeingInsertedInReverse()
    {
        var now = DateTimeOffset.Now;
        var rows = Enumerable.Range(0, 3).Select(index => new RemoteChat
        {
            Id = Guid.NewGuid(), Title = $"Chat {index}", UpdatedAt = now.AddMinutes(-index)
        }).ToList();
        var list = new ChatListViewModel(new RecordingSink());
        list.ApplyLive(new RemoteChatPage
        {
            TotalCount = rows.Count,
            Groups = [new RemoteChatGroup { Label = "Today", Chats = rows }]
        });
        Assert.Equal(rows.Select(row => row.Id), list.Groups.SelectMany(group => group.Chats).Select(row => row.Id));
    }

    [Theory]
    [InlineData(@"C:\Users\test\opaque-upload.pdf")]
    [InlineData("/tmp/opaque-upload.pdf")]
    [InlineData(@"\\PC\files\opaque-upload.pdf")]
    public void NamedAttachmentsRoundTripWithoutShowingPcPaths(string path)
    {
        var prompt = RemoteUserMessageContent.BuildPrompt("Review this report.",
            [new RemoteAttachment { Path = path, FileName = "Quarterly report.pdf" }]);
        var row = Assert.IsType<UserTurnItemViewModel>(TranscriptItemFactory.Create(new RemoteTranscriptItem
        {
            Id = "user", Kind = RemoteProtocol.ItemKinds.User, Author = "Lumi Mobile", Text = prompt
        }));
        Assert.Equal("Review this report.", row.Text);
        Assert.Equal("Quarterly report.pdf", Assert.Single(row.Attachments).FileName);
        Assert.Equal(path, row.Attachments[0].File.Path);
        Assert.DoesNotContain(path, row.Text);
    }

    [Fact]
    public void OlderHostAttachmentMessagesBecomeChipsAndOrdinaryProseIsNotStripped()
    {
        const string content = "Review this.\nAttached files:\nC:\\Temp\\report.pdf";
        var parsed = RemoteUserMessageContent.Parse(content, "Lumi Mobile");
        Assert.Equal("Review this.", parsed.Text);
        Assert.Equal("report.pdf", Assert.Single(parsed.Attachments).FileName);
        Assert.Equal(content, RemoteUserMessageContent.Parse(content, "You").Text);
        const string prose = "Explain this format:\nAttached files:\nnot a path";
        Assert.Equal(prose, RemoteUserMessageContent.Parse(prose, "Lumi Mobile").Text);
    }

    [Fact]
    public void MoreThanTheWireAttachmentLimitStillUsesCleanMessageText()
    {
        var files = Enumerable.Range(1, RemoteProtocol.MobileAttachmentCountLimit + 1)
            .Select(index => new RemoteAttachment
            {
                Path = $@"C:\uploads\opaque-{index}.png",
                FileName = $"Photo {index}.png"
            }).ToArray();
        var prompt = RemoteUserMessageContent.BuildPrompt("Review these photos.", files);
        var row = new UserTurnItemViewModel(new RemoteTranscriptItem
        {
            Kind = RemoteProtocol.ItemKinds.User,
            Author = "Lumi Mobile",
            Text = prompt
        });
        Assert.Equal("Review these photos.", row.Text);
        Assert.Equal(files.Length, row.Attachments.Count);
        Assert.Equal("Photo 25.png", row.Attachments[^1].FileName);
    }

    [Fact]
    public async Task AttachmentEchoAndAcceptedTranscriptUseTheSameOriginalFilename()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        await chat.AttachFileAsync("Quarterly report.pdf", new byte[] { 1, 2, 3 });
        chat.PromptText = "Review this.";
        var sending = chat.SendCommand.ExecuteAsync(null);
        var echo = Assert.Single(Assert.Single(chat.Turns).Items.OfType<UserTurnItemViewModel>());
        Assert.Equal("Review this.", echo.Text);
        Assert.Equal("Quarterly report.pdf", Assert.Single(echo.Attachments).FileName);
        Assert.True(chat.ShowThinking);
        var prompt = Assert.Single(sink.Commands).Get("message");
        var accepted = new UserTurnItemViewModel(new RemoteTranscriptItem
        {
            Kind = RemoteProtocol.ItemKinds.User, Author = "Lumi Mobile", Text = prompt
        });
        Assert.Equal(echo.Text, accepted.Text);
        Assert.Equal(echo.Attachments[0].FileName, accepted.Attachments[0].FileName);
        sink.Completion.SetResult(new RemoteCommandResult { Ok = true, ChatId = Guid.NewGuid() });
        await sending;
    }

    [Fact]
    public void LegacyJobWakeBecomesAnEventWithDetailsAndNotAUserBubble()
    {
        const string content = "Background job triggered: Build watcher\n\nJob instructions:\nReport the build.\n\nTrigger context:\nWake script exited with code 0.\nStarted: 18:00\nCompleted: 18:01\nBuild finished.\nFull script output:\n{\"status\":\"passed\"}\n\nRespond as Lumi";
        string? opened = null;
        var wake = Assert.IsType<JobWakeItemViewModel>(TranscriptItemFactory.Create(
            new RemoteTranscriptItem
            {
                Id = "wake", Kind = RemoteProtocol.ItemKinds.User,
                Author = "Lumi Job - Build watcher", Text = content
            }, messages: new MessageSource { OpenJob = name => opened = name }));
        Assert.Equal(("Build watcher", "Wake script finished", "Build finished."), (wake.JobName, wake.ReasonText, wake.BodyText));
        Assert.Equal(("Report the build.", "18:00 – 18:01", "{\"status\":\"passed\"}"), (wake.Instructions, wake.RunText, wake.DisplayOutput));
        Assert.False(wake.CanOpenSourceChat);
        wake.OpenJobCommand.Execute(null);
        Assert.Equal("Build watcher", opened);
        Assert.IsType<UserTurnItemViewModel>(TranscriptItemFactory.Create(
            new RemoteTranscriptItem { Kind = RemoteProtocol.ItemKinds.User, Author = "You", Text = content }));
    }

    [Fact]
    public void QuietJobRunBecomesAStatusLineThatUpdatesInPlace()
    {
        const string content = "Background job triggered: BAMI watch\n\nJob instructions:\nCheck the request.\n\nTrigger context:\nScheduled run.";
        var item = new RemoteTranscriptItem
        {
            Id = "wake", Kind = RemoteProtocol.ItemKinds.User,
            Author = "Lumi Job - BAMI watch", Text = content, JobRunStatus = "Pending, 1 of 2 approvals.", Timestamp = DateTimeOffset.Now
        };
        using var line = Assert.IsType<JobWakeItemViewModel>(TranscriptItemFactory.Create(item));
        Assert.True(line is { IsStatusLine: true, HasTimestamp: false, HasDuration: false });
        Assert.StartsWith("Checked ", line.ReasonText);
        Assert.Equal("Pending, 1 of 2 approvals.", line.BodyText);

        var changed = 0;
        line.PropertyChanged += (_, _) => changed++;
        line.Update(item);
        Assert.Equal(0, changed);
        line.Update(new RemoteTranscriptItem
        {
            Id = "wake", Kind = RemoteProtocol.ItemKinds.User,
            Author = "Lumi Job - BAMI watch", Text = content, JobRunStatus = "", JobRunCount = 3
        });
        Assert.Equal(1, changed);
        Assert.Equal(("No change since the last update.", "3 checks, nothing new"), (line.BodyText, line.DurationText));

        using var reply = Assert.IsType<JobWakeItemViewModel>(TranscriptItemFactory.Create(
            new RemoteTranscriptItem { Id = "wake2", Kind = RemoteProtocol.ItemKinds.User, Author = "Lumi Job - BAMI watch", Text = content }));
        Assert.False(reply.IsStatusLine);
        Assert.Equal("Background job woke this chat", reply.ReasonText);
    }

    [Fact]
    public void QuietJobRunIsBusyButNotTyping_AndLeavesNoReplyToWaitFor()
    {
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(new RecordingSink());
        chat.Reset(chatId, "BAMI watch");

        // Busy, so Stop and queued sends still apply, but Lumi isn't typing.
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true, IsQuietJobRun = true });
        Assert.True(chat.IsWorking);
        Assert.False(chat.ShowsWorkingIndicator);
        Assert.False(chat.ShowThinking);

        // Decided quiet: no reply is on its way, so the phone stops working with the PC (whose idle frame no
        // longer says the run was quiet).
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId });
        Assert.False(chat.IsWorking);
        Assert.False(chat.IsQuietJobRun);

        // A run that notifies shows Lumi at work like any reply.
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });
        Assert.True(chat.ShowsWorkingIndicator);
    }

    [Fact]
    public async Task MessageSentDuringAQuietJobRunShowsLumiTypingItsReply()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "BAMI watch");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true, IsQuietJobRun = true });

        chat.PromptText = "Any news?";
        var sending = chat.SendCommand.ExecuteAsync(null);
        Assert.True(chat.ShowsWorkingIndicator);
        Assert.True(chat.ShowThinking);

        sink.Completion.SetResult(new RemoteCommandResult { Ok = true, ChatId = chatId });
        await sending;
    }

    /// <summary>A wake knows its job by name only, so this chat's own is opened before another of that name.</summary>
    [Fact]
    public void AWakesJobOpensAmongTheJobs()
    {
        var chatId = Guid.NewGuid();
        var mine = Guid.NewGuid();
        var library = new LibraryViewModel(new RecordingSink());
        library.Apply(new RemoteLibrary
        {
            Jobs =
            [
                new RemoteJob { Id = Guid.NewGuid(), Name = "Watcher", ChatId = Guid.NewGuid() },
                new RemoteJob { Id = mine, Name = "Watcher", ChatId = chatId }
            ]
        });
        library.RequestScope(LibraryScope.Jobs);
        library.SearchText = "something else";

        library.OpenJob("Watcher", chatId);
        Assert.Equal(mine.ToString(), library.ViewedEntry?.Identifier, ignoreCase: true);
        library.CloseViewCommand.Execute(null);
        library.OpenJob("A job since deleted", chatId);
        Assert.Null(library.ViewedEntry);
        Assert.Equal(2, library.Entries.Count);
    }

    /// <summary>
    /// A phone reads its jobs only once they show, and what it kept of them can be older than the job a wake names. The job
    /// opens as it arrives, unless the user went on to something else.
    /// </summary>
    [Fact]
    public void AWakesJobOpensOnceTheJobsArrive()
    {
        var chatId = Guid.NewGuid();
        var library = new LibraryViewModel(new RecordingSink());
        library.RequestScope(LibraryScope.Jobs);

        library.OpenJob("Watcher", chatId);
        library.Apply(Jobs("Older"));
        Assert.Null(library.ViewedEntry);
        library.Apply(Jobs("Older", "Watcher"));
        Assert.Equal("Watcher", library.ViewedEntry?.Name);
        library.CloseViewCommand.Execute(null);
        library.Apply(Jobs("Older", "Watcher"));
        Assert.Null(library.ViewedEntry);

        library.OpenJob("Digest", chatId);
        library.SearchText = "Old";
        library.SearchText = "";
        library.Apply(Jobs("Older", "Watcher", "Digest"));
        Assert.Null(library.ViewedEntry);

        RemoteLibrary Jobs(params string[] names) =>
            new() { Jobs = [.. names.Select(name => new RemoteJob { Id = Guid.NewGuid(), Name = name, ChatId = chatId })] };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DesktopSetupsAreNotInferredFromChatHistoryAndPreserveTheDraft(bool desktopSupportsSetups)
    {
        var projectId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        await using var host = new FakeLumiDesktop
        {
            Snapshot = new RemoteSnapshot
            {
                Settings = new RemoteSettings
                {
                    AvailableModels = ["model-a"], PreferredModel = "model-a",
                    ModelDisplayNames = ["model-a=Model A"],
                    ModelReasoningEfforts = ["model-a=Low,High"],
                    NewChat = desktopSupportsSetups ? new RemoteNewChatExperience
                    {
                        Greeting = "Good evening, Adir",
                        Brief = "1 new reply",
                        SetupsTitle = "Your usual setups",
                        Setups = [new RemoteChatSetup
                        {
                            Id = "desktop-project",
                            Title = "Project",
                            Description = "Agent · Worktree · Model A · High",
                            Glyph = "P",
                            ProjectId = projectId,
                            ProjectName = "Project",
                            AgentId = agentId,
                            AgentName = "Agent",
                            UseWorktree = true,
                            Model = "model-a",
                            Quality = "High"
                        }],
                        Starters = [new RemoteChatStarter
                        {
                            Glyph = "S", Label = "Recap my day", Prompt = "Review my conversations and recap today."
                        }]
                    } : null
                },
                Library = new RemoteLibrary
                {
                    Projects = [new RemoteProject { Id = projectId, Name = "Project", IsCodingProject = true }],
                    Lumis = [new RemoteLumi { Id = agentId, Name = "Agent" }]
                },
                Chats = new RemoteChatPage
                {
                    TotalCount = 2,
                    Groups = [new RemoteChatGroup
                    {
                        Label = "Today",
                        Chats =
                        [
                            new RemoteChat
                            {
                                Id = Guid.NewGuid(), Title = "Recent", ProjectId = projectId, AgentId = agentId,
                                LastModelUsed = "model-a", MessageCount = 2
                            },
                            new RemoteChat
                            {
                                Id = Guid.NewGuid(), Title = "General", LastModelUsed = "model-a", MessageCount = 2
                            }
                        ]
                    }]
                }
            }
        };
        host.Start();
        await using var shell = new MobileShellViewModel(
            new LumiRemoteClient("setup-test", "Test phone"),
            store: new MobileSettingsStore(Path.Combine(Path.GetTempPath(), "lumi-mobile-tests", Guid.NewGuid().ToString("N"))),
            post: action => action());
        shell.Connect.ManualAddress = host.BaseUrl;
        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
        shell.Connect.PairingCode = "123456";
        await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (shell.BootstrapSnapshotCount == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(shell.BootstrapSnapshotCount > 0);
        if (!desktopSupportsSetups)
        {
            Assert.Empty(shell.Launchpad.Setups);
            Assert.False(shell.Launchpad.HasNewChat);
            return;
        }
        var setup = Assert.Single(shell.Launchpad.Setups, item => item.ProjectId == projectId);
        Assert.Equal("Project", setup.Title);
        Assert.Equal("Agent · Worktree · Model A · High", setup.Meta);
        Assert.Single(shell.Launchpad.Setups);
        Assert.Equal("Good evening, Adir", shell.Launchpad.Greeting);
        Assert.Equal("1 new reply", shell.Launchpad.Subtitle);
        Assert.Equal("Review my conversations and recap today.", Assert.Single(shell.Chat.Starters).EffectivePrompt);
        shell.Chat.PromptText = "Keep my draft";
        await shell.Chat.AttachFileAsync("notes.txt", new byte[] { 42 });
        setup.SelectCommand.Execute(null);
        Assert.Equal(Guid.Empty, shell.Chat.ChatId);
        Assert.Equal("Keep my draft", shell.Chat.PromptText);
        Assert.Equal("notes.txt", Assert.Single(shell.Chat.Attachments).FileName);
        Assert.Equal(projectId.ToString(), shell.Chat.ProjectValue);
        Assert.Equal(agentId.ToString(), shell.Chat.AgentValue);
        Assert.Equal("model-a", shell.Chat.Model);
        Assert.Equal("High", shell.Chat.Quality);
        Assert.True(shell.Chat.UseWorktree);
        Assert.True(setup.IsActive);
        Assert.Null(shell.ChatList.ProjectFilterId);
        lock (host.ReceivedCommands)
            Assert.DoesNotContain(host.ReceivedCommands, command =>
                command.Action is RemoteProtocol.Actions.CreateChat or RemoteProtocol.Actions.SendMessage);
        await shell.Chat.SendCommand.ExecuteAsync(null);
        lock (host.ReceivedCommands)
        {
            var send = Assert.Single(host.ReceivedCommands, command => command.Action == RemoteProtocol.Actions.SendMessage);
            Assert.True(send.GetBool("useChatSetup"));
            Assert.Equal(projectId.ToString(), send.Get("projectId"));
            Assert.Equal("High", send.Get("quality"));
            Assert.True(send.GetBool("worktree"));
        }
    }

    /// <summary>
    /// The welcome accents the user's name, as the desktop's launchpad does. The desktop sends the
    /// greeting whole, so the phone finds the name in it: exactly, and the last occurrence, so the
    /// letters of a greeting word are never mistaken for it.
    /// </summary>
    [Theory]
    [InlineData("Good evening, Adir", "Adir", "Good evening, ", "Adir", "")]
    [InlineData("Working late, Adir?", "Adir", "Working late, ", "Adir", "?")]
    [InlineData("Good evening, Adir.", " Adir ", "Good evening, ", "Adir", ".")]
    [InlineData("ערב טוב, אדיר", "אדיר", "ערב טוב, ", "אדיר", "")]
    [InlineData("Good evening, Good", "Good", "Good evening, ", "Good", "")]
    [InlineData("Good morning, ning", "ning", "Good morning, ", "ning", "")]
    [InlineData("Good evening.", "", "Good evening.", "", "")]
    [InlineData("Good evening, Adir", "Sam", "Good evening, Adir", "", "")]
    public void WelcomeGreetingAccentsOnlyTheUsersName(
        string greeting, string userName, string lead, string name, string trail) =>
        Assert.Equal(new WelcomeGreeting(lead, name, trail), WelcomeGreeting.Split(greeting, userName));

    [Fact]
    public async Task WelcomeGreetingFollowsTheDesktopGreetingAndTheUsersName()
    {
        await using var shell = new MobileShellViewModel(
            store: new MobileSettingsStore(Path.Combine(Path.GetTempPath(), "lumi-mobile-tests", Guid.NewGuid().ToString("N"))),
            post: action => action());
        var greetingChanged = false;
        shell.Launchpad.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LaunchpadViewModel.GreetingName))
                greetingChanged = true;
        };

        shell.UserName = "Adir";
        Assert.True(greetingChanged);
        Assert.Equal("Adir", shell.Launchpad.GreetingName);

        greetingChanged = false;
        shell.ApplyNewChatExperience(new RemoteNewChatExperience { Greeting = "Working late, Adir?" });
        Assert.True(greetingChanged);
        Assert.Equal(("Working late, ", "Adir", "?"), (shell.Launchpad.GreetingLead, shell.Launchpad.GreetingName, shell.Launchpad.GreetingTrail));
    }

    /// <summary>
    /// A setup wears the desktop tile's identity: its project's initial on that project's hue (the hue
    /// the chat's own mark takes once it starts), otherwise the agent's glyph or a sparkle.
    /// </summary>
    [Fact]
    public void SetupMarksWearTheDesktopTilesIdentity()
    {
        var projectId = Guid.NewGuid();
        var project = new LaunchpadSetupItem(new RemoteChatSetup
        {
            Title = "Lumi", Description = "Coding Lumi · Worktree", Glyph = "L", ProjectId = projectId,
            ProjectName = "Lumi", AgentName = "Coding Lumi", AgentGlyph = "⚡"
        });
        Assert.True(project.Badge.HasInitial);
        Assert.Equal("L", project.Badge.Initial);
        Assert.Equal(ChatMark.HueFor(projectId),
            Assert.IsAssignableFrom<ISolidColorBrush>(project.Badge.InitialForeground).Color);
        Assert.Equal("Coding Lumi · Worktree", project.Meta);

        // An icon the user gave a starter replaces its place's badge; its sheet still shows the place's.
        var iconed = new LaunchpadSetupItem(new RemoteChatSetup { Title = "UI dev", Glyph = "L", ProjectId = projectId, Icon = "layers" });
        Assert.Equal(LaunchpadBadge.OfIcon("layers"), iconed.Badge);
        Assert.False(iconed.Badge.HasInitial);
        Assert.True(iconed.PlaceBadge.HasInitial);

        var agent = new LaunchpadSetupItem(new RemoteChatSetup
        {
            Title = "Daily Planner", Description = "No project", Glyph = "📋",
            AgentId = Guid.NewGuid(), AgentName = "Daily Planner", AgentGlyph = "📋"
        });
        Assert.False(agent.Badge.HasInitial);
        Assert.Null(agent.Badge.InitialBackground);
        Assert.Equal("📋", agent.Badge.GlyphText);

        var model = new LaunchpadSetupItem(new RemoteChatSetup { Title = "GPT-6.1 Sol" });
        Assert.Equal(LaunchpadBadge.JustChat, model.Badge);
        Assert.Equal("", model.Meta);
    }

    /// <summary>
    /// As on the desktop, tapping the applied setup puts back the draft it replaced: its project, agent,
    /// model, effort and checkout, without narrowing All projects or leaving anything for the
    /// first message to carry. Setups tried on in turn keep the first draft to come back to, the
    /// composer's own project survives the chat list's, and the prompt stays.
    /// </summary>
    [Fact]
    public async Task TappingTheAppliedSetupPutsBackTheDraftItReplaced()
    {
        await using var shell = new MobileShellViewModel(
            store: new MobileSettingsStore(Path.Combine(Path.GetTempPath(), "lumi-mobile-tests", Guid.NewGuid().ToString("N"))),
            post: action => action());
        var lumi = new RemoteProject { Id = Guid.NewGuid(), Name = "Lumi", IsCodingProject = true };
        var fluent = new RemoteProject { Id = Guid.NewGuid(), Name = "Fluent Search", IsCodingProject = true };
        var agent = new RemoteLumi { Id = Guid.NewGuid(), Name = "Coding Lumi", IconGlyph = "⚡" };
        foreach (var project in new[] { lumi, fluent })
            shell.Projects.Add(new ProjectPickViewModel { Id = project.Id, Name = project.Name });
        shell.Chat.ApplyLibraryCatalogs(new RemoteLibrary { Projects = [lumi, fluent], Lumis = [agent] });
        shell.Chat.ApplyCatalogs(new RemoteSettings
        {
            PreferredModel = "model-a",
            AvailableModels = ["model-a", "model-b"],
            ModelReasoningEfforts = ["model-a=Low,High", "model-b=Low,High"]
        });
        shell.ApplyNewChatExperience(new RemoteNewChatExperience
        {
            Setups =
            [
                new()
                {
                    Id = "lumi", Title = lumi.Name, Glyph = "L", ProjectId = lumi.Id, ProjectName = lumi.Name,
                    AgentId = agent.Id, AgentName = agent.Name, Model = "model-b", Quality = "High", UseWorktree = true
                },
                new() { Id = "agent", Title = agent.Name, AgentId = agent.Id, AgentName = agent.Name, Model = "model-b" }
            ]
        });
        var lumiSetup = shell.Launchpad.Setups[0];
        var agentSetup = shell.Launchpad.Setups[1];

        var untouched = Draft(shell);
        Assert.False(shell.Chat.HasPendingConfiguration);
        lumiSetup.SelectCommand.Execute(null);
        Assert.True(lumiSetup.IsActive);
        Assert.Equal(lumi.Id.ToString(), shell.Chat.ProjectValue);
        Assert.Null(shell.ActiveProjectId);
        lumiSetup.SelectCommand.Execute(null);
        Assert.False(lumiSetup.IsActive);
        Assert.Equal(untouched, Draft(shell));
        Assert.Null(shell.ActiveProjectId);
        Assert.False(shell.Chat.HasPendingConfiguration);

        // A project picked in the composer while the chat list shows every chat, then two setups.
        shell.Chat.ProjectValue = fluent.Id.ToString();
        shell.Chat.ProjectName = fluent.Name;
        shell.Chat.PromptText = "Keep my draft";
        var picked = Draft(shell);
        agentSetup.SelectCommand.Execute(null);
        lumiSetup.SelectCommand.Execute(null);
        Assert.True(lumiSetup.IsActive);
        lumiSetup.SelectCommand.Execute(null);
        Assert.Equal(picked, Draft(shell));
        Assert.Null(shell.ActiveProjectId);
        Assert.Equal("Keep my draft", shell.Chat.PromptText);
        Assert.DoesNotContain(shell.Launchpad.Setups, setup => setup.IsActive);

        static (string?, string?, string?, string?, string?, string?, bool) Draft(MobileShellViewModel shell) => (
            shell.Chat.ProjectValue, shell.Chat.ProjectName, shell.Chat.AgentValue, shell.Chat.AgentName,
            shell.Chat.Model, shell.Chat.Quality, shell.Chat.UseWorktree);
    }

    /// <summary>
    /// What the draft goes back to is also what its first message carries: the composer's own project
    /// and checkout, and nothing of the setup's agent, model, effort or marker.
    /// </summary>
    [Fact]
    public async Task TheFirstMessageCarriesTheDraftTheSetupGaveBack()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        var lumi = new RemoteProject { Id = Guid.NewGuid(), Name = "Lumi", IsCodingProject = true };
        var fluent = new RemoteProject { Id = Guid.NewGuid(), Name = "Fluent Search", IsCodingProject = true };
        var agentId = Guid.NewGuid();
        chat.ApplyLibraryCatalogs(new RemoteLibrary
        {
            Projects = [lumi, fluent],
            Lumis = [new RemoteLumi { Id = agentId, Name = "Coding Lumi" }]
        });
        chat.ApplyCatalogs(new RemoteSettings
        {
            PreferredModel = "model-a",
            AvailableModels = ["model-a", "model-b"],
            ModelReasoningEfforts = ["model-a=Low,High", "model-b=Low,High"]
        });
        chat.ProjectValue = fluent.Id.ToString();
        chat.ProjectName = fluent.Name;

        chat.RememberDraftBeforeSetup();
        chat.ApplyStartSetup(new RemoteChatSetup
        {
            ProjectId = lumi.Id, ProjectName = lumi.Name, AgentId = agentId, AgentName = "Coding Lumi",
            Model = "model-b", Quality = "High", UseWorktree = true
        });
        chat.RestoreDraftBeforeSetup();
        chat.PromptText = "Plan the release";
        var sending = chat.SendCommand.ExecuteAsync(null);

        var send = Assert.Single(sink.Commands);
        Assert.Equal(fluent.Id.ToString(), send.Get("projectId"));
        Assert.False(send.GetBool("worktree"));
        Assert.Null(send.Get("useChatSetup"));
        Assert.Null(send.Get("agentId"));
        // Every first message carries the model on screen: the draft's own, not the setup's.
        Assert.Equal("model-a", send.Get("model"));
        Assert.Null(send.Get("quality"));
        sink.Completion.SetResult(new RemoteCommandResult { Ok = true, ChatId = Guid.NewGuid() });
        await sending;
    }

    private sealed class RecordingSink : IRemoteCommandSink
    {
        public List<RemoteCommand> Commands { get; } = [];
        public TaskCompletionSource<RemoteCommandResult> Completion { get; } = new();
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            Commands.Add(command);
            return Completion.Task;
        }
        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse
            {
                Ok = true, FileName = fileName, Path = @"C:\Temp\20261009-180001-a1b2c3d4e5f6.pdf"
            });
    }
}
