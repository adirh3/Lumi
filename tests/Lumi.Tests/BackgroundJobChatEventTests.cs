using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
#if DEBUG
using System.Reflection;
#endif
using System.Text.Json;
using Xunit;

namespace Lumi.Tests;

public sealed class BackgroundJobChatEventTests
{
    [Fact]
    public async Task DispatchChatEventAsync_LeavesMyLumiAsleepWhileItIsTurnedOff()
    {
        var worker = new Chat { Title = "Worker" };
        var companion = new Chat { Title = "Pixel", IsCompanion = true };
        var job = CreateChatEventJob(worker.Id, companion.Id);
        var data = new AppData
        {
            Settings = new UserSettings { MyLumi = new MyLumiSettings { Enabled = false, ChatId = companion.Id } },
            Chats = [worker, companion],
            BackgroundJobs = [job]
        };
        var invocations = 0;
        using var service = new BackgroundJobService(
            new DataStore(data),
            new ChatEventHub(),
            (_, _, _) =>
            {
                invocations++;
                return Task.CompletedTask;
            });
        ChatLifecycleEvent Idle() => new(worker.Id, worker.Title, ChatLifecycleEventTypes.Idle, DateTimeOffset.Now);

        // A follow-up set before (or while) My Lumi was turned off doesn't wake it...
        await service.DispatchChatEventAsync(Idle());
        Assert.Equal(0, invocations);
        Assert.True(job.IsEnabled);

        // ...and wakes it once it is back.
        data.Settings.MyLumi.Enabled = true;
        await service.DispatchChatEventAsync(Idle());
        Assert.Equal(1, invocations);
    }
    [Fact]
    [Trait("Category", "CoreQA")]
    public async Task DispatchChatEventAsync_MatchingEventWakesTargetChatWithoutScheduling()
    {
        var sourceChat = new Chat { Title = "Worker" };
        var targetChat = new Chat { Title = "Lead" };
        var job = CreateChatEventJob(sourceChat.Id, targetChat.Id);
        var data = new AppData
        {
            Chats = [sourceChat, targetChat],
            BackgroundJobs = [job]
        };
        var contexts = new List<string>();
        using var service = new BackgroundJobService(
            new DataStore(data),
            new ChatEventHub(),
            (_, context, _) =>
            {
                contexts.Add(context);
                return Task.CompletedTask;
            });

        await service.DispatchChatEventAsync(new ChatLifecycleEvent(
            sourceChat.Id,
            sourceChat.Title,
            ChatLifecycleEventTypes.Idle,
            new DateTimeOffset(2026, 8, 22, 15, 0, 0, TimeSpan.FromHours(3))));

        Assert.Single(contexts);
        Assert.Contains("event 'idle'", contexts[0]);
        Assert.Contains(sourceChat.Id.ToString(), contexts[0]);
        Assert.Contains("no timer or polling", contexts[0]);
        Assert.Equal(1, job.RunCount);
        Assert.Equal(BackgroundJobRunStatuses.Completed, job.LastRunStatus);
        Assert.True(job.IsEnabled);
        Assert.Null(job.NextRunAt);
    }

    [Fact]
    [Trait("Category", "CoreQA")]
    public async Task DispatchChatEventAsync_NonMatchingEventDoesNothing()
    {
        var sourceChat = new Chat { Title = "Worker" };
        var otherChat = new Chat { Title = "Other worker" };
        var targetChat = new Chat { Title = "Lead" };
        var job = CreateChatEventJob(sourceChat.Id, targetChat.Id);
        var data = new AppData
        {
            Chats = [sourceChat, otherChat, targetChat],
            BackgroundJobs = [job]
        };
        var invocationCount = 0;
        using var service = new BackgroundJobService(
            new DataStore(data),
            new ChatEventHub(),
            (_, _, _) =>
            {
                invocationCount++;
                return Task.CompletedTask;
            });

        await service.DispatchChatEventAsync(new ChatLifecycleEvent(
            sourceChat.Id,
            sourceChat.Title,
            ChatLifecycleEventTypes.TurnStart,
            DateTimeOffset.Now));
        await service.DispatchChatEventAsync(new ChatLifecycleEvent(
            otherChat.Id,
            otherChat.Title,
            ChatLifecycleEventTypes.Idle,
            DateTimeOffset.Now));

        Assert.Equal(0, invocationCount);
        Assert.Equal(0, job.RunCount);
        Assert.Equal(BackgroundJobRunStatuses.Idle, job.LastRunStatus);
    }

    [Fact]
    [Trait("Category", "CoreQA")]
    public async Task DispatchChatEventAsync_TemporarySubscriptionPausesAfterFirstMatch()
    {
        var sourceChat = new Chat { Title = "Worker" };
        var targetChat = new Chat { Title = "Lead" };
        var job = CreateChatEventJob(sourceChat.Id, targetChat.Id);
        job.IsTemporary = true;
        var data = new AppData
        {
            Chats = [sourceChat, targetChat],
            BackgroundJobs = [job]
        };
        var invocationCount = 0;
        using var service = new BackgroundJobService(
            new DataStore(data),
            new ChatEventHub(),
            (_, _, _) =>
            {
                invocationCount++;
                return Task.CompletedTask;
            });

        var chatEvent = new ChatLifecycleEvent(
            sourceChat.Id,
            sourceChat.Title,
            ChatLifecycleEventTypes.Idle,
            DateTimeOffset.Now);
        await service.DispatchChatEventAsync(chatEvent);
        await service.DispatchChatEventAsync(chatEvent);

        Assert.Equal(1, invocationCount);
        Assert.Equal(1, job.RunCount);
        Assert.False(job.IsEnabled);
        Assert.Contains("Temporary job paused", job.LastRunSummary);
    }

    [Fact]
    public async Task CompletionWatch_WakesForBlockingQuestionThenRunsOriginalInstructionsOnIdle()
    {
        var worker = new Chat { Title = "Worker" };
        var lead = new Chat { Title = "Lead" };
        var watch = CreateChatEventJob(worker.Id, lead.Id);
        watch.IsTemporary = true;
        var errors = CreateChatEventJob(worker.Id, lead.Id);
        errors.ChatEventTypes = [ChatLifecycleEventTypes.Error];
        var hub = new ChatEventHub();
        var calls = new List<(Guid JobId, string Prompt, string Context)>();
        using var service = new BackgroundJobService(
            new DataStore(new AppData { Chats = [worker, lead], BackgroundJobs = [watch, errors] }),
            hub, (job, context, _) =>
            {
                calls.Add((job.Id, job.Prompt, context));
                return Task.CompletedTask;
            });

        hub.PublishAttention(new(lead.Id, ChatAttentionKind.Question, "Other chat?", "other"));
        hub.PublishAttention(new(worker.Id, ChatAttentionKind.Approval, "Approve?", "approval"));
        hub.PublishAttention(new(worker.Id, ChatAttentionKind.Input, "Form", "form"));
        hub.PublishAttention(new(worker.Id, ChatAttentionKind.Reply, "Reply"));
        hub.PublishAttention(new(worker.Id, ChatAttentionKind.Question, "Which build?", "choice"));
        await WaitUntilAsync(() => watch.RunCount > 0 && !watch.IsRunning);

        var wake = Assert.Single(calls);
        Assert.Equal(watch.Id, wake.JobId);
        Assert.Contains("event 'question'", wake.Context);
        Assert.Contains(worker.Id.ToString(), wake.Context);
        Assert.Contains("Which build?", wake.Context);
        Assert.Contains("manage_chats", wake.Prompt);
        Assert.DoesNotContain(watch.Prompt, wake.Prompt);
        Assert.True(watch.IsEnabled);

        hub.ResolveAttention(worker.Id, "choice");
        await service.DispatchChatEventAsync(new(worker.Id, worker.Title, ChatLifecycleEventTypes.Idle, DateTimeOffset.Now));

        Assert.Equal(2, calls.Count);
        Assert.Equal("Review the worker result.", calls[1].Prompt);
        Assert.Contains("event 'idle'", calls[1].Context);
        Assert.False(watch.IsEnabled);
        Assert.Equal(0, errors.RunCount);
    }

    [Fact]
    public async Task CompletionWatch_SkipsQuestionAnsweredWhileTargetIsBusy()
    {
        var worker = new Chat { Title = "Worker" };
        var lead = new Chat { Title = "Lead" };
        var watch = CreateChatEventJob(worker.Id, lead.Id);
        watch.IsTemporary = true;
        var hub = new ChatEventHub();
        var contexts = new List<string>();
        var busy = true;
        using var service = new BackgroundJobService(
            new DataStore(new AppData { Chats = [worker, lead], BackgroundJobs = [watch] }),
            hub, (_, context, _) =>
            {
                contexts.Add(context);
                return Task.CompletedTask;
            }, _ => Volatile.Read(ref busy));

        hub.PublishAttention(new(worker.Id, ChatAttentionKind.Question, "Which build?", "choice"));
        await WaitUntilAsync(() => watch.LastRunStatus == BackgroundJobRunStatuses.Waiting);
        hub.ResolveAttention(worker.Id, "choice");
        Volatile.Write(ref busy, false);
        await service.DispatchChatEventAsync(new(worker.Id, worker.Title, ChatLifecycleEventTypes.Idle, DateTimeOffset.Now))
            .WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Contains("event 'idle'", Assert.Single(contexts));
        Assert.False(watch.IsEnabled);
    }

    [Fact]
    public void RemoveBackgroundJobsForChat_RemovesSourceSubscriptions()
    {
        var sourceChat = new Chat { Title = "Worker" };
        var targetChat = new Chat { Title = "Lead" };
        var job = CreateChatEventJob(sourceChat.Id, targetChat.Id);
        var data = new AppData
        {
            Chats = [sourceChat, targetChat],
            BackgroundJobs = [job]
        };
        var store = new DataStore(data);

        var removed = store.RemoveBackgroundJobsForChat(sourceChat.Id);

        Assert.Equal(1, removed);
        Assert.Empty(data.BackgroundJobs);
    }

    [Fact]
    public async Task DispatchChatEventAsync_QueuesDistinctMatchingEventsWhileRunning()
    {
        var sourceChat = new Chat { Title = "Worker" };
        var targetChat = new Chat { Title = "Lead" };
        var job = CreateChatEventJob(sourceChat.Id, targetChat.Id);
        job.ChatEventTypes =
            [ChatLifecycleEventTypes.TurnEnd, ChatLifecycleEventTypes.Idle, ChatLifecycleEventTypes.Error];
        var data = new AppData
        {
            Chats = [sourceChat, targetChat],
            BackgroundJobs = [job]
        };
        var firstInvocationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstInvocation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondInvocationCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdInvocationCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completionSaveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCompletionSave = new ManualResetEventSlim();
        var blockNextSave = 0;
        var contexts = new List<string>();
        using var service = new BackgroundJobService(
            new DataStore(data),
            new ChatEventHub(),
            async (_, context, _) =>
            {
                int invocationNumber;
                lock (contexts)
                {
                    contexts.Add(context);
                    invocationNumber = contexts.Count;
                }

                if (invocationNumber == 1)
                {
                    firstInvocationStarted.TrySetResult();
                    await releaseFirstInvocation.Task;
                }
                else if (invocationNumber == 2)
                {
                    secondInvocationCompleted.TrySetResult();
                }
                else
                {
                    thirdInvocationCompleted.TrySetResult();
                }
            });
        service.JobsChanged += () =>
        {
            if (Interlocked.CompareExchange(ref blockNextSave, 0, 1) != 1)
                return;

            completionSaveEntered.TrySetResult();
            releaseCompletionSave.Wait(TimeSpan.FromSeconds(2));
        };

        var firstDispatch = service.DispatchChatEventAsync(new ChatLifecycleEvent(
            sourceChat.Id,
            sourceChat.Title,
            ChatLifecycleEventTypes.TurnEnd,
            DateTimeOffset.Now));
        await firstInvocationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var secondDispatch = service.DispatchChatEventAsync(new ChatLifecycleEvent(
            sourceChat.Id,
            sourceChat.Title,
            ChatLifecycleEventTypes.Idle,
            DateTimeOffset.Now.AddMilliseconds(10)));
        Volatile.Write(ref blockNextSave, 1);
        releaseFirstInvocation.TrySetResult();
        await completionSaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var thirdDispatch = service.DispatchChatEventAsync(new ChatLifecycleEvent(
            sourceChat.Id,
            sourceChat.Title,
            ChatLifecycleEventTypes.Error,
            DateTimeOffset.Now.AddMilliseconds(20)));
        releaseCompletionSave.Set();

        await Task.WhenAll(firstDispatch, secondDispatch, thirdDispatch)
            .WaitAsync(TimeSpan.FromSeconds(4));
        await secondInvocationCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await thirdInvocationCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => job.RunCount == 3);

        Assert.Collection(
            contexts,
            context => Assert.Contains("turn_end", context),
            context => Assert.Contains("idle", context),
            context => Assert.Contains("error", context));
        Assert.Equal(3, job.RunCount);
    }

    [Fact]
    public async Task DispatchChatEventAsync_SourceDeletedWhileTargetBusy_DoesNotInvokeTarget()
    {
        var sourceChat = new Chat { Title = "Worker" };
        var targetChat = new Chat { Title = "Lead" };
        var job = CreateChatEventJob(sourceChat.Id, targetChat.Id);
        var data = new AppData
        {
            Chats = [sourceChat, targetChat],
            BackgroundJobs = [job]
        };
        var store = new DataStore(data);
        var targetBusy = true;
        var invocationCount = 0;
        using var service = new BackgroundJobService(
            store,
            new ChatEventHub(),
            (_, _, _) =>
            {
                invocationCount++;
                return Task.CompletedTask;
            },
            _ => targetBusy);

        var dispatch = service.DispatchChatEventAsync(new ChatLifecycleEvent(
            sourceChat.Id,
            sourceChat.Title,
            ChatLifecycleEventTypes.Idle,
            DateTimeOffset.Now));
        await WaitUntilAsync(() => job.LastRunStatus == BackgroundJobRunStatuses.Waiting);

        store.RemoveBackgroundJobsForChat(sourceChat.Id);
        targetBusy = false;
        await dispatch.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(0, invocationCount);
        Assert.Empty(data.BackgroundJobs);
        Assert.Equal(BackgroundJobRunStatuses.Skipped, job.LastRunStatus);
    }

    [Fact]
    public async Task DispatchChatEventAsync_PreservesFifoAcrossSubscriptionsWithSameTarget()
    {
        var firstSource = new Chat { Title = "First worker" };
        var secondSource = new Chat { Title = "Second worker" };
        var targetChat = new Chat { Title = "Lead" };
        var firstJob = CreateChatEventJob(firstSource.Id, targetChat.Id);
        firstJob.Name = "First subscription";
        firstJob.ChatEventTypes = [ChatLifecycleEventTypes.TurnEnd, ChatLifecycleEventTypes.Idle];
        var secondJob = CreateChatEventJob(secondSource.Id, targetChat.Id);
        secondJob.Name = "Second subscription";
        secondJob.ChatEventTypes = [ChatLifecycleEventTypes.Error];
        var data = new AppData
        {
            Chats = [firstSource, secondSource, targetChat],
            BackgroundJobs = [firstJob, secondJob]
        };
        var firstInvocationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstInvocation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contexts = new List<string>();
        using var service = new BackgroundJobService(
            new DataStore(data),
            new ChatEventHub(),
            async (_, context, _) =>
            {
                var isFirst = false;
                lock (contexts)
                {
                    contexts.Add(context);
                    isFirst = contexts.Count == 1;
                }

                if (isFirst)
                {
                    firstInvocationStarted.TrySetResult();
                    await releaseFirstInvocation.Task;
                }
            });

        var firstDispatch = service.DispatchChatEventAsync(new ChatLifecycleEvent(
            firstSource.Id,
            firstSource.Title,
            ChatLifecycleEventTypes.TurnEnd,
            DateTimeOffset.Now));
        await firstInvocationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var secondDispatch = service.DispatchChatEventAsync(new ChatLifecycleEvent(
            firstSource.Id,
            firstSource.Title,
            ChatLifecycleEventTypes.Idle,
            DateTimeOffset.Now.AddMilliseconds(10)));
        var thirdDispatch = service.DispatchChatEventAsync(new ChatLifecycleEvent(
            secondSource.Id,
            secondSource.Title,
            ChatLifecycleEventTypes.Error,
            DateTimeOffset.Now.AddMilliseconds(20)));
        releaseFirstInvocation.TrySetResult();

        await Task.WhenAll(firstDispatch, secondDispatch, thirdDispatch)
            .WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Collection(
            contexts,
            context =>
            {
                Assert.Contains("First worker", context);
                Assert.Contains("turn_end", context);
            },
            context =>
            {
                Assert.Contains("First worker", context);
                Assert.Contains("idle", context);
            },
            context =>
            {
                Assert.Contains("Second worker", context);
                Assert.Contains("error", context);
            });
    }

    [Fact]
    public async Task DispatchChatEventAsync_ReconfiguredWaitingDelivery_DoesNotRedirect()
    {
        var sourceChat = new Chat { Title = "Worker" };
        var originalTarget = new Chat { Title = "Original lead" };
        var replacementTarget = new Chat { Title = "Replacement lead" };
        var job = CreateChatEventJob(sourceChat.Id, originalTarget.Id);
        var data = new AppData
        {
            Chats = [sourceChat, originalTarget, replacementTarget],
            BackgroundJobs = [job]
        };
        var store = new DataStore(data);
        var manager = new LumiFeatureManager(store);
        var originalTargetBusy = true;
        var invocations = new List<BackgroundJob>();
        using var service = new BackgroundJobService(
            store,
            new ChatEventHub(),
            (invocationJob, _, _) =>
            {
                invocations.Add(invocationJob);
                return Task.CompletedTask;
            },
            chatId => chatId == originalTarget.Id && originalTargetBusy);

        var staleDispatch = service.DispatchChatEventAsync(new ChatLifecycleEvent(
            sourceChat.Id,
            sourceChat.Title,
            ChatLifecycleEventTypes.Idle,
            DateTimeOffset.Now));
        await WaitUntilAsync(() => job.LastRunStatus == BackgroundJobRunStatuses.Waiting);

        var update = manager.ManageJobs(
            "update",
            identifier: job.Name,
            prompt: "Use the replacement target.",
            chatIdentifier: replacementTarget.Id.ToString());
        Assert.True(update.DataChanged);
        originalTargetBusy = false;
        await staleDispatch.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Empty(invocations);
        Assert.Equal(replacementTarget.Id, job.ChatId);
        Assert.Equal("Use the replacement target.", job.Prompt);

        await service.DispatchChatEventAsync(new ChatLifecycleEvent(
            sourceChat.Id,
            sourceChat.Title,
            ChatLifecycleEventTypes.Idle,
            DateTimeOffset.Now.AddSeconds(1)));

        var invocation = Assert.Single(invocations);
        Assert.Equal(replacementTarget.Id, invocation.ChatId);
        Assert.Equal("Use the replacement target.", invocation.Prompt);
    }

    [Fact]
    public async Task DispatchChatEventAsync_PauseResumeInvalidatesWaitingDelivery()
    {
        var sourceChat = new Chat { Title = "Worker" };
        var targetChat = new Chat { Title = "Lead" };
        var job = CreateChatEventJob(sourceChat.Id, targetChat.Id);
        var data = new AppData
        {
            Chats = [sourceChat, targetChat],
            BackgroundJobs = [job]
        };
        var store = new DataStore(data);
        var manager = new LumiFeatureManager(store);
        var targetBusy = true;
        var invocationCount = 0;
        using var service = new BackgroundJobService(
            store,
            new ChatEventHub(),
            (_, _, _) =>
            {
                invocationCount++;
                return Task.CompletedTask;
            },
            _ => targetBusy);

        var staleDispatch = service.DispatchChatEventAsync(new ChatLifecycleEvent(
            sourceChat.Id,
            sourceChat.Title,
            ChatLifecycleEventTypes.Idle,
            DateTimeOffset.Now));
        await WaitUntilAsync(() => job.LastRunStatus == BackgroundJobRunStatuses.Waiting);

        Assert.True(manager.ManageJobs("pause", identifier: job.Name).DataChanged);
        Assert.True(manager.ManageJobs("resume", identifier: job.Name).DataChanged);
        targetBusy = false;
        await staleDispatch.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(0, invocationCount);

        await service.DispatchChatEventAsync(new ChatLifecycleEvent(
            sourceChat.Id,
            sourceChat.Title,
            ChatLifecycleEventTypes.Idle,
            DateTimeOffset.Now.AddSeconds(1)));
        Assert.Equal(1, invocationCount);
    }

    [Fact]
    public async Task SendBackgroundJobMessageAsync_InvalidatedDeliveryStopsBeforeTranscriptMutation()
    {
        var targetChat = new Chat { Title = "Lead" };
        var data = new AppData { Chats = [targetChat] };
        using var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
        var job = new BackgroundJob
        {
            ChatId = targetChat.Id,
            Name = "Invalidated",
            Prompt = "Do not send this."
        };

        await Assert.ThrowsAsync<BackgroundJobDeliveryInvalidatedException>(() =>
            viewModel.SendBackgroundJobMessageAsync(
                job,
                "stale",
                validateDelivery: static () => throw new BackgroundJobDeliveryInvalidatedException()));

        Assert.Empty(targetChat.Messages);
    }

#if DEBUG
    [Fact]
    public void DebugJobSummary_IncludesChatEventSourceAndFilters()
    {
        var sourceChatId = Guid.NewGuid();
        var job = CreateChatEventJob(sourceChatId, Guid.NewGuid());
        job.ChatEventTypes = [ChatLifecycleEventTypes.TurnEnd, ChatLifecycleEventTypes.Idle];
        var method = typeof(LumiDebugBridge).GetMethod(
            "JobSummary",
            BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("JobSummary was not found.");

        var summary = method.Invoke(null, [job])
            ?? throw new InvalidOperationException("JobSummary returned null.");
        var json = JsonSerializer.SerializeToElement(
            summary,
            summary.GetType(),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal(sourceChatId, json.GetProperty("sourceChatId").GetGuid());
        Assert.Equal("turn_end", json.GetProperty("chatEventTypes")[0].GetString());
        Assert.Equal("idle", json.GetProperty("chatEventTypes")[1].GetString());
    }
#endif

    private static BackgroundJob CreateChatEventJob(Guid sourceChatId, Guid targetChatId)
    {
        return new BackgroundJob
        {
            ChatId = targetChatId,
            SourceChatId = sourceChatId,
            Name = "Worker completion",
            Prompt = "Review the worker result.",
            TriggerType = BackgroundJobTriggerTypes.ChatEvent,
            ChatEventTypes = [ChatLifecycleEventTypes.Idle],
            IsEnabled = true
        };
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var timeoutAt = DateTimeOffset.UtcNow.AddSeconds(2);
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= timeoutAt)
                throw new TimeoutException("Condition was not met before timeout.");
            await Task.Delay(10);
        }
    }
}
