using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Unicode;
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

    [Fact]
    public void DecodeScriptOutput_ReadsUtf8LinesAndLeavesOtherLinesToTheStreamEncoding()
    {
        var windows1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        byte[] output =
        [
            .. Encoding.UTF8.GetBytes("terminée ✅ שלום\r\n"),
            .. windows1252.GetBytes("café\r\n"),
            .. Encoding.UTF8.GetBytes("done")
        ];

        Assert.Equal("terminée ✅ שלום\r\ncafé\r\ndone", BackgroundJobService.DecodeScriptOutput(output, windows1252));
    }

    [Theory]
    [InlineData(932, "テスト結果: 成功しました")]
    [InlineData(936, "测试结果：成功")]
    [InlineData(949, "테스트 결과: 성공")]
    [InlineData(437, "café crème")]
    public void DecodeScriptOutput_KeepsLegacyOutputAsTheStreamEncodingReadsIt(int codePage, string line)
    {
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(codePage)!;
        var text = $"{line}\r\n{line}";
        var bytes = encoding.GetBytes(text);

        Assert.False(Utf8.IsValid(bytes));
        Assert.Equal(text, BackgroundJobService.DecodeScriptOutput(bytes, encoding));
    }

    [Theory]
    [InlineData(936, "状态: OK")]
    [InlineData(936, "3 小时前")]
    [InlineData(949, "API 키")]
    public void DecodeScriptOutput_ReadsCjkConsoleLinesThatAreAlsoValidUtf8AsTheStreamEncoding(int codePage, string line)
    {
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(codePage)!;
        byte[] output =
        [
            .. encoding.GetBytes($"{line}\r\n"),
            .. Encoding.UTF8.GetBytes("测试 ✅ 완료\r\n"),
            .. encoding.GetBytes(line)
        ];

        // The whole output is valid UTF-8, yet only its middle line was written in UTF-8.
        Assert.True(Utf8.IsValid(output));
        Assert.Equal(line, BackgroundJobService.DecodeScriptOutput(encoding.GetBytes(line), encoding));
        Assert.Equal($"{line}\r\n测试 ✅ 완료\r\n{line}", BackgroundJobService.DecodeScriptOutput(output, encoding));
    }

    [Fact]
    public void DecodeScriptOutput_FollowsAByteOrderMark()
    {
        var windows1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        byte[] utf8 = [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes("café")];
        byte[] utf16 = [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes("café ✅")];

        Assert.Equal("café", BackgroundJobService.DecodeScriptOutput(utf8, windows1252));
        Assert.Equal("café", BackgroundJobService.DecodeScriptOutput(utf8, CodePagesEncodingProvider.Instance.GetEncoding(936)!));
        Assert.Equal("café ✅", BackgroundJobService.DecodeScriptOutput(utf16, windows1252));
    }

    [Fact]
    public void DecodeScriptOutput_LeavesLinesThatArentUtf8AfterAUtf8ByteOrderMarkToTheStreamEncoding()
    {
        // The byte order mark comes from the script; a command it runs may still write a code page.
        var windows1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        byte[] output = [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes("café ✅\r\n"), .. windows1252.GetBytes("crème")];

        Assert.Equal("café ✅\r\ncrème", BackgroundJobService.DecodeScriptOutput(output, windows1252));
    }

    [SkippableFact]
    public async Task NodeScript_KeepsItsUtf8OutputAndReadsNativeCommandsAsBefore()
    {
        Skip.IfNot(OperatingSystem.IsWindows() && IsInstalled("node"), "Needs Node.js on Windows.");

        var (job, context) = await RunScriptJobAsync(BackgroundJobScriptLanguages.Node, """
            process.stdout.write("terminée ✅ שלום\n");
            process.stderr.write("erreur ⚠️ שגיאה\n");
            const { spawnSync } = require("child_process");
            spawnSync("cmd.exe", ["/d", "/c", "echo café"], { stdio: "inherit" });
            spawnSync("cmd.exe", ["/d", "/c", "echo crème 1>&2"], { stdio: "inherit" });
            """);

        Assert.Equal(0, job.LastScriptExitCode);
        Assert.Contains("terminée ✅ שלום", context);
        Assert.Contains("erreur ⚠️ שגיאה", context);
        // Console commands write the console's code page, which Lumi reads as it did before.
        Assert.Contains((await RunNativeCommandAsync("echo café")).Stdout, context);
        Assert.Contains((await RunNativeCommandAsync("echo crème 1>&2")).Stderr, context);
    }

    [SkippableFact]
    public async Task WindowsPowerShellScript_SwitchedToUtf8_KeepsItsOutputAndItsNativeCommands()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows PowerShell runs only on Windows.");

        // The console commands a script starts inherit the code page it chooses. Their words are
        // built when the script runs, since Windows PowerShell quotes a script's line when it
        // reports what a console command wrote to stderr.
        var (job, context) = await RunScriptJobAsync(BackgroundJobScriptLanguages.PowerShell, """
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            Write-Output "terminée ✅ שלום"
            [Console]::Error.WriteLine("erreur ⚠️ שגיאה")
            cmd.exe /d /c "echo caf$([char]0xE9)"
            cmd.exe /d /c "echo cr$([char]0xE8)me 1>&2"
            """);

        Assert.Equal(0, job.LastScriptExitCode);
        Assert.Contains("terminée ✅ שלום", context);
        Assert.Contains("erreur ⚠️ שגיאה", context);
        Assert.Contains("café", context);
        Assert.Contains("crème", context);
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

    private static async Task<(BackgroundJob Job, string Context)> RunScriptJobAsync(string language, string script)
    {
        var chat = new Chat { Title = "Synthetic watcher" };
        var job = new BackgroundJob
        {
            ChatId = chat.Id,
            Name = "Encoding watcher",
            TriggerType = BackgroundJobTriggerTypes.Script,
            ScriptLanguage = language,
            ScriptContent = script
        };
        var store = new DataStore(new AppData { Chats = [chat], BackgroundJobs = [job] });
        var context = "";
        using var service = new BackgroundJobService(store, new ChatEventHub(), (_, wake, _) =>
        {
            context = wake;
            return Task.CompletedTask;
        });
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.JobsChanged += () =>
        {
            if (job.LastRunAt is not null && !job.IsRunning)
                finished.TrySetResult();
        };

        await service.RunDueJobsNowAsync();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return (job, context);
    }

    // A console command on its own, read as Lumi read script output before it looked for UTF-8.
    private static async Task<(string Stdout, string Stderr)> RunNativeCommandAsync(string command)
    {
        var psi = new ProcessStartInfo("cmd.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("/d");
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add(command);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("cmd.exe did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return ((await stdout).Trim(), (await stderr).Trim());
    }

    private static bool IsInstalled(string command)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(command, "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (process is null)
                return false;
            if (!process.WaitForExit(TimeSpan.FromSeconds(10)))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }
}
