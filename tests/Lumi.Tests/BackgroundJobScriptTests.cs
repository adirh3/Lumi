using System.Reflection;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

public sealed class BackgroundJobScriptTests
{
    [Theory]
    [InlineData("""{"event":"ci-failed"}""", null, true, """{"event":"ci-failed"}""")]
    [InlineData("""{"invoke":"false","event":"ci-failed"}""", null, true, """{"invoke":"false","event":"ci-failed"}""")]
    [InlineData("""{"invoke":true,"message":"CI failed"}""", "poll warning", true, "CI failed")]
    [InlineData("""{"invoke":false,"reason":"Nothing changed"}""", "poll warning", false, "Nothing changed")]
    [InlineData("""{"invoke":false,"reason":"Nothing changed"}""", "LUMI_INVOKE: Poll failed", true, "Poll failed")]
    [InlineData("""{"invoke":true,"message":"CI failed"}""", "LUMI_SKIP: Already handled", false, "Already handled")]
    public async Task ScriptOutput_ResolvesWhetherToWakeTheLinkedChat(
        string stdout, string? stderr, bool shouldWake, string detail)
    {
        var chat = new Chat { Title = "Synthetic PR watcher" };
        var job = new BackgroundJob
        {
            ChatId = chat.Id,
            Name = "PR watcher",
            TriggerType = BackgroundJobTriggerTypes.Script,
            ScriptLanguage = BackgroundJobScriptLanguages.DefaultForCurrentOs(),
            ScriptContent = OperatingSystem.IsWindows()
                ? $"[Console]::WriteLine('{stdout}')\n" +
                  (stderr is null ? "" : $"[Console]::Error.WriteLine('{stderr}')")
                : $"printf '%s\\n' '{stdout}'\n" +
                  (stderr is null ? "" : $"printf '%s\\n' '{stderr}' >&2")
        };
        var store = new DataStore(new AppData { Chats = [chat], BackgroundJobs = [job] });
        var wakes = new List<(Guid ChatId, string Context)>();
        using var service = new BackgroundJobService(store, new ChatEventHub(), (target, context, _) =>
        {
            wakes.Add((target.ChatId, context));
            return Task.CompletedTask;
        });
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.JobsChanged += () =>
        {
            if (job.LastRunAt is not null && !job.IsRunning)
                finished.TrySetResult();
        };

        await service.RunDueJobsNowAsync();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(job.IsEnabled);
        Assert.Equal(0, job.LastScriptExitCode);
        if (shouldWake)
        {
            Assert.Equal(BackgroundJobRunStatuses.Completed, job.LastRunStatus);
            var wake = Assert.Single(wakes);
            Assert.Equal(chat.Id, wake.ChatId);
            Assert.Contains(detail, wake.Context.Split(Environment.NewLine));
            if (stderr is not null)
                Assert.Contains(stderr, wake.Context);
        }
        else
        {
            Assert.Equal(BackgroundJobRunStatuses.Skipped, job.LastRunStatus);
            Assert.Contains(detail, job.LastRunSummary);
            Assert.Empty(wakes);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScriptWake_FollowsTheCurrentChatWhileRunningOrWaiting(bool retargetWhileWaiting)
    {
        var original = new Chat { Title = "Original" };
        var destination = new Chat { Title = "Destination" };
        var job = new BackgroundJob
        {
            ChatId = original.Id,
            Name = "Retargeted watcher",
            TriggerType = BackgroundJobTriggerTypes.Script,
            ScriptLanguage = BackgroundJobScriptLanguages.Command,
            ScriptContent = "echo LUMI_INVOKE: ready"
        };
        var store = new DataStore(new AppData { Chats = [original, destination], BackgroundJobs = [job] });
        var checkedChats = new List<Guid>();
        var checkingOriginal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid? wokenChat = null;
        using var service = new BackgroundJobService(store, new ChatEventHub(), (target, _, _) =>
        {
            wokenChat = target.ChatId;
            return Task.CompletedTask;
        }, isChatBusyOverride: chatId =>
        {
            checkedChats.Add(chatId);
            if (retargetWhileWaiting && chatId == original.Id)
            {
                checkingOriginal.TrySetResult();
                return true;
            }
            return false;
        });
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.JobsChanged += () =>
        {
            lock (job.SyncRoot)
            {
                if (!retargetWhileWaiting && job.IsRunning && job.LastRunStatus == BackgroundJobRunStatuses.Watching)
                    Retarget();
                if (!job.IsRunning && job.LastRunAt is not null)
                    finished.TrySetResult();
            }
        };

        await service.RunDueJobsNowAsync();
        if (retargetWhileWaiting)
        {
            await checkingOriginal.Task.WaitAsync(TimeSpan.FromSeconds(10));
            lock (job.SyncRoot)
                Retarget();
        }
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(BackgroundJobRunStatuses.Completed, job.LastRunStatus);
        if (retargetWhileWaiting)
            Assert.Equal(original.Id, checkedChats[0]);
        Assert.Equal(destination.Id, checkedChats[^1]);
        Assert.Equal(destination.Id, wokenChat);

        void Retarget()
        {
            job.ChatId = destination.Id;
            job.MarkConfigurationChanged();
        }
    }

    [Fact]
    public async Task RunScriptTriggerAsync_ProgressSaveFailure_TerminatesProcess()
    {
        var store = new DataStore(new AppData());
        using var chatViewModel = new ChatViewModel(store, TestCopilot.Shared);
        using var service = new BackgroundJobService(store, chatViewModel);
        service.JobsChanged += static () => throw new IOException("Simulated progress save failure.");

        var markerPath = Path.Combine(Path.GetTempPath(), $"lumi-job-orphan-{Guid.NewGuid():N}.txt");
        var job = new BackgroundJob
        {
            Name = "Save failure test",
            TriggerType = BackgroundJobTriggerTypes.Script,
            ScriptLanguage = BackgroundJobScriptLanguages.Command,
            ScriptContent = CreateDelayedMarkerScript(markerPath)
        };

        try
        {
            await Assert.ThrowsAsync<IOException>(() => InvokeRunScriptTriggerAsync(service, job));
            await Task.Delay(TimeSpan.FromSeconds(3));

            Assert.False(File.Exists(markerPath));
        }
        finally
        {
            File.Delete(markerPath);
        }
    }

    private static async Task InvokeRunScriptTriggerAsync(
        BackgroundJobService service,
        BackgroundJob job)
    {
        var method = typeof(BackgroundJobService).GetMethod(
            "RunScriptTriggerAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RunScriptTriggerAsync was not found.");

        var task = (Task)(method.Invoke(service, [job, DateTimeOffset.Now, CancellationToken.None])
            ?? throw new InvalidOperationException("RunScriptTriggerAsync returned null."));

        await task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static string CreateDelayedMarkerScript(string markerPath)
    {
        if (OperatingSystem.IsWindows())
            return $"@echo off\r\nping 127.0.0.1 -n 3 >nul\r\necho completed>\"{markerPath}\"";

        var escapedPath = markerPath.Replace("'", "'\"'\"'", StringComparison.Ordinal);
        return $"sleep 2\nprintf completed > '{escapedPath}'";
    }
}
