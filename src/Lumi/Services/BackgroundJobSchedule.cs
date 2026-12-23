using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Lumi.Localization;
using Lumi.Models;

namespace Lumi.Services;

public static class BackgroundJobSchedule
{
    internal const int BrowserMinimumIntervalMinutes = 3;
    internal const int BrowserMaximumJitterSeconds = 15;

    public static void Normalize(BackgroundJob job)
    {
        ArgumentNullException.ThrowIfNull(job);

        job.TriggerType = NormalizeTriggerType(job.TriggerType);
        job.ScheduleType = NormalizeScheduleType(job.ScheduleType);
        if (!ChatLifecycleEventTypes.TryNormalize(
                job.ChatEventTypes,
                out var normalizedChatEventTypes,
                out _,
                defaultToIdle: job.TriggerType == BackgroundJobTriggerTypes.ChatEvent))
        {
            normalizedChatEventTypes = job.TriggerType == BackgroundJobTriggerTypes.ChatEvent
                ? [ChatLifecycleEventTypes.Idle]
                : [];
        }
        job.ChatEventTypes = normalizedChatEventTypes;
        job.IntervalMinutes = Math.Clamp(job.IntervalMinutes,
            job.ChecksWebsite ? BrowserMinimumIntervalMinutes : 1, 525_600);
        if (job.IsBrowserScriptTriggered)
        {
            job.BrowserTimeoutSeconds = Math.Clamp(job.BrowserTimeoutSeconds, 5, 60);
            job.BrowserUrl = job.BrowserUrl?.Trim() ?? "";
            job.BrowserReadySelector = job.BrowserReadySelector?.Trim() ?? "";
        }
        job.MonthlyDay = Math.Clamp(job.MonthlyDay, 1, 31);

        if (string.IsNullOrWhiteSpace(job.DailyTime) || !TryParseDailyTime(job.DailyTime, out _))
            job.DailyTime = "08:00";

        if (string.IsNullOrWhiteSpace(job.DaysOfWeek) || !TryParseDaysOfWeek(job.DaysOfWeek, out _))
            job.DaysOfWeek = "Mon,Tue,Wed,Thu,Fri";

        if (string.IsNullOrWhiteSpace(job.CronExpression))
            job.CronExpression = "0 8 * * *";

        job.ScriptLanguage = NormalizeScriptLanguage(job.ScriptLanguage);
    }

    public static string NormalizeTriggerType(string? value)
    {
        return (value ?? "").Trim().ToLowerInvariant() switch
        {
            "script" or "poll" or "polling" => BackgroundJobTriggerTypes.Script,
            BackgroundJobTriggerTypes.BrowserScript => BackgroundJobTriggerTypes.BrowserScript,
            BackgroundJobTriggerTypes.Source => BackgroundJobTriggerTypes.Source,
            "chat_event" or "chat-event" or "event" or "chat" => BackgroundJobTriggerTypes.ChatEvent,
            _ => BackgroundJobTriggerTypes.Time
        };
    }

    public static string NormalizeScheduleType(string? value)
    {
        return (value ?? "").Trim().ToLowerInvariant() switch
        {
            "daily" or "day" => BackgroundJobScheduleTypes.Daily,
            "weekly" or "week" => BackgroundJobScheduleTypes.Weekly,
            "monthly" or "month" => BackgroundJobScheduleTypes.Monthly,
            "once" or "one-time" or "one_time" => BackgroundJobScheduleTypes.Once,
            "cron" or "advanced" or "expression" => BackgroundJobScheduleTypes.Cron,
            _ => BackgroundJobScheduleTypes.Interval
        };
    }

    public static string NormalizeScriptLanguage(string? value)
    {
        return (value ?? "").Trim().ToLowerInvariant() switch
        {
            "pwsh" or "powershell" or "ps1" => BackgroundJobScriptLanguages.PowerShell,
            "python" or "py" or "python3" => BackgroundJobScriptLanguages.Python,
            "node" or "nodejs" or "javascript" or "js" => BackgroundJobScriptLanguages.Node,
            "cmd" or "bat" or "batch" or "command" or "shell" or "sh" => BackgroundJobScriptLanguages.Command,
            _ => BackgroundJobScriptLanguages.DefaultForCurrentOs()
        };
    }

    public static DateTimeOffset? EnsureNextRun(BackgroundJob job, DateTimeOffset now)
    {
        Normalize(job);

        if (!job.IsEnabled)
        {
            job.NextRunAt = null;
            return null;
        }

        job.NextRunAt ??= ComputeNextRun(job, now, afterRun: false);
        return job.NextRunAt;
    }

    public static DateTimeOffset? ComputeNextRun(BackgroundJob job, DateTimeOffset now, bool afterRun)
    {
        Normalize(job);

        if (!job.IsEnabled)
            return null;

        if (job.TriggerType == BackgroundJobTriggerTypes.Script)
        {
            return afterRun ? null : now;
        }

        if (job.TriggerType == BackgroundJobTriggerTypes.ChatEvent)
            return null;

        // The first check only learns what is there, so anything that arrives after the job is created counts as new.
        if (job.IsSourceTriggered && !afterRun && job.LastRunAt is null)
            return now;

        var next = job.ScheduleType switch
        {
            BackgroundJobScheduleTypes.Daily => ComputeDailyRun(job.DailyTime, now),
            BackgroundJobScheduleTypes.Weekly => ComputeWeeklyRun(job.DaysOfWeek, job.DailyTime, now),
            BackgroundJobScheduleTypes.Monthly => ComputeMonthlyRun(job.MonthlyDay, job.DailyTime, now),
            BackgroundJobScheduleTypes.Once => ComputeOnceRun(job, now),
            BackgroundJobScheduleTypes.Cron => ComputeCronRun(job.CronExpression, now),
            _ => afterRun
                ? now.AddMinutes(job.IntervalMinutes)
                : ComputeInitialIntervalRun(job, now, job.IntervalMinutes)
        };

        if (next is { } run && job.ChecksWebsite
            && job.ScheduleType is BackgroundJobScheduleTypes.Interval or BackgroundJobScheduleTypes.Cron)
        {
            // A dense cron expression must not bypass the automatic polling floor.
            if (job.ScheduleType == BackgroundJobScheduleTypes.Cron
                && (afterRun ? now : job.LastRunAt) is { } lastRun
                && run < lastRun.AddMinutes(BrowserMinimumIntervalMinutes))
            {
                next = ComputeCronRun(job.CronExpression, lastRun.AddMinutes(BrowserMinimumIntervalMinutes).AddTicks(-1));
            }
            return next?.AddSeconds(Random.Shared.Next(1, BrowserMaximumJitterSeconds + 1));
        }

        return next;
    }

    public static string Describe(BackgroundJob job, bool localize = true)
    {
        Normalize(job);

        if (job.TriggerType == BackgroundJobTriggerTypes.Script)
            return Text(localize, nameof(Loc.Jobs_DescribeScript));

        if (job.TriggerType == BackgroundJobTriggerTypes.ChatEvent)
            return Text(localize, nameof(Loc.Jobs_DescribeChatEvent), ChatLifecycleEventTypes.Describe(job.ChatEventTypes));

        var schedule = job.ScheduleType switch
        {
            BackgroundJobScheduleTypes.Daily => Text(localize, nameof(Loc.Jobs_DescribeDaily), job.DailyTime),
            BackgroundJobScheduleTypes.Weekly => Text(localize, nameof(Loc.Jobs_DescribeWeekly), FormatDays(job.DaysOfWeek, localize), job.DailyTime),
            BackgroundJobScheduleTypes.Monthly => Text(localize, nameof(Loc.Jobs_DescribeMonthly), job.MonthlyDay, job.DailyTime),
            BackgroundJobScheduleTypes.Once => job.RunAt.HasValue
                ? Text(localize, nameof(Loc.Jobs_DescribeOnce), job.RunAt.Value.LocalDateTime)
                : Text(localize, nameof(Loc.Jobs_DescribeOnceEnabled)),
            BackgroundJobScheduleTypes.Cron => Text(localize, nameof(Loc.Jobs_DescribeCron), job.CronExpression),
            _ => Text(localize, nameof(Loc.Jobs_DescribeInterval), FormatInterval(job.IntervalMinutes, localize))
        };
        return job.IsBrowserScriptTriggered ? Text(localize, "Jobs_BrowserSchedule", schedule) : schedule;
    }

    public static bool WouldCreateChatEventCycle(
        IEnumerable<BackgroundJob> jobs,
        Guid sourceChatId,
        Guid targetChatId,
        Guid? excludedJobId = null)
    {
        if (sourceChatId == targetChatId)
            return true;

        var edges = jobs
            .Where(job => job.Id != excludedJobId
                && NormalizeTriggerType(job.TriggerType) == BackgroundJobTriggerTypes.ChatEvent
                && job.SourceChatId.HasValue)
            .GroupBy(job => job.SourceChatId!.Value)
            .ToDictionary(
                group => group.Key,
                group => group.Select(job => job.ChatId).Distinct().ToArray());

        var pending = new Stack<Guid>();
        var visited = new HashSet<Guid>();
        pending.Push(targetChatId);

        while (pending.TryPop(out var chatId))
        {
            if (!visited.Add(chatId))
                continue;
            if (chatId == sourceChatId)
                return true;
            if (!edges.TryGetValue(chatId, out var targets))
                continue;

            foreach (var target in targets)
                pending.Push(target);
        }

        return false;
    }

    public static bool TryValidateCronExpression(string value, out string error, bool localize = true)
    {
        error = "";
        if (TryParseCron(value, out _, out error, localize))
            return true;

        if (string.IsNullOrWhiteSpace(error))
            error = Text(localize, nameof(Loc.Jobs_CronFiveFields));
        return false;
    }

    public static bool TryValidateDaysOfWeek(string value, out string error, bool localize = true)
    {
        error = "";
        if (TryParseDaysOfWeek(value, out _))
            return true;

        error = Text(localize, nameof(Loc.Jobs_InvalidWeekdays));
        return false;
    }

    public static bool TryValidateDailyTime(string value, out string error, bool localize = true)
    {
        error = "";
        if (TryParseDailyTime(value, out _))
            return true;

        error = Text(localize, nameof(Loc.Jobs_InvalidDailyTime));
        return false;
    }

    private static DateTimeOffset ComputeInitialIntervalRun(BackgroundJob job, DateTimeOffset now, int intervalMinutes)
    {
        var anchor = job.LastRunAt ?? (job.UpdatedAt > job.CreatedAt ? job.UpdatedAt : job.CreatedAt);
        var next = anchor.AddMinutes(intervalMinutes);
        return next <= now ? now : next;
    }

    private static DateTimeOffset? ComputeOnceRun(BackgroundJob job, DateTimeOffset now)
    {
        if (job.IsBrowserScriptTriggered && job.LastRunStatus == BackgroundJobRunStatuses.AuthRequired)
            return job.RunAt is { } retryAt && retryAt > now ? retryAt : now;

        if (job.RunAt is not { } runAt)
            return job.LastRunAt.HasValue ? null : now;

        return job.LastRunAt.HasValue && job.LastRunAt.Value >= runAt
            ? null
            : runAt;
    }

    private static DateTimeOffset ComputeDailyRun(string dailyTime, DateTimeOffset now)
    {
        if (!TryParseDailyTime(dailyTime, out var time))
            time = new TimeSpan(8, 0, 0);

        var localNow = now.LocalDateTime;
        var candidateLocal = localNow.Date.Add(time);
        if (candidateLocal <= localNow)
            candidateLocal = candidateLocal.AddDays(1);

        return new DateTimeOffset(candidateLocal, TimeZoneInfo.Local.GetUtcOffset(candidateLocal));
    }

    private static DateTimeOffset ComputeWeeklyRun(string daysOfWeek, string dailyTime, DateTimeOffset now)
    {
        if (!TryParseDaysOfWeek(daysOfWeek, out var days) || days.Count == 0)
            days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];
        if (!TryParseDailyTime(dailyTime, out var time))
            time = new TimeSpan(8, 0, 0);

        var daySet = days.ToHashSet();
        var localNow = now.LocalDateTime;
        for (var offset = 0; offset <= 7; offset++)
        {
            var candidateDate = localNow.Date.AddDays(offset);
            if (!daySet.Contains(candidateDate.DayOfWeek))
                continue;

            var candidateLocal = candidateDate.Add(time);
            if (candidateLocal > localNow)
                return new DateTimeOffset(candidateLocal, TimeZoneInfo.Local.GetUtcOffset(candidateLocal));
        }

        var fallback = localNow.Date.AddDays(7).Add(time);
        return new DateTimeOffset(fallback, TimeZoneInfo.Local.GetUtcOffset(fallback));
    }

    private static DateTimeOffset ComputeMonthlyRun(int monthlyDay, string dailyTime, DateTimeOffset now)
    {
        if (!TryParseDailyTime(dailyTime, out var time))
            time = new TimeSpan(8, 0, 0);

        var localNow = now.LocalDateTime;
        var candidateLocal = CreateMonthlyCandidate(localNow.Year, localNow.Month, monthlyDay, time);
        if (candidateLocal <= localNow)
        {
            var nextMonth = localNow.AddMonths(1);
            candidateLocal = CreateMonthlyCandidate(nextMonth.Year, nextMonth.Month, monthlyDay, time);
        }

        return new DateTimeOffset(candidateLocal, TimeZoneInfo.Local.GetUtcOffset(candidateLocal));
    }

    private static DateTime CreateMonthlyCandidate(int year, int month, int day, TimeSpan time)
    {
        var safeDay = Math.Clamp(day, 1, DateTime.DaysInMonth(year, month));
        return new DateTime(year, month, safeDay).Add(time);
    }

    private static DateTimeOffset? ComputeCronRun(string expression, DateTimeOffset now)
    {
        if (!TryParseCron(expression, out var cron, out _))
            return null;

        var candidate = now.LocalDateTime.AddMinutes(1);
        candidate = new DateTime(candidate.Year, candidate.Month, candidate.Day, candidate.Hour, candidate.Minute, 0);

        for (var i = 0; i < 1_052_640; i++)
        {
            if (cron.Matches(candidate))
                return new DateTimeOffset(candidate, TimeZoneInfo.Local.GetUtcOffset(candidate));
            candidate = candidate.AddMinutes(1);
        }

        return null;
    }

    private static bool TryParseDailyTime(string value, out TimeSpan time)
    {
        if (TimeSpan.TryParseExact(value.Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out time))
            return true;

        return TimeSpan.TryParse(value.Trim(), CultureInfo.CurrentCulture, out time);
    }

    internal static bool TryParseDaysOfWeek(string value, out IReadOnlyList<DayOfWeek> days)
    {
        days = [];
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var normalized = value.Trim();
        if (normalized.Equals("weekdays", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("weekday", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("business days", StringComparison.OrdinalIgnoreCase))
        {
            days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];
            return true;
        }

        if (normalized.Equals("weekends", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("weekend", StringComparison.OrdinalIgnoreCase))
        {
            days = [DayOfWeek.Saturday, DayOfWeek.Sunday];
            return true;
        }

        if (normalized.Equals("daily", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("everyday", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            days = Enum.GetValues<DayOfWeek>();
            return true;
        }

        var parsed = new List<DayOfWeek>();
        var seen = new HashSet<DayOfWeek>();
        foreach (var token in normalized.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryParseDayOfWeek(token, out var day) || !seen.Add(day))
                return false;
            parsed.Add(day);
        }

        days = parsed;
        return parsed.Count > 0;
    }

    private static bool TryParseDayOfWeek(string token, out DayOfWeek day)
    {
        day = DayOfWeek.Monday;
        return token.Trim().ToLowerInvariant() switch
        {
            "sun" or "sunday" or "0" or "7" => SetDay(DayOfWeek.Sunday, out day),
            "mon" or "monday" or "1" => SetDay(DayOfWeek.Monday, out day),
            "tue" or "tues" or "tuesday" or "2" => SetDay(DayOfWeek.Tuesday, out day),
            "wed" or "wednesday" or "3" => SetDay(DayOfWeek.Wednesday, out day),
            "thu" or "thur" or "thurs" or "thursday" or "4" => SetDay(DayOfWeek.Thursday, out day),
            "fri" or "friday" or "5" => SetDay(DayOfWeek.Friday, out day),
            "sat" or "saturday" or "6" => SetDay(DayOfWeek.Saturday, out day),
            _ => false
        };
    }

    private static bool SetDay(DayOfWeek value, out DayOfWeek day)
    {
        day = value;
        return true;
    }

    private static string FormatDays(string daysOfWeek, bool localize)
    {
        if (!TryParseDaysOfWeek(daysOfWeek, out var days) || days.Count == 0)
            return Text(localize, nameof(Loc.Jobs_Weekdays));

        var set = days.ToHashSet();
        if (set.SetEquals([DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday]))
            return Text(localize, nameof(Loc.Jobs_Weekdays));
        if (set.SetEquals([DayOfWeek.Saturday, DayOfWeek.Sunday]))
            return Text(localize, nameof(Loc.Jobs_Weekends));
        if (set.Count == 7)
            return Text(localize, nameof(Loc.Jobs_IntervalDay));

        var culture = localize ? Loc.Culture : CultureInfo.InvariantCulture;
        return string.Join(", ", days.Select(day => culture.DateTimeFormat.GetAbbreviatedDayName(day)));
    }

    private static bool TryParseCron(string expression, out CronSchedule cron, out string error, bool localize = true)
    {
        cron = default;
        error = "";

        var fields = (expression ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (fields.Length != 5)
        {
            error = Text(localize, nameof(Loc.Jobs_CronFiveFields));
            return false;
        }

        if (!TryParseCronField(fields[0], 0, 59, null, normalizeSevenToZero: false, out var minute, out error, localize)
            || !TryParseCronField(fields[1], 0, 23, null, normalizeSevenToZero: false, out var hour, out error, localize)
            || !TryParseCronField(fields[2], 1, 31, null, normalizeSevenToZero: false, out var dayOfMonth, out error, localize)
            || !TryParseCronField(fields[3], 1, 12, MonthAliases, normalizeSevenToZero: false, out var month, out error, localize)
            || !TryParseCronField(fields[4], 0, 7, DayAliases, normalizeSevenToZero: true, out var dayOfWeek, out error, localize))
        {
            return false;
        }

        cron = new CronSchedule(minute, hour, dayOfMonth, month, dayOfWeek);
        return true;
    }

    private static bool TryParseCronField(
        string field,
        int min,
        int max,
        IReadOnlyDictionary<string, int>? aliases,
        bool normalizeSevenToZero,
        out CronField result,
        out string error,
        bool localize)
    {
        result = default;
        error = "";
        var values = new HashSet<int>();
        var wildcard = false;

        foreach (var rawPart in field.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var part = rawPart;
            var step = 1;
            var slashIndex = part.IndexOf('/');
            if (slashIndex >= 0)
            {
                if (!int.TryParse(part[(slashIndex + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out step) || step < 1)
                {
                    error = Text(localize, nameof(Loc.Jobs_InvalidCronStep), field);
                    return false;
                }

                part = part[..slashIndex];
            }

            int start;
            int end;
            if (part == "*")
            {
                wildcard = true;
                start = min;
                end = max;
            }
            else if (part.Contains('-'))
            {
                var range = part.Split('-', StringSplitOptions.TrimEntries);
                if (range.Length != 2
                    || !TryParseCronValue(range[0], aliases, out start)
                    || !TryParseCronValue(range[1], aliases, out end))
                {
                    error = Text(localize, nameof(Loc.Jobs_InvalidCronRange), part);
                    return false;
                }
            }
            else if (TryParseCronValue(part, aliases, out start))
            {
                end = start;
            }
            else
            {
                error = Text(localize, nameof(Loc.Jobs_InvalidCronValue), part);
                return false;
            }

            // A weekday wildcard covers the whole 0–7 range; only explicit endpoints use the Sunday alias.
            if (normalizeSevenToZero && part != "*" && start == 7)
                start = 0;
            if (normalizeSevenToZero && part != "*" && end == 7)
                end = 0;

            if (start < min || start > max || end < min || end > max)
            {
                error = Text(localize, nameof(Loc.Jobs_CronOutsideRange), part, min, max);
                return false;
            }

            if (start > end && !(normalizeSevenToZero && start > 0 && end == 0))
            {
                error = Text(localize, nameof(Loc.Jobs_CronReversedRange), part);
                return false;
            }

            if (normalizeSevenToZero && start > end)
            {
                AddCronValues(values, start, max, step, normalizeSevenToZero);
                AddCronValues(values, min, end, step, normalizeSevenToZero);
            }
            else
            {
                AddCronValues(values, start, end, step, normalizeSevenToZero);
            }
        }

        result = new CronField(values, wildcard);
        return values.Count > 0;
    }

    private static void AddCronValues(HashSet<int> values, int start, int end, int step, bool normalizeSevenToZero)
    {
        for (var value = start; value <= end; value += step)
            values.Add(normalizeSevenToZero && value == 7 ? 0 : value);
    }

    private static bool TryParseCronValue(string value, IReadOnlyDictionary<string, int>? aliases, out int result)
    {
        if (aliases?.TryGetValue(value.Trim().ToLowerInvariant(), out result) == true)
            return true;

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result);
    }

    private static string FormatInterval(int minutes, bool localize)
    {
        if (minutes % (24 * 60) == 0)
        {
            var days = minutes / (24 * 60);
            return days == 1 ? Text(localize, nameof(Loc.Jobs_IntervalDay)) : Text(localize, nameof(Loc.Jobs_IntervalDays), days);
        }

        if (minutes % 60 == 0)
        {
            var hours = minutes / 60;
            return hours == 1 ? Text(localize, nameof(Loc.Jobs_IntervalHour)) : Text(localize, nameof(Loc.Jobs_IntervalHours), hours);
        }

        return minutes == 1 ? Text(localize, nameof(Loc.Jobs_IntervalMinute)) : Text(localize, nameof(Loc.Jobs_IntervalMinutes), minutes);
    }

    private static string Text(bool localize, string key, params object[] arguments)
    {
        var text = localize ? Loc.Get(key) : Loc.GetEnglish(key);
        return arguments.Length == 0 ? text
            : string.Format(localize ? Loc.Culture : CultureInfo.InvariantCulture, text, arguments);
    }

    private static readonly IReadOnlyDictionary<string, int> MonthAliases = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["jan"] = 1, ["feb"] = 2, ["mar"] = 3, ["apr"] = 4, ["may"] = 5, ["jun"] = 6,
        ["jul"] = 7, ["aug"] = 8, ["sep"] = 9, ["oct"] = 10, ["nov"] = 11, ["dec"] = 12
    };

    private static readonly IReadOnlyDictionary<string, int> DayAliases = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["sun"] = 0, ["mon"] = 1, ["tue"] = 2, ["wed"] = 3, ["thu"] = 4, ["fri"] = 5, ["sat"] = 6
    };

    private readonly record struct CronField(HashSet<int> Values, bool IsWildcard)
    {
        public bool Matches(int value) => Values.Contains(value);
    }

    private readonly record struct CronSchedule(
        CronField Minute,
        CronField Hour,
        CronField DayOfMonth,
        CronField Month,
        CronField DayOfWeek)
    {
        public bool Matches(DateTime local)
        {
            if (!Minute.Matches(local.Minute) || !Hour.Matches(local.Hour) || !Month.Matches(local.Month))
                return false;

            var dayOfMonthMatches = DayOfMonth.Matches(local.Day);
            var dayOfWeekMatches = DayOfWeek.Matches((int)local.DayOfWeek);
            var dayMatches = !DayOfMonth.IsWildcard && !DayOfWeek.IsWildcard
                ? dayOfMonthMatches || dayOfWeekMatches
                : dayOfMonthMatches && dayOfWeekMatches;

            return dayMatches;
        }
    }
}
