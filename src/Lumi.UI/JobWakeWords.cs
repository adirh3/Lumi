using System.Globalization;
using System.Text.RegularExpressions;

namespace Lumi.UI;

/// <summary>What woke a chat.</summary>
public enum JobWakeKind
{
    Other,
    Scheduled,
    RunManually,
    Script,
    ChatEvent,
}

/// <summary>The text that woke a chat and what each app read from it.</summary>
/// <param name="Text">All of it.</param>
/// <param name="Signal">The line that says what happened.</param>
/// <param name="ExitCode">How a wake script ended. Empty without one.</param>
/// <param name="Output">What the script printed, after the lines about its run.</param>
public sealed record JobWakeSignal(string Text, string Signal, string ExitCode, string Started, string Completed, string Output);

/// <summary>A job's status row: where things stand, when the job last checked and how many checks it stands for.</summary>
public sealed record JobWakeStatus(string? Status, bool IsChecking, DateTimeOffset At, int Checks);

/// <summary>
/// What the card of a job's wake says (<see cref="IJobWake"/>): why the job ran (its schedule, a wake script's result or
/// another chat's event) in words rather than the trigger text the model reads.
/// </summary>
public sealed partial class JobWakeWords
{
    /// <summary>How the PC words the wake of a job that ran on its schedule, and of a chat-event job run by hand.</summary>
    public const string ScheduledPrefix = "Scheduled background job run at ";
    public const string RunManuallyPrefix = "Chat-event background job was run manually at ";

    private static readonly string[] ScriptOutputHeaders = ["Runner:", "Exit code:", "Started:", "Completed:"];

    public JobWakeKind Kind { get; }
    public bool IsFailed { get; }

    /// <summary>Why the job ran, in a few words: "Scheduled run", "“Docs” finished".</summary>
    public string Reason { get; }

    /// <summary>What a wake script said when it woke the chat; empty for triggers that say nothing of their own.</summary>
    public string Body { get; } = "";

    /// <summary>How long a wake script ran, such as "ran 2m 14s"; for a status row, how many checks it stands for.</summary>
    public string Duration { get; } = "";

    /// <summary>When the script ran, such as "PowerShell · 09:12:03 – 09:14:17".</summary>
    public string Run { get; } = "";

    /// <summary>The script's output without the runner, exit code and times shown above it.</summary>
    public string Output { get; }

    /// <summary>The chat whose event woke this one, when a chat event did.</summary>
    public Guid? SourceChatId { get; }
    public string SourceChatTitle { get; } = "";

    public JobWakeWords(JobWakeSignal wake, JobWakeStatus? status = null)
    {
        Output = wake.Output.Trim();
        if (wake.ExitCode.Length > 0)
        {
            Kind = JobWakeKind.Script;
            IsFailed = wake.ExitCode != "0";
            Reason = IsFailed ? UIText.Format("JobWake_ScriptFailed", wake.ExitCode) : UIText.Lookup("JobWake_ScriptFinished");
            // A script that wrote nothing, or wrote JSON, is described by its output rather than quoted.
            Body = wake.Signal.StartsWith('{') || wake.Signal.StartsWith('[')
                   || wake.Signal.StartsWith("The script did not write output", StringComparison.Ordinal)
                ? ""
                : wake.Signal;
            var started = ParseRunTime(wake.Started);
            var completed = ParseRunTime(wake.Completed);
            if (started is { } from && completed is { } to && to >= from)
                Duration = UIText.Format("JobWake_RanFor", UIText.Duration(to - from));
            Output = WithoutScriptHeaders(wake.Output, out var runner);
            // A failed script is best told by its error, unless it wrote a message of its own.
            if (IsFailed
                && FirstLineAfter(Output, "stderr:") is { Length: > 0 } error
                && (Body.Length == 0 || Body == FirstLineAfter(Output, "stdout:")))
            {
                Body = error;
            }

            // Output written only to stdout needs no stream label.
            if (Output.StartsWith("stdout:\n", StringComparison.Ordinal) && !Output.Contains("\nstderr:", StringComparison.Ordinal))
                Output = Output["stdout:\n".Length..].Trim();

            Run = string.Join(" · ", new[]
            {
                runner,
                wake.Started.Length > 0 || wake.Completed.Length > 0
                    ? $"{FormatRunTime(started, wake.Started)} – {FormatRunTime(completed, wake.Completed)}".Trim(' ', '–')
                    : "",
            }.Where(static part => part.Length > 0));
        }
        else if (wake.Signal.StartsWith(ScheduledPrefix, StringComparison.Ordinal))
        {
            Kind = JobWakeKind.Scheduled;
            Reason = UIText.Lookup("JobWake_Scheduled");
        }
        else if (wake.Signal.StartsWith(RunManuallyPrefix, StringComparison.Ordinal))
        {
            Kind = JobWakeKind.RunManually;
            Reason = UIText.Lookup("JobWake_RunManually");
        }
        else if (ChatEvent().Match(wake.Text) is { Success: true } chatEvent)
        {
            Kind = JobWakeKind.ChatEvent;
            SourceChatTitle = chatEvent.Groups["title"].Value.Trim();
            if (Guid.TryParse(chatEvent.Groups["id"].Value, out var sourceChatId))
                SourceChatId = sourceChatId;
            Reason = UIText.Format(chatEvent.Groups["event"].Value switch
            {
                "idle" => "JobWake_EventIdle",
                "turn_start" => "JobWake_EventTurnStart",
                "turn_end" => "JobWake_EventTurnEnd",
                "error" => "JobWake_EventError",
                "aborted" => "JobWake_EventAborted",
                _ => "JobWake_EventOther",
            }, SourceChatTitle.Length > 0 ? SourceChatTitle : UIText.Lookup("Sidebar_NewChat"));
        }
        else
        {
            Reason = UIText.Lookup("Jobs_ChatWakeEyebrow");
            Body = wake.Signal;
        }

        if (status is null)
            return;

        IsFailed = false;
        Reason = status.IsChecking
            ? UIText.Lookup("JobWake_StatusLineChecking")
            : UIText.Format("JobWake_StatusLineChecked", FormatCheckedAt(status.At));
        Body = !string.IsNullOrWhiteSpace(status.Status) ? status.Status
            : status.IsChecking ? ""
            : UIText.Lookup("JobWake_StatusLineNoStatus");
        Duration = status.Checks > 1 ? UIText.Format("JobWake_StatusLineQuietRuns", status.Checks) : "";
    }

    [GeneratedRegex("^Chat event '(?<event>[^'\\r\\n]*)' occurred in source chat \"(?<title>[^\\r\\n]*)\" \\((?<id>[0-9a-fA-F-]{36})\\)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ChatEvent();

    private static string FormatCheckedAt(DateTimeOffset checkedAt)
    {
        var local = checkedAt.ToLocalTime();
        return local.ToString(local.Date == DateTimeOffset.Now.Date ? "t" : "g", CultureInfo.CurrentCulture);
    }

    private static DateTimeOffset? ParseRunTime(string text) =>
        DateTimeOffset.TryParseExact(text, "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value
            : null;

    private static string FormatRunTime(DateTimeOffset? time, string text) =>
        time?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? text;

    /// <summary>The output a wake script printed, without the runner, exit code and times its wake lists first.</summary>
    private static string WithoutScriptHeaders(string output, out string runner)
    {
        runner = "";
        output = output.Replace("\r\n", "\n");
        // A JSON wake without a message of its own carries its output twice; show it once.
        var repeat = output.IndexOf("\nFull script output:", StringComparison.OrdinalIgnoreCase);
        if (repeat >= 0)
            output = output[..repeat];

        var lines = output.Split('\n');
        var start = 0;
        while (start < lines.Length)
        {
            var line = lines[start].Trim();
            var header = ScriptOutputHeaders.FirstOrDefault(prefix => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (header is null)
                break;
            if (header == "Runner:")
                runner = line[header.Length..].Trim();
            start++;
        }

        return string.Join('\n', lines[start..]).Trim();
    }

    /// <summary>The first line written under <paramref name="header"/> ("stdout:", "stderr:") in a script's output.</summary>
    private static string FirstLineAfter(string output, string header)
    {
        var lines = output.Split('\n');
        var at = Array.FindIndex(lines, line => line.Trim() == header);
        return at < 0
            ? ""
            : lines.Skip(at + 1).Select(static line => line.Trim()).FirstOrDefault(static line => line.Length > 0) ?? "";
    }
}
