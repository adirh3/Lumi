using System.Text.Json;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>
/// How a turn's work folds and unfolds, told by a PC without cards (Lumi 1.2 and earlier), whose rows read as one card each.
/// </summary>
public sealed class WorkTimelineTests
{
    [Fact]
    public void RecordedQaExpandedWorkContainsPreamblesRatherThanLeavingThemAsTranscriptSiblings()
    {
        var chatId = Guid.Parse("8a9abc0c-67cb-498c-8ac1-1003220be758");
        var chat = new MobileChatViewModel(new TimelineSink());
        chat.Reset(chatId, "QA Mobile Timeline and Git");
        var transcript = RecordedQaTranscript(chatId);
        chat.ApplyTranscript(transcript);
        var turn = chat.Turns[0];
        var work = Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
        Assert.Equal("Worked for 58s · 2 actions", work.Label);
        Assert.False(work.IsExpanded);
        Assert.Empty(work.InnerItems);
        Assert.Equal(3, turn.DisplayItems.Count);

        // The live simulator was left in exactly this expanded state. These rows must now be
        // children of one Work component, not siblings that look like independent preambles.
        work.IsExpanded = !work.IsExpanded;
        Assert.Equal(3, turn.DisplayItems.Count);
        Assert.Same(work, turn.DisplayItems[1]);
        Assert.Equal(5, work.InnerItems.Count);
        Assert.Equal(new[] { "QA PREAMBLE ONE\n", "QA PREAMBLE TWO\n" },
            work.InnerItems.OfType<AssistantItemViewModel>().Select(item => item.Text));
        Assert.Equal("QA FINAL ANSWER", Assert.IsType<AssistantItemViewModel>(turn.DisplayItems[^1]).Text);
        Assert.Equal(new[] { "user", "error" }, chat.Turns[1].DisplayItems.Select(item => item.Kind));

        transcript.Revision++;
        chat.ApplyTranscript(transcript);
        Assert.True(work.IsExpanded);
        Assert.Equal(3, turn.DisplayItems.Count);
        Assert.Equal(5, work.InnerItems.Count);
        // Folding keeps the steps it built, so the summary closes over them instead of emptying first.
        work.IsExpanded = !work.IsExpanded;
        Assert.False(work.IsExpanded);
        Assert.Equal(5, work.InnerItems.Count);
        Assert.Equal(3, turn.DisplayItems.Count);
    }

    [Fact]
    public void ActiveRowsStayChronologicalAndStreamInPlaceUntilAuthoritativeCompletion()
    {
        var chatId = Guid.NewGuid();
        var sink = new TimelineSink();
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Timeline");
        var transcript = Timeline(chatId, completed: false);
        chat.ApplyTranscript(transcript);
        var turn = Assert.Single(chat.Turns);
        Assert.Equal(new[] { "user", "preamble", "research-detail", "interim", "verify-detail", "answer" },
            turn.DisplayItems.Select(item => item.Id));
        var answer = Assert.IsType<AssistantItemViewModel>(turn.Items[^1]);
        Assert.True(chat.ApplyDelta(new RemoteStreamDelta
        {
            ChatId = chatId, ItemId = "answer", Offset = answer.Text.Length, Text = " continues"
        }));
        Assert.Same(answer, turn.DisplayItems[^1]);
        Assert.Equal("Final answer continues", answer.Text);
        Assert.Equal(0, sink.DetailRequests);

        // Status can arrive before the authoritative transcript: do not guess completion from idle.
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId });
        Assert.DoesNotContain(turn.DisplayItems, item => item is WorkSummaryItemViewModel);
        var completed = Timeline(chatId, completed: true);
        completed.Revision = 2;
        completed.Turns[0].Items[^1].Text = answer.Text;
        chat.ApplyTranscript(completed);

        Assert.Same(answer, turn.DisplayItems[^1]);
        Assert.Equal("Final answer continues", answer.Text);
        Assert.Equal(new[] { "user", "work-preamble", "answer" }, turn.DisplayItems.Select(item => item.Id));
        Assert.False(answer.IsStreaming);
        Assert.Equal(0, sink.DetailRequests);
    }

    [Theory]
    [InlineData(3_200, "Worked for 3s · 3 actions")]
    [InlineData(91_000, "Worked for 1m 31s · 3 actions")]
    public async Task CompletionCollapsesPreamblesAndExpandReviewsOriginalChronologyWithoutFetchingHistory(
        double duration, string expectedLabel)
    {
        var chatId = Guid.NewGuid();
        var sink = new TimelineSink();
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Timeline");
        var transcript = Timeline(chatId, completed: true);
        transcript.Turns[0].WorkDurationMs = duration;
        chat.ApplyTranscript(transcript);
        var turn = Assert.Single(chat.Turns);
        var work = Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
        Assert.Equal(expectedLabel, work.Label);
        Assert.False(work.IsExpanded);
        Assert.False(work.HasFailures);
        Assert.DoesNotContain(turn.DisplayItems, item => item.Id is "preamble" or "interim");

        work.IsExpanded = !work.IsExpanded;
        Assert.True(work.IsExpanded);
        Assert.Equal(new[] { "user", "preamble", "research-detail", "interim", "verify-detail", "answer" }, VisibleChronology(turn));
        Assert.Equal(new[] { "user", "work-preamble", "answer" }, turn.DisplayItems.Select(item => item.Id));
        Assert.Equal(new[] { "preamble", "research-detail", "interim", "verify-detail" }, work.InnerItems.Select(item => item.Id));
        Assert.Equal(0, sink.DetailRequests);

        Assert.IsType<WorkGroupViewModel>(work.InnerItems.Single(item => item.Id == "verify-detail")).IsExpanded = true;
        await Task.Yield();
        Assert.Equal(1, sink.DetailRequests);
        Assert.Equal("verify-detail", sink.LastActivityId);

        work.IsExpanded = !work.IsExpanded;
        Assert.False(work.IsExpanded);
        Assert.Equal(new[] { "user", "work-preamble", "answer" }, turn.DisplayItems.Select(item => item.Id));
        Assert.Equal(new[] { "preamble", "research-detail", "interim", "verify-detail" }, work.InnerItems.Select(item => item.Id));
    }

    [Fact]
    public void AnOlderPcsRowsAndStepsReadAsTheSameCards()
    {
        using var turn = new TranscriptTurnViewModel("turn");
        turn.Apply(new RemoteTranscriptTurn
        {
            Id = "turn",
            Items =
            [
                new() { Id = "w1", Kind = "activity", Status = "Completed", ActionCount = 3, DurationMs = 72_000, Icon = "edit" },
                new() { Id = "w2", Kind = "activity", Status = "Failed", ActionCount = 1, DurationMs = 3_000 },
                new() { Id = "w4", Kind = "activity", Status = "InProgress", ActionCount = 2, Label = "Running device tests...", Icon = "terminal", DetailVersion = 7 }
            ]
        });
        Assert.Equal(new[]
        {
            ("Worked for 1m 12s", "3 actions", "edit", false, false),
            ("Finished with an issue for 3s", "1 action", "mixed", false, true),
            ("Running device tests...", "2 actions", "terminal", true, false)
        }, turn.Items.Cast<WorkGroupViewModel>().Select(card => (card.Label, card.Meta, card.IconKey, card.IsActive, card.HasFailures)));

        var steps = WorkWithoutCards.WithSteps(new RemoteActivityDetails
        {
            Tools =
            [
                new() { Id = "read", Name = "view", DisplayName = "Read App.cs", Icon = "read", Category = "research", Input = """{"path":"App.cs"}""" },
                new() { Id = "edit", Name = "edit", Category = "work", Status = "Failed", Output = "No match" },
                new() { Id = "reread", Name = "view", Category = "research", Status = "InProgress" }
            ]
        }).Steps!;
        // Their categories were headings, never an order.
        Assert.Equal(new[] { ("read", "Read App.cs", null), ("edit", "edit", "Failed"), ("reread", "view", "InProgress") },
            steps.Select(step => (step.Id, step.Name!, step.Status)));
        Assert.Contains("App.cs", steps[0].Parameters);
        Assert.Equal("No match", steps[1].Result);
    }

    /// <summary>Such a PC says that Lumi thought, never what. The card says why it can't be read rather than open onto nothing.</summary>
    [Theory]
    [InlineData("Completed", 0)]
    [InlineData("InProgress", null)]
    public async Task ThinkingAnOlderPcKeepsToItselfOpensOntoWhatWouldShowIt(string status, int? steps)
    {
        using var turn = new TranscriptTurnViewModel("turn", work: new WorkSource((_, _) =>
            Task.FromResult<RemoteActivityDetails?>(WorkWithoutCards.WithSteps(new RemoteActivityDetails()))));
        turn.Apply(new RemoteTranscriptTurn
        {
            Id = "turn",
            Items = [new() { Id = "thought", Kind = "activity", Status = status, ActionCount = steps, Label = "Thought through the response" }]
        });

        var thought = Assert.IsType<ReasoningCardViewModel>(Assert.Single(turn.Items));
        Assert.Equal(status == "InProgress", thought.IsActive);
        Assert.Null(thought.Summary);
        thought.IsExpanded = true;
        await Task.Yield();
        Assert.Equal("Update Lumi on your computer to read what it thought.", thought.Content);
    }

    /// <summary>
    /// Laying out every step of a reply Lumi has been at for hours holds a phone's screen for many seconds. So the latest
    /// steps show, and the others wait behind a line, whether the PC sends cards or not.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALongReplyShowsItsLatestStepsWhileLumiWorks(bool sendsCards)
    {
        using var turn = new TranscriptTurnViewModel("turn", work: new WorkSource((_, _) => Task.FromResult<RemoteActivityDetails?>(null)));
        turn.Apply(Reply(100));

        // What needs the user, and what still runs, stays in view.
        Assert.Equal(["user", "earlier-user", "question", "running", .. Steps(76, 100)], Shown());
        var line = Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
        Assert.Equal("Earlier steps", line.Label);

        // Not every step moves one out of view, and none does while the user reads back.
        turn.Apply(Reply(123));
        Assert.Equal(Steps(76, 123), Shown().Skip(4));
        turn.Apply(Reply(130), isReadBack: true);
        Assert.Equal(Steps(76, 130), Shown().Skip(4));
        turn.Apply(Reply(130));
        Assert.Equal(Steps(106, 130), Shown().Skip(4));

        // A step the user has open stays, and the line lists the others.
        Assert.IsAssignableFrom<WorkCardViewModel>(turn.DisplayItems.Single(item => item.Id == "step-107")).IsExpanded = true;
        turn.Apply(Reply(160));
        Assert.Equal(["user", "earlier-user", "question", "running", "step-107", .. Steps(136, 160)], Shown());
        line.IsExpanded = true;
        await Task.Yield();
        Assert.Equal(Steps(0, 136), line.InnerItems.Select(item => item.Id));
        Assert.Equal(["user", "earlier-user", "question", "running", .. Steps(136, 160)], Shown());

        List<string> Shown() => turn.DisplayItems.Select(item => item.Id).ToList();
        static IEnumerable<string> Steps(int from, int to) => Enumerable.Range(from, to - from).Select(step => $"step-{step}");
        RemoteTranscriptTurn Reply(int steps)
        {
            var rows = Enumerable.Range(0, steps).Select(step => Work($"step-{step}")).ToList();
            rows.Insert(0, new() { Id = "user", Kind = RemoteProtocol.ItemKinds.User, Text = "Go on until it's done" });
            rows.Insert(11, new() { Id = "question", Kind = RemoteProtocol.ItemKinds.Question, Question = new RemoteQuestion { QuestionId = "q", Text = "Which one?" } });
            rows.Insert(21, Work("running", isActive: true));
            return new RemoteTranscriptTurn { Id = "turn", HasWorkCards = sendsCards, Items = rows };
        }
        RemoteTranscriptItem Work(string id, bool isActive = false) => sendsCards
            ? new() { Id = $"activity-{id}", Kind = RemoteProtocol.ItemKinds.Activity, Cards = [new RemoteWorkCard { Id = id, Label = id, IsActive = isActive }] }
            : new() { Id = id, Kind = RemoteProtocol.ItemKinds.Activity, Status = isActive ? "InProgress" : "Completed", ActionCount = 1, Label = id };
    }

    [Fact]
    public void CollapseLeavesUserAttachmentsQuestionErrorsAndGeneratedFilesUsable()
    {
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(new TimelineSink());
        chat.Reset(chatId, "Important rows");
        var transcript = Timeline(chatId, completed: true);
        var remote = transcript.Turns[0];
        remote.Items[0].Attachments = [new RemoteAttachment { Path = "input.txt", FileName = "input.txt" }];
        remote.Items.InsertRange(3,
        [
            new RemoteTranscriptItem
            {
                Id = "question", Kind = RemoteProtocol.ItemKinds.Question,
                Question = new RemoteQuestion
                {
                    QuestionId = "question-id", Text = "Choose", Options = ["A", "B"]
                }
            },
            new RemoteTranscriptItem { Id = "error", Kind = RemoteProtocol.ItemKinds.Error, Text = "Recovered issue" },
            new RemoteTranscriptItem
            {
                Id = "file", Kind = RemoteProtocol.ItemKinds.File,
                Attachments = [new RemoteAttachment
                {
                    MessageId = Guid.NewGuid(), FileName = "result.txt", Path = "result.txt"
                }]
            }
        ]);
        chat.ApplyTranscript(transcript);
        var turn = Assert.Single(chat.Turns);
        Assert.Equal(new[] { "user", "work-preamble", "question", "error", "answer" },
            turn.DisplayItems.Select(item => item.Id));
        Assert.Single(Assert.IsType<UserTurnItemViewModel>(turn.DisplayItems[0]).Attachments);
        Assert.Equal("question-id", Assert.IsType<QuestionItemViewModel>(turn.DisplayItems[2]).QuestionId);
        Assert.Equal("Recovered issue", Assert.IsType<ErrorItemViewModel>(turn.DisplayItems[3]).Text);
        // A generated file goes with the answer that closes the turn, as the desktop shows it.
        var closing = Assert.IsType<AssistantItemViewModel>(turn.DisplayItems[^1]);
        Assert.NotNull(Assert.Single(closing.Files).File.MessageId);
        Assert.Equal("file", turn.Items[4].Id);

        var protectedRows = turn.DisplayItems.Where(item =>
            item is QuestionItemViewModel or ErrorItemViewModel).ToArray();
        var work = Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
        work.IsExpanded = !work.IsExpanded;
        Assert.Equal(new[] { "user", "work-preamble", "question", "error", "answer" },
            turn.DisplayItems.Select(item => item.Id));
        Assert.Equal(protectedRows, turn.DisplayItems.Where(item =>
            item is QuestionItemViewModel or ErrorItemViewModel));
        Assert.Single(closing.Files);
        Assert.Equal(new[] { "preamble", "research-detail", "interim", "verify-detail" }, work.InnerItems.Select(item => item.Id));
        Assert.DoesNotContain(work.InnerItems, item =>
            item is UserTurnItemViewModel or QuestionItemViewModel or ErrorItemViewModel or FileItemViewModel);
    }

    [Fact]
    public void AnnouncedFilesStayAfterTheReplyWithoutChangingCanonicalOrderOrIdentity()
    {
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        using var turn = new TranscriptTurnViewModel("deliverables");
        var remote = new RemoteTranscriptTurn
        {
            Id = "deliverables",
            Items =
            [
                new() { Id = "file-a", Kind = RemoteProtocol.ItemKinds.File,
                    Attachments = [new() { MessageId = firstId, FileName = "report.pdf" }] },
                new() { Id = "answer", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Your report is ready." },
                new() { Id = "file-b", Kind = RemoteProtocol.ItemKinds.File,
                    Attachments = [new() { MessageId = secondId, FileName = "data.xlsx" }] }
            ]
        };
        turn.Apply(remote);
        var first = Assert.IsType<FileItemViewModel>(turn.Items[0]);
        var last = Assert.IsType<FileItemViewModel>(turn.Items[2]);
        Assert.Equal(new[] { "file-a", "answer", "file-b" }, turn.Items.Select(item => item.Id));
        Assert.Equal(new[] { "answer", "file-a", "file-b" }, turn.DisplayItems.Select(item => item.Id));

        remote.Items.Add(new() { Id = "followup", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Both files include the totals." });
        turn.Apply(remote);
        Assert.Equal(new[] { "answer", "followup", "file-a", "file-b" }, turn.DisplayItems.Select(item => item.Id));
        Assert.Same(first, turn.DisplayItems[^2]);
        Assert.Same(last, turn.DisplayItems[^1]);
        Assert.Equal(firstId, Assert.Single(first.Files).File.MessageId);
        Assert.Equal(secondId, Assert.Single(last.Files).File.MessageId);

        remote.Items.RemoveRange(1, 3);
        turn.Apply(remote);
        Assert.Same(first, Assert.Single(turn.DisplayItems));
    }

    [Fact]
    public void ReconnectPreservesFrozenTimingExpansionAndFinalAnswerIdentity()
    {
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(new TimelineSink());
        chat.Reset(chatId, "History");
        var transcript = Timeline(chatId, completed: true);
        transcript.RevisionEpoch = "first-server";
        transcript.Revision = 80;
        transcript.IsLatestWindow = false;
        transcript.HasLaterMessages = true;
        chat.ApplyTranscript(transcript);
        var turn = Assert.Single(chat.Turns);
        var work = Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
        work.IsExpanded = !work.IsExpanded;

        var restored = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(transcript, RemoteJsonContext.Default.RemoteTranscript),
            RemoteJsonContext.Default.RemoteTranscript)!;
        restored.RevisionEpoch = "restarted-server";
        restored.Revision = 1;
        restored.Status.IsBusy = true;
        chat.ApplyTranscript(restored);
        Assert.Same(work, turn.DisplayItems[1]);
        Assert.True(work.IsExpanded);
        Assert.Equal("Worked for 1m 31s · 3 actions", work.Label);
        Assert.Equal("answer", turn.DisplayItems[^1].Id);
        Assert.Equal("Final answer", Assert.IsType<AssistantItemViewModel>(turn.DisplayItems[^1]).Text);
    }

    [Fact]
    public void InterruptedOrLegacyTurnsNeverHideTheirOnlyAssistantResponse()
    {
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(new TimelineSink());
        chat.Reset(chatId, "Stopped");
        var transcript = Timeline(chatId, completed: false);
        transcript.Status.IsBusy = false;
        transcript.Turns[0].Items.RemoveAt(5);
        transcript.Turns[0].Items[4].Status = "Stopped";
        transcript.Turns[0].Items.Add(new RemoteTranscriptItem
        {
            Id = "error", Kind = RemoteProtocol.ItemKinds.Error, Text = "Canceled"
        });
        chat.ApplyTranscript(transcript);
        var turn = Assert.Single(chat.Turns);
        Assert.Equal(turn.Items, turn.DisplayItems);
        Assert.Contains(turn.DisplayItems, item => item.Id == "preamble");
        Assert.StartsWith("Stopped", Assert.IsType<WorkGroupViewModel>(turn.DisplayItems[4]).Label);
        Assert.IsType<ErrorItemViewModel>(turn.DisplayItems[^1]);
    }

    /// <summary>Words for a row the phone folded mean the turn goes on after all, so it is read again, and stays as it is until then.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WordsForAFoldedRowAskForTheTurnAgain(bool expanded)
    {
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(new TimelineSink());
        chat.Reset(chatId, "Late stream");
        chat.ApplyTranscript(Timeline(chatId, completed: true));
        var turn = Assert.Single(chat.Turns);
        var work = Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
        work.IsExpanded = expanded;

        Assert.False(chat.ApplyDelta(new RemoteStreamDelta { ChatId = chatId, ItemId = "preamble", Offset = "Checking first".Length, Text = " more" }));
        Assert.Same(work, turn.DisplayItems[1]);
        Assert.Equal(expanded, work.IsExpanded);

        chat.ApplyTranscript(Timeline(chatId, completed: false));
        Assert.Equal(new[] { "user", "preamble", "research-detail", "interim", "verify-detail", "answer" }, turn.DisplayItems.Select(item => item.Id));
    }

    private static RemoteTranscript Timeline(Guid chatId, bool completed) => new()
    {
        ChatId = chatId,
        Revision = 1,
        TotalRawMessageCount = 6,
        WindowEndMessageIndex = 6,
        Status = new RemoteChatStatus { ChatId = chatId, IsBusy = !completed },
        Turns =
        [
            new RemoteTranscriptTurn
            {
                Id = "turn",
                FinalAnswerId = completed ? "answer" : null,
                WorkDurationMs = completed ? 91_000 : null,
                Items =
                [
                    new RemoteTranscriptItem { Id = "user", Kind = "user", Text = "Do it" },
                    new RemoteTranscriptItem { Id = "preamble", Kind = "assistant", Text = "Checking first" },
                    new RemoteTranscriptItem
                    {
                        Id = "research", Kind = "activity", ActivityId = "research-detail",
                        ActionCount = 2, Status = "Completed", DurationMs = 1_000
                    },
                    new RemoteTranscriptItem { Id = "interim", Kind = "assistant", Text = "Now verifying" },
                    new RemoteTranscriptItem
                    {
                        Id = "verify", Kind = "activity", ActivityId = "verify-detail",
                        ActionCount = 1, Status = "Completed", DurationMs = 3_000
                    },
                    new RemoteTranscriptItem
                    {
                        Id = "answer", Kind = "assistant", Text = "Final answer", IsStreaming = !completed
                    }
                ]
            }
        ]
    };

    private static IEnumerable<string> VisibleChronology(TranscriptTurnViewModel turn) =>
        turn.DisplayItems.SelectMany(item => item is WorkSummaryItemViewModel work
            ? (IEnumerable<TranscriptItemViewModel>)work.InnerItems
            : [item]).Select(item => item.Id);

    internal static RemoteTranscript RecordedQaTranscript(Guid chatId)
    {
        // Display-relevant fields of the real compact response from desktop PID 77232.
        var transcript = JsonSerializer.Deserialize("""
            {
              "revision": 1, "windowEndMessageIndex": 9, "totalRawMessageCount": 9,
              "isLatestWindow": true, "status": { "isBusy": false, "isStreaming": false },
              "turns": [
                {
                  "id": "turn-0", "finalAnswerId": "43a1dc625cd643d689fd7646ac2d1ce2",
                  "workDurationMs": 58261.5555,
                  "items": [
                    { "id": "17f3a3d779514c9f91b0c93552006d9b", "kind": "user", "text": "QA chronology request" },
                    { "id": "activity-5b7551e1ee834ad98d95274b382b4ef4", "kind": "activity", "status": "Completed" },
                    { "id": "88b852c448e7447d854bb511ed8c9529", "kind": "assistant", "text": "QA PREAMBLE ONE\n" },
                    { "id": "activity-84d546e82ecb4547be627ab037baf9ab", "kind": "activity", "status": "Completed", "actionCount": 1, "durationMs": 27290.1523 },
                    { "id": "7341167d7b874750aec8e2b7bc1093ec", "kind": "assistant", "text": "QA PREAMBLE TWO\n" },
                    { "id": "activity-0dc20c48e23245fc868ed43c7eca2c0c", "kind": "activity", "status": "Completed", "actionCount": 1, "durationMs": 25371.5383 },
                    { "id": "43a1dc625cd643d689fd7646ac2d1ce2", "kind": "assistant", "text": "QA FINAL ANSWER" }
                  ]
                },
                {
                  "id": "turn-1",
                  "items": [
                    { "id": "c2e74e6460f14e10a2043ff5a4967d12", "kind": "user", "text": "Second QA request" },
                    { "id": "664200aff58f41a7b50faf526b0f016a", "kind": "error", "text": "Error: Session is already tracked by this client." }
                  ]
                }
              ]
            }
            """, RemoteJsonContext.Default.RemoteTranscript)!;
        transcript.ChatId = chatId;
        transcript.Status.ChatId = chatId;
        return transcript;
    }

    private sealed class TimelineSink : IRemoteCommandSink, IRemoteActivityDetailSink
    {
        public int DetailRequests { get; private set; }
        public string? LastActivityId { get; private set; }
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });
        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });
        public Task<RemoteActivityDetails?> GetActivityDetailsAsync(Guid chatId, string cardId, string? stepId)
        {
            DetailRequests++;
            LastActivityId = cardId;
            return Task.FromResult<RemoteActivityDetails?>(new RemoteActivityDetails
            {
                ChatId = chatId, ActivityId = cardId, Steps = []
            });
        }
    }
}
