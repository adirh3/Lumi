using System.Globalization;

namespace Lumi.UI;

/// <summary>How a chat's header and its cards put what they know.</summary>
public static class HeaderWords
{
    /// <summary>"Started today 10:58 · 12 messages · 3 files".</summary>
    public static string Details(DateTimeOffset startedAt, int messages, int files, DateTimeOffset now)
    {
        var parts = new List<string>(3) { Started(startedAt, now) };
        if (messages > 0)
            parts.Add(messages == 1 ? UIText.Lookup("ChatHeader_OneMessage") : UIText.Format("ChatHeader_Messages", messages));
        if (files > 0)
            parts.Add(files == 1 ? UIText.Lookup("ChatHeader_OneFile") : UIText.Format("ChatHeader_Files", files));
        return string.Join(" · ", parts);
    }

    /// <summary>"Started today 10:58", "Started yesterday 18:20", then just the day.</summary>
    public static string Started(DateTimeOffset startedAt, DateTimeOffset now)
    {
        var local = startedAt.ToLocalTime();
        var today = now.ToLocalTime().Date;
        var time = local.ToString("HH:mm", CultureInfo.CurrentCulture);
        return local.Date == today ? UIText.Format("ChatHeader_StartedToday", time)
            : local.Date == today.AddDays(-1) ? UIText.Format("ChatHeader_StartedYesterday", time)
            : UIText.Format("ChatHeader_StartedOn",
                local.ToString(local.Year == today.Year ? "MMM d" : "MMM d, yyyy", CultureInfo.CurrentCulture));
    }

    /// <summary>"2 agents working".</summary>
    public static string Agents(int count) =>
        count == 1 ? UIText.Lookup("ChatHeader_AgentWorking") : UIText.Format("ChatHeader_AgentsWorking", count);

    /// <summary>"2 running" once Lumi is ready, "Background" until the session lists what runs, else the agents at work.</summary>
    public static string Running(bool isReady, int tasks, int agents) =>
        !isReady ? Agents(agents)
        : tasks > 0 ? UIText.Format("ChatHeader_Running", tasks)
        : UIText.Lookup("Chat_BackgroundActivityLabel");

    /// <summary>"Running in background · 1m 04s", since the first of what runs started.</summary>
    public static string RunningSince(DateTimeOffset? start, DateTimeOffset now) => start is { } since
        ? UIText.Format("Status_BackgroundRunning", Elapsed(now - since))
        : UIText.Lookup("Chat_BackgroundActivity");

    /// <summary>"8s", "1m 04s", "1h 12m".</summary>
    public static string Elapsed(TimeSpan elapsed)
    {
        var seconds = (long)Math.Max(0, Math.Floor(elapsed.TotalSeconds));
        return seconds < 60 ? UIText.Format("Chat_DurationSeconds", seconds)
            : seconds < 3600 ? UIText.Format("Chat_ElapsedMinutesSeconds", seconds / 60, seconds % 60)
            : UIText.Format("Chat_ElapsedHoursMinutes", seconds / 3600, seconds / 60 % 60);
    }

    /// <summary>"Local" or "Worktree": where the chat's files are.</summary>
    public static string Checkout(bool isWorktree) => UIText.Lookup(isWorktree ? "Git_Worktree" : "Git_Local");

    /// <summary>"No changes", "3 changes".</summary>
    public static string Changes(int files) =>
        files == 0 ? UIText.Lookup("Git_NoChanges") : files == 1 ? UIText.Lookup("Git_OneChange") : UIText.Format("Git_NChanges", files);

    /// <summary>"3 files changed".</summary>
    public static string FilesChanged(int files) =>
        files == 1 ? UIText.Lookup("Git_OneFileChanged") : UIText.Format("Git_NFilesChanged", files);
}