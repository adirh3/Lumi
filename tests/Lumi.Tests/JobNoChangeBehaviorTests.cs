using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Permissions;
using Lumi.Services.Remote;
using Lumi.UI;
using Lumi.ViewModels;
using Xunit;
using Chat = Lumi.Models.Chat;

namespace Lumi.Tests;

/// <summary>
/// Quiet delivery: each run of a time or chat-event job reports whether it found news. A run with news
/// replies as before; one without shows only as its job's status line, or nothing at all.
/// </summary>
[Collection("Headless UI")]
public sealed class JobNoChangeBehaviorTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 11, 9, 10, 0, 0, TimeSpan.FromHours(2));

    public JobNoChangeBehaviorTests() => Loc.Load("en");

    public void Dispose() => Loc.Load("en");

    [Theory]
    [InlineData(null, BackgroundJobNoChangeBehaviors.Reply)]
    [InlineData("", BackgroundJobNoChangeBehaviors.Reply)]
    [InlineData("Reply", BackgroundJobNoChangeBehaviors.Reply)]
    [InlineData("status_line", BackgroundJobNoChangeBehaviors.StatusLine)]
    [InlineData(" STATUS_LINE ", BackgroundJobNoChangeBehaviors.StatusLine)]
    [InlineData("silent", BackgroundJobNoChangeBehaviors.Silent)]
    public void DeliveryAcceptsOnlyItsThreeValues(string? value, string expected)
    {
        Assert.True(BackgroundJobNoChangeBehaviors.TryNormalize(value, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("status line")]
    [InlineData("quiet")]
    [InlineData("sometimes")]
    public void OtherDeliveryValuesAreRejectedAndReadAsReply(string value)
    {
        Assert.False(BackgroundJobNoChangeBehaviors.TryNormalize(value, out _));
        Assert.Equal(BackgroundJobNoChangeBehaviors.Reply, BackgroundJobNoChangeBehaviors.Normalize(value));
    }

    [Fact]
    public void OnlyTimeAndChatEventJobsHaveQuietDelivery()
    {
        Assert.True(BackgroundJobNoChangeBehaviors.SupportsQuietDelivery(BackgroundJobTriggerTypes.Time));
        Assert.True(BackgroundJobNoChangeBehaviors.SupportsQuietDelivery(BackgroundJobTriggerTypes.ChatEvent));
        Assert.False(BackgroundJobNoChangeBehaviors.SupportsQuietDelivery(BackgroundJobTriggerTypes.Script));

        Assert.True(new BackgroundJob { NoChangeBehavior = BackgroundJobNoChangeBehaviors.Silent }.HasQuietDelivery);
        Assert.False(new BackgroundJob().HasQuietDelivery);
        Assert.False(new BackgroundJob
        {
            TriggerType = BackgroundJobTriggerTypes.Script,
            NoChangeBehavior = BackgroundJobNoChangeBehaviors.StatusLine,
        }.HasQuietDelivery);
    }

    [Fact]
    public void StatusIsOneTrimmedLineOfBoundedLength()
    {
        Assert.Equal("Still pending approval", ChatRunVisibility.NormalizeStatus("  Still\n pending\tapproval "));
        Assert.Equal("", ChatRunVisibility.NormalizeStatus("   "));
        var longStatus = ChatRunVisibility.NormalizeStatus(new string('x', 500));
        Assert.Equal(ChatRunVisibility.MaxStatusLength, longStatus.Length);
        Assert.EndsWith("…", longStatus);
    }

    [Fact]
    public void QuietMaskCoversPendingAndQuietRunsUpToTheNextUserMessage()
    {
        var job = new BackgroundJob { Name = "BAMI" };
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Hi" },
            new() { Role = "assistant", Content = "Hello" },
            Wake(job, JobRunOutcomes.Quiet, "Pending"),
            new() { Role = "tool", ToolName = "web_search" },
            new() { Role = "assistant", Content = "Nothing new." },
            Wake(job, JobRunOutcomes.Notified, "Approved"),
            new() { Role = "assistant", Content = "Approved!" },
            Wake(job, JobRunOutcomes.Pending),
            new() { Role = "assistant", Content = "Checking" },
            new() { Role = "user", Content = "Thanks" },
        };

        Assert.Equal([false, false, true, true, true, false, false, true, true, false], ChatRunVisibility.QuietMask(messages));
        Assert.True(ChatRunVisibility.IsQuietWake(messages[2]));
        Assert.False(ChatRunVisibility.IsQuietWake(messages[5]));
        Assert.True(ChatRunVisibility.IsQuietWake(messages[7]));
    }

    [Fact]
    public void ConsecutiveQuietRunsOfAJobAreOneRowShowingTheLatest()
    {
        var bami = new BackgroundJob { Name = "BAMI" };
        var lionrock = new BackgroundJob { Name = "Lionrock" };
        var askIam = new BackgroundJob { Name = "AskIAM" };
        var first = Wake(bami, JobRunOutcomes.Quiet, "0 of 2", At);
        var other = Wake(lionrock, JobRunOutcomes.Quiet, "No replies", At.AddHours(1));
        var silent = Wake(askIam, JobRunOutcomes.Quiet, "Waiting", At.AddHours(1), BackgroundJobNoChangeBehaviors.Silent);
        var second = Wake(bami, JobRunOutcomes.Quiet, "1 of 2", At.AddHours(2));
        var checking = Wake(bami, JobRunOutcomes.Pending);
        checking.Timestamp = At.AddHours(4);

        var rows = ChatRunVisibility.Rows(ChatRunVisibility.Entries([first, other, silent, second, checking]));

        Assert.Equal(2, rows.Count);
        Assert.Contains(other.Id, rows.Keys);
        var row = rows[checking.Id];
        Assert.True(row.IsPending);
        Assert.Equal("1 of 2", row.Status);
        Assert.Equal(3, row.RunCount);
        Assert.Equal(At.AddHours(4), row.At);
        Assert.Equal(At.AddHours(1), rows[other.Id].At);
    }

    [Fact]
    public void AnExchangeThatShowsEndsTheStreakAndKeepsTheEarlierRow()
    {
        var job = new BackgroundJob { Name = "BAMI" };
        var before = Wake(job, JobRunOutcomes.Quiet, "0 of 2", At);
        var user = new ChatMessage { Role = "user", Content = "Any news?" };
        var after = Wake(job, JobRunOutcomes.Quiet, "1 of 2", At.AddHours(2));

        var rows = ChatRunVisibility.Rows(ChatRunVisibility.Entries([before, user, after]));

        Assert.Equal(2, rows.Count);
        Assert.Equal(1, rows[before.Id].RunCount);
        Assert.Equal(1, rows[after.Id].RunCount);
    }

    [Fact]
    public void InterruptedRunsSettleAsNotifiedSoTheyShow()
    {
        var job = new BackgroundJob { Name = "BAMI" };
        var pending = Wake(job, JobRunOutcomes.Pending);
        var quiet = Wake(job, JobRunOutcomes.Quiet, "Pending");

        Assert.True(ChatRunVisibility.SettleInterrupted([pending, quiet]));
        Assert.Equal(JobRunOutcomes.Notified, pending.JobRun!.Outcome);
        Assert.Equal(JobRunOutcomes.Quiet, quiet.JobRun!.Outcome);
        Assert.False(ChatRunVisibility.SettleInterrupted([pending, quiet]));
    }

    [Fact]
    public void WakePromptAsksOnlyQuietDeliveryJobsToReportTheirOutcome()
    {
        var reply = ChatViewModel.BuildBackgroundJobPrompt(new BackgroundJob { Name = "Digest", Prompt = "Summarize." }, "Scheduled run.");
        Assert.DoesNotContain("report_outcome", reply);
        Assert.EndsWith("Respond as Lumi in this chat. Be concise, explain what changed or what you found, and mention what you will keep watching if the job remains enabled.", reply);

        var script = ChatViewModel.BuildBackgroundJobPrompt(new BackgroundJob
        {
            Name = "Probe",
            Prompt = "Report.",
            TriggerType = BackgroundJobTriggerTypes.Script,
            NoChangeBehavior = BackgroundJobNoChangeBehaviors.StatusLine,
        }, "Script exited.");
        Assert.DoesNotContain("report_outcome", script);

        var watcher = ChatViewModel.BuildBackgroundJobPrompt(new BackgroundJob
        {
            Name = "Approval",
            Prompt = "Check the request.",
            NoChangeBehavior = BackgroundJobNoChangeBehaviors.StatusLine,
            LastReportedStatus = "Pending with 2 approvers",
        }, "Scheduled run.");
        Assert.Contains("manage_jobs(action: \"report_outcome\")", watcher);
        Assert.Contains("only its status line", watcher);
        Assert.Contains("Last reported status: Pending with 2 approvers", watcher);
        Assert.True(RemoteJobWake.IsJobWake("Lumi Job - Approval", watcher));

        var silent = ChatViewModel.BuildBackgroundJobPrompt(new BackgroundJob
        {
            Name = "Approval",
            Prompt = "Check the request.",
            NoChangeBehavior = BackgroundJobNoChangeBehaviors.Silent,
        }, "Scheduled run.");
        Assert.Contains("shows the user nothing", silent);
        Assert.Contains("Last reported status: none yet.", silent);
    }

    [Theory]
    [InlineData("{\"action\":\"report_outcome\",\"notify\":false}", true)]
    [InlineData("{\"action\":\" Report_Outcome \"}", true)]
    [InlineData("{\"action\":\"list\"}", false)]
    [InlineData("{}", false)]
    [InlineData(null, false)]
    public void RecognizesOutcomeReports(string? arguments, bool expected)
        => Assert.Equal(expected, ChatViewModel.IsJobOutcomeReport(arguments));

    [Fact]
    public void OutcomeReportsNeverWaitForApprovalUnlessPolicyRequiresIt()
    {
        static PermissionRequestCustomTool ManageJobs(string action, bool managed = false) => new()
        {
            ToolName = "manage_jobs",
            ToolDescription = "Manage jobs",
            Args = JsonDocument.Parse($"{{\"action\":\"{action}\"}}").RootElement.Clone(),
            ManagedApprovalRequired = managed ? true : null,
        };

        Assert.False(SessionConfigBuilder.NeedsPerson(ApprovalMode.AskFirst, ManageJobs("report_outcome")));
        Assert.True(SessionConfigBuilder.NeedsPerson(ApprovalMode.AskFirst, ManageJobs("delete")));
        Assert.True(SessionConfigBuilder.NeedsPerson(ApprovalMode.FullAccess, ManageJobs("report_outcome", managed: true)));
    }

    [Fact]
    public void OutcomeReportOutsideAJobRunIsRejected()
    {
        var chat = new Chat { Title = "Approvals" };
        using var viewModel = new ChatViewModel(new DataStore(new AppData { Chats = [chat] }), TestCopilot.Shared);

        Assert.Contains("not a job run", viewModel.RecordJobRunOutcome(chat.Id, notify: false, "Pending"));
    }

    [Fact]
    public void ManageJobsCreatesUpdatesAndDescribesTheSetting()
    {
        var chat = new Chat { Title = "Approvals" };
        var data = new AppData { Chats = [chat] };
        var manager = new LumiFeatureManager(new DataStore(data));

        var created = manager.ManageJobs(
            "create",
            name: "Approval watch",
            prompt: "Check the request.",
            triggerType: BackgroundJobTriggerTypes.Time,
            scheduleType: BackgroundJobScheduleTypes.Interval,
            intervalMinutes: 120,
            defaultChatId: chat.Id,
            noChangeBehavior: "status_line");
        Assert.True(created.DataChanged);
        var job = Assert.Single(data.BackgroundJobs);
        Assert.Equal(BackgroundJobNoChangeBehaviors.StatusLine, job.NoChangeBehavior);

        Assert.True(manager.ManageJobs("update", identifier: job.Id.ToString(), noChangeBehavior: "silent").DataChanged);
        Assert.Equal(BackgroundJobNoChangeBehaviors.Silent, job.NoChangeBehavior);

        var rejected = manager.ManageJobs("update", identifier: job.Id.ToString(), noChangeBehavior: "sometimes");
        Assert.False(rejected.DataChanged);
        Assert.Equal(BackgroundJobNoChangeBehaviors.Silent, job.NoChangeBehavior);

        Assert.Contains("when nothing changed: silent", manager.ManageJobs("list").Message);
    }

    [Fact]
    public void ManageJobsDefaultsToReplyingEveryRun()
    {
        var chat = new Chat { Title = "Plans" };
        var data = new AppData { Chats = [chat] };
        new LumiFeatureManager(new DataStore(data)).ManageJobs(
            "create",
            name: "Daily plan",
            prompt: "Plan my day.",
            triggerType: BackgroundJobTriggerTypes.Time,
            scheduleType: BackgroundJobScheduleTypes.Interval,
            intervalMinutes: 60,
            defaultChatId: chat.Id);

        Assert.Equal(BackgroundJobNoChangeBehaviors.Reply, Assert.Single(data.BackgroundJobs).NoChangeBehavior);
    }

    [Fact]
    public void ScriptJobsCannotUseQuietDelivery()
    {
        var chat = new Chat { Title = "Probe" };
        var data = new AppData { Chats = [chat] };
        var manager = new LumiFeatureManager(new DataStore(data));

        var rejected = manager.ManageJobs(
            "create",
            name: "Probe",
            prompt: "Report.",
            triggerType: BackgroundJobTriggerTypes.Script,
            scriptLanguage: "powershell",
            scriptContent: "exit 0",
            defaultChatId: chat.Id,
            noChangeBehavior: BackgroundJobNoChangeBehaviors.Silent);
        Assert.False(rejected.DataChanged);
        Assert.Empty(data.BackgroundJobs);

        Assert.True(manager.ManageJobs(
            "create",
            name: "Probe",
            prompt: "Report.",
            triggerType: BackgroundJobTriggerTypes.Script,
            scriptLanguage: "powershell",
            scriptContent: "exit 0",
            defaultChatId: chat.Id).DataChanged);
        var job = Assert.Single(data.BackgroundJobs);
        Assert.False(manager.ManageJobs("update", identifier: job.Id.ToString(), noChangeBehavior: BackgroundJobNoChangeBehaviors.StatusLine).DataChanged);
        Assert.Equal(BackgroundJobNoChangeBehaviors.Reply, job.NoChangeBehavior);
    }

    [Fact]
    public void JobsContextSaysWhichJobsReplyOnlyWhenARunNotifies()
    {
        var context = SystemPromptBuilder.BuildBackgroundJobsContext(
        [
            new BackgroundJob { Name = "Digest", IsEnabled = true },
            new BackgroundJob { Name = "Approval watch", IsEnabled = true, NoChangeBehavior = BackgroundJobNoChangeBehaviors.StatusLine },
        ]);

        var lines = context.Split('\n');
        Assert.DoesNotContain("delivery:", lines.Single(line => line.Contains("Digest")));
        Assert.Contains("delivery: status_line (replies only when a run notifies)", lines.Single(line => line.Contains("Approval watch")));
    }

    [Fact]
    public void ChatPreviewSkipsQuietRuns()
    {
        var job = new BackgroundJob { Name = "Approval", Prompt = "Check." };
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Watch my request." },
            new() { Role = "assistant", Content = "I'll keep an eye on it." },
        };
        messages.AddRange(QuietRun(job, "Still pending."));

        Assert.Equal("I'll keep an eye on it.", ChatPreviewHelper.FromMessages(messages));
    }

    [Fact]
    public void TranscriptHidesQuietRunsAndKeepsOneStatusLinePerJob()
    {
        var bami = new BackgroundJob { Name = "BAMI", Prompt = "Check BAMI." };
        var lionrock = new BackgroundJob { Name = "Lionrock", Prompt = "Check the thread." };
        var askIam = new BackgroundJob { Name = "AskIAM", Prompt = "Check the exception." };

        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Watch these for me.", Timestamp = At },
            new() { Role = "assistant", Content = "Watching all three.", Timestamp = At },
        };
        messages.AddRange(QuietRun(bami, "Pending, 0 of 2 approvals.", At));
        messages.AddRange(QuietRun(lionrock, "No new replies.", At.AddHours(1)));
        messages.AddRange(QuietRun(bami, "Pending, 1 of 2 approvals.", At.AddHours(2)));
        messages.AddRange(QuietRun(askIam, "Still waiting.", At.AddHours(2), BackgroundJobNoChangeBehaviors.Silent));

        var items = Rebuild(messages).SelectMany(turn => turn.Items).ToList();

        Assert.DoesNotContain(items, item => item is AssistantMessageItem { } assistant
            && assistant.Content.Contains("approvals", StringComparison.Ordinal));
        Assert.DoesNotContain(items, item => item is ToolCallItem);
        var statusLines = items.OfType<JobWakeItem>().ToList();
        Assert.All(statusLines, line => Assert.True(line.IsStatusLine));
        // In chat order: Lionrock's run, then BAMI's latest; BAMI's older run and the silent job show nothing.
        Assert.Equal(["Lionrock", "BAMI"], statusLines.Select(line => line.JobName));
        Assert.Equal("No new replies.", statusLines[0].BodyText);
        Assert.Equal("Pending, 1 of 2 approvals.", statusLines[1].BodyText);
        Assert.False(statusLines[0].HasDuration);
        Assert.Contains("2", statusLines[1].DurationText);
        Assert.Contains("Watching all three.", items.OfType<AssistantMessageItem>().Select(item => item.Content));
    }

    [Fact]
    public void StatusLineEndsTheTranscriptWithoutAModelLabel()
    {
        var job = new BackgroundJob { Name = "BAMI", Prompt = "Check BAMI." };
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Watch BAMI.", Timestamp = At },
            new() { Role = "assistant", Content = "Watching.", Model = "gpt-6-luna", Timestamp = At },
        };
        var run = QuietRun(job, "Pending, 0 of 2.");
        foreach (var message in run.Where(message => message.Role == "assistant"))
            message.Model = "gpt-6-luna";
        messages.AddRange(run);

        var builder = CreateBuilder(messages);
        var turns = builder.Rebuild(messages.Select(message => new ChatMessageViewModel(message)));
        // The run's turn end arrives after its transcript already folded it into the status line.
        builder.AppendModelLabel("gpt-6-luna");

        Assert.Single(turns, turn => turn.Items.OfType<JobWakeItem>().Any());
        Assert.DoesNotContain(turns.SelectMany(turn => turn.Items), item => item is TurnModelItem { IsItemVisible: true });
    }

    [Fact]
    public void RunThatNotifiedRepliesAsAnyJobRun()
    {
        var job = new BackgroundJob { Name = "BAMI", Prompt = "Check BAMI." };
        var messages = new List<ChatMessage>
        {
            Wake(job, JobRunOutcomes.Notified, "Approved"),
            new() { Role = "assistant", Content = "Approved! 🎉", Timestamp = At },
        };

        var items = Rebuild(messages).SelectMany(turn => turn.Items).ToList();

        Assert.False(Assert.Single(items.OfType<JobWakeItem>()).IsStatusLine);
        Assert.Contains("Approved! 🎉", items.OfType<AssistantMessageItem>().Select(item => item.Content));
    }

    [Fact]
    public void StatusLineSaysWhenItCheckedAndHowManyQuietChecksItStandsFor()
    {
        var source = new ChatMessageViewModel(Wake(new BackgroundJob { Name = "BAMI", Prompt = "Check BAMI." }, JobRunOutcomes.Quiet));
        var line = new JobWakeItem(source, showTimestamps: true,
            statusRow: new ChatRunRow(Guid.NewGuid(), "Pending, 1 of 2 approvals.", DateTimeOffset.Now, IsPending: false, RunCount: 3));

        Assert.True(line.IsStatusLine);
        Assert.False(line.IsChecking);
        Assert.Equal("BAMI", line.JobName);
        Assert.Equal("Pending, 1 of 2 approvals.", line.BodyText);
        Assert.StartsWith("Checked", line.ReasonText);
        Assert.Contains("3", line.DurationText);
    }

    [Fact]
    public void StatusLineShowsCheckingWhileItsRunIsUndecided()
    {
        var source = new ChatMessageViewModel(Wake(new BackgroundJob { Name = "BAMI", Prompt = "Check BAMI." }, JobRunOutcomes.Pending));
        var checking = new JobWakeItem(source, showTimestamps: true,
            statusRow: new ChatRunRow(Guid.NewGuid(), null, DateTimeOffset.Now, IsPending: true, RunCount: 1));
        var quiet = new JobWakeItem(source, showTimestamps: true,
            statusRow: new ChatRunRow(Guid.NewGuid(), null, DateTimeOffset.Now, IsPending: false, RunCount: 1));

        Assert.True(checking.IsChecking);
        Assert.Equal(Loc.JobWake_StatusLineChecking, checking.ReasonText);
        Assert.Equal("", checking.BodyText);
        Assert.Equal("No change since the last update.", quiet.BodyText);
        Assert.Equal("", quiet.DurationText);
    }

    [Fact]
    public void RemoteTranscriptHidesQuietRunsAndCarriesTheStatusLine()
    {
        var job = new BackgroundJob { Name = "BAMI", Prompt = "Check BAMI." };
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Watch BAMI.", Timestamp = At },
            new() { Role = "assistant", Content = "Watching.", Timestamp = At },
        };
        messages.AddRange(QuietRun(job, "Pending, 0 of 2.", At));
        messages.AddRange(QuietRun(job, "Pending, 1 of 2.", At.AddHours(4)));

        var transcript = RemoteProjector.BuildTranscript(
            new Chat(),
            new TranscriptMessageWindow(messages, 0, messages.Count, messages.Count),
            new RemoteChatStatus(),
            showReasoning: true,
            showToolCalls: true,
            revision: 1,
            jobRunRows: ChatRunVisibility.Rows(ChatRunVisibility.Entries(messages)));

        var items = transcript.Turns.SelectMany(turn => turn.Items).ToList();
        Assert.DoesNotContain(items, item => item.Text?.Contains("Pending, 0 of 2.") == true);
        var row = Assert.Single(items, item => item.JobRunStatus is not null);
        Assert.Equal("Pending, 1 of 2.", row.JobRunStatus);
        Assert.Null(row.JobRunChecking);
        Assert.Equal(2, row.JobRunCount);
        Assert.Equal(At.AddHours(4), row.Timestamp);
        Assert.Equal(2, transcript.Turns.Count);
        // It says there what it says on the PC.
        var phone = (IJobWake)Lumi.Mobile.ViewModels.TranscriptItemFactory.Create(row);
        var desktop = (IJobWake)Assert.Single(Rebuild(messages).SelectMany(turn => turn.Items).OfType<JobWakeItem>());
        Assert.Equal(
            (desktop.JobName, desktop.ReasonText, desktop.BodyText, desktop.DurationText, desktop.IsStatusLine, desktop.HasTimestamp),
            (phone.JobName, phone.ReasonText, phone.BodyText, phone.DurationText, phone.IsStatusLine, phone.HasTimestamp));
    }

    [Fact]
    public async Task OpenChatShowsItsRunAsCheckingInsteadOfTyping()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var job = new BackgroundJob { Name = "BAMI", Prompt = "Check BAMI.", NoChangeBehavior = BackgroundJobNoChangeBehaviors.StatusLine };
            var chat = new Chat { Title = "BAMI" };
            chat.Messages.Add(new ChatMessage { Role = "user", Content = "Watch BAMI.", Timestamp = At });
            chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Watching.", Timestamp = At });
            chat.Messages.AddRange(QuietRun(job, "Pending, 0 of 2.", At));
            var dataStore = new DataStore(new AppData { Chats = [chat], BackgroundJobs = [job], Settings = new UserSettings { AutoSaveChats = false } });
            using var vm = new ChatViewModel(dataStore, TestCopilot.Shared);
            await vm.LoadChatAsync(chat);
            Dispatcher.UIThread.RunJobs();

            // As the send does it: the run begins, then its wake is added and the chat turns busy.
            var wake = new ChatMessage
            {
                Role = "user",
                Author = $"Lumi Job - {job.Name}",
                Content = ChatViewModel.BuildBackgroundJobPrompt(job, BackgroundJobService.ScheduledRunContextPrefix + "now."),
                Timestamp = At.AddHours(1),
            };
            Invoke(vm, "BeginJobRun", chat, job, wake);
            chat.Messages.Add(wake);
            vm.Messages.Add(new ChatMessageViewModel(wake));
            vm.IsBusy = true;
            Dispatcher.UIThread.RunJobs();

            var items = vm.TranscriptTurns.SelectMany(turn => turn.Items).ToList();
            Assert.DoesNotContain(items, item => item is TypingIndicatorItem);
            var row = Assert.Single(items.OfType<JobWakeItem>());
            Assert.True(row.IsStatusLine);
            Assert.True(row.IsChecking);
            // A phone shows it the same way: busy, but not typing.
            Assert.True(RemoteProjector.BuildStatus(dataStore, vm, chat).IsQuietJobRun);
            // Idle, the run says nothing, so a message the user sends next shows Lumi typing its reply.
            vm.IsBusy = false;
            Assert.False(RemoteProjector.BuildStatus(dataStore, vm, chat).IsQuietJobRun);
            vm.IsBusy = true;

            // News shows the run as a reply, with Lumi typing it.
            Assert.Null(vm.RecordJobRunOutcome(chat.Id, notify: true, "Approved."));
            Dispatcher.UIThread.RunJobs();
            Assert.False(RemoteProjector.BuildStatus(dataStore, vm, chat).IsQuietJobRun);
            items = vm.TranscriptTurns.SelectMany(turn => turn.Items).ToList();
            Assert.Contains(items, item => item is TypingIndicatorItem);
            Assert.False(items.OfType<JobWakeItem>().Last().IsStatusLine);
            vm.IsBusy = false;
        }, CancellationToken.None);
    }

    [Fact]
    public void RunThatAlreadyNotifiedKeepsTheStatusItReportsLater()
    {
        var job = new BackgroundJob { Name = "BAMI", Prompt = "Check BAMI.", NoChangeBehavior = BackgroundJobNoChangeBehaviors.Silent };
        var chat = new Chat { Title = "BAMI" };
        using var vm = new ChatViewModel(new DataStore(new AppData { Chats = [chat], BackgroundJobs = [job] }), TestCopilot.Shared);
        var wake = new ChatMessage { Role = "user", Author = $"Lumi Job - {job.Name}", Content = "Check BAMI.", Timestamp = At };
        var run = Invoke(vm, "BeginJobRun", chat, job, wake);
        chat.Messages.Add(wake);

        // The run needed the user (an approval, say), then reported once it went through.
        Invoke(vm, "NotifyJobRun", chat, run, false);
        Assert.Null(vm.RecordJobRunOutcome(chat.Id, notify: true, "Approved."));

        Assert.Equal(JobRunOutcomes.Notified, wake.JobRun?.Outcome);
        Assert.Equal("Approved.", wake.JobRun?.Status);
        Assert.Equal("Approved.", job.LastReportedStatus);
    }

    [Theory]
    [InlineData(BackgroundJobNoChangeBehaviors.Silent)]
    [InlineData(BackgroundJobNoChangeBehaviors.StatusLine)]
    public void PhonePagesAreNotFilledByQuietRuns(string delivery)
    {
        var job = new BackgroundJob { Name = "BAMI", Prompt = "Check BAMI." };
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Watch BAMI.", Timestamp = At },
            new() { Role = "assistant", Content = "Watching.", Timestamp = At },
        };
        for (var check = 0; check < 30; check++)
            messages.AddRange(QuietRun(job, $"Pending, check {check}.", At.AddHours(check), delivery));
        var rows = ChatRunVisibility.Rows(ChatRunVisibility.Entries(messages));

        var compact = RemoteProjector.SelectCompactTranscriptWindow(messages, null, maxVisibleItems: 4, jobRunRows: rows);
        Assert.Equal(0, compact.StartMessageIndex);

        var companion = RemoteProjector.SelectCompanionTranscriptWindow(messages, null, maxRows: 4);
        Assert.Equal(0, companion.StartMessageIndex);
    }

    [Theory]
    [InlineData(BackgroundJobNoChangeBehaviors.Silent)]
    [InlineData(BackgroundJobNoChangeBehaviors.StatusLine)]
    public void PhonePageOpensOnTheExchangeBeforeALongQuietStreak(string delivery)
    {
        var job = new BackgroundJob { Name = "BAMI", Prompt = "Check BAMI." };
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Watch BAMI.", Timestamp = At },
            new() { Role = "assistant", Content = "Watching.", Timestamp = At },
        };
        for (var check = 0; check < 350; check++)
            messages.AddRange(QuietRun(job, $"Pending, check {check}.", At.AddHours(check), delivery));
        var rows = ChatRunVisibility.Rows(ChatRunVisibility.Entries(messages));
        // A status line shows the latest check as its job's row; silent checks show nothing.
        var shownChecks = delivery == BackgroundJobNoChangeBehaviors.StatusLine ? 1 : 0;

        var compact = RemoteProjector.SelectCompactTranscriptWindow(messages, null, maxVisibleItems: 4, jobRunRows: rows);
        Assert.Equal(0, compact.StartMessageIndex);
        Assert.Contains(compact.Messages, message => message.Content == "Watching.");
        Assert.Equal(350 - shownChecks, compact.HiddenExchanges.Count);
        Assert.Equal(2 + 3 * shownChecks, compact.Messages.Count);

        // My Lumi shows no job runs at all.
        var companion = RemoteProjector.SelectCompanionTranscriptWindow(messages, null, maxRows: 4);
        Assert.Equal(0, companion.StartMessageIndex);
        Assert.Equal(["Watch BAMI.", "Watching."], companion.Messages.Select(message => message.Content));
        Assert.Equal(350, companion.HiddenExchanges.Count);
    }

    [Fact]
    public void AHiddenJobAfterAnErrorRetiresItsRetry()
    {
        var job = new BackgroundJob { Name = "Watch", Prompt = "Check progress." };
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "First question" },
            new() { Role = "error", Content = "Interrupted", FailureDisposition = SessionFailureDisposition.RetrySameSession }
        };
        messages.AddRange(QuietRun(job, "Pending", At, BackgroundJobNoChangeBehaviors.Silent));
        var rows = ChatRunVisibility.Rows(ChatRunVisibility.Entries(messages));
        var window = RemoteProjector.SelectCompactTranscriptWindow(messages, null, 4, jobRunRows: rows);
        Assert.Equal("error", window.Messages[^1].Role);
        var transcript = RemoteProjector.BuildTranscript(new Chat(), window, new RemoteChatStatus(), true, true, 1,
            compact: true, jobRunRows: rows);
        Assert.False(Assert.Single(transcript.Turns.SelectMany(t => t.Items), i => i.Kind == RemoteProtocol.ItemKinds.Error).CanRetry);
    }

    [Fact]
    public void PhonePageStillShowsAnOversizedAnswerBeforeSilentRuns()
    {
        var job = new BackgroundJob { Name = "BAMI", Prompt = "Check BAMI." };
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Watch BAMI.", Timestamp = At },
            new() { Role = "assistant", Content = new string('x', 500), Timestamp = At },
        };
        for (var check = 0; check < 3; check++)
            messages.AddRange(QuietRun(job, $"Pending, check {check}.", At.AddHours(check), BackgroundJobNoChangeBehaviors.Silent));
        var rows = ChatRunVisibility.Rows(ChatRunVisibility.Entries(messages));

        // The answer alone is over the page's budget, but it is the newest thing that shows.
        var compact = RemoteProjector.SelectCompactTranscriptWindow(messages, null, maxVisibleItems: 4, textBudgetCharacters: 100, jobRunRows: rows);
        Assert.Equal(0, compact.StartMessageIndex);
        Assert.Equal(["Watch BAMI.", new string('x', 500)], compact.Messages.Select(message => message.Content));
    }
    private static ChatMessage Wake(
        BackgroundJob job,
        string outcome,
        string? status = null,
        DateTimeOffset? checkedAt = null,
        string delivery = BackgroundJobNoChangeBehaviors.StatusLine) => new()
    {
        Role = "user",
        Author = $"Lumi Job - {job.Name}",
        Content = ChatViewModel.BuildBackgroundJobPrompt(job, BackgroundJobService.ScheduledRunContextPrefix + "now."),
        Timestamp = At,
        JobRun = new JobRunRecord
        {
            JobId = job.Id,
            Delivery = delivery,
            Outcome = outcome,
            Status = status,
            CheckedAt = outcome == JobRunOutcomes.Pending ? null : checkedAt ?? At,
        },
    };

    // A run that found nothing new, as its decision leaves it: the wake marked quiet, then its work.
    private static List<ChatMessage> QuietRun(
        BackgroundJob job,
        string status,
        DateTimeOffset? checkedAt = null,
        string delivery = BackgroundJobNoChangeBehaviors.StatusLine) =>
    [
        Wake(job, JobRunOutcomes.Quiet, status, checkedAt, delivery),
        new ChatMessage
        {
            Role = "tool", ToolName = "manage_jobs", ToolStatus = "Completed", Timestamp = At,
            Content = $"{{\"action\":\"report_outcome\",\"notify\":false,\"status\":\"{status}\"}}",
        },
        new ChatMessage { Role = "assistant", Content = status, Timestamp = At },
    ];

    private static List<TranscriptTurn> Rebuild(List<ChatMessage> messages)
        => CreateBuilder(messages).Rebuild(messages.Select(message => new ChatMessageViewModel(message))).ToList();

    private static TranscriptBuilder CreateBuilder(List<ChatMessage> messages)
        => new(new DataStore(new AppData()), _ => { }, (_, _) => { }, _ => { }, (_, _) => Task.CompletedTask, () => null)
        {
            JobRunRows = () => ChatRunVisibility.Rows(ChatRunVisibility.Entries(messages)),
        };

    private static object? Invoke(ChatViewModel vm, string method, params object?[] args)
        => typeof(ChatViewModel).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, args);
}