using Lumi.Services;
using Lumi.Services.Storage;

namespace Lumi.ViewModels;

/// <summary>The boundary between the canonical outline/builder and surface-local geometry.</summary>
internal static class TranscriptEstimates
{
    private const double Line = 22;
    private const double Work = 48;
    private const double Gap = TranscriptLayoutMetrics.TurnSpacing;
    private const double UserBubble = 56;
    private const double Sender = 46;
    private const double ReadMore = 28;

    public static IEnumerable<(int First, TranscriptSummary Summary)> History(
        IReadOnlyList<ChatOutlineEntry> outline, long tailStartSeq, bool companion, IReadOnlySet<Guid> jobRows)
    {
        // Quiet runs join the preceding exchange unless they own their job's status row.
        var quiet = JobRunVisibility.QuietMask(outline, static entry => entry.Role, static entry => entry.JobRun);
        var starts = new List<int>();
        for (var i = 0; i < outline.Count; i++)
        {
            if (outline[i].Role == "user" && (!quiet[i] || starts.Count == 0 || jobRows.Contains(outline[i].Id)))
                starts.Add(i);
        }
        if (outline.Count > 0 && (starts.Count == 0 || starts[0] > 0))
            starts.Insert(0, 0);

        var entries = new List<ChatOutlineEntry>();
        for (var s = 0; s < starts.Count; s++)
        {
            var first = starts[s];
            var last = s + 1 < starts.Count ? starts[s + 1] : outline.Count;
            var start = s == 0 && outline[first].Role != "user" ? TranscriptHistory.ChatStartSeq : outline[first].Seq;
            var end = last < outline.Count ? outline[last].Seq : tailStartSeq;
            entries.Clear();
            // A worker's message shows as its updates row, which takes about what a folded row of work does.
            for (var i = first; i < last; i++)
                if (!quiet[i] && outline[i].JobRun is not { IsWorkerUpdate: true }) entries.Add(outline[i]);

            var height = quiet[first] ? new TranscriptHeight(TranscriptLayoutMetrics.MinimumEstimatedTurnHeight)
                : companion ? CompanionLayoutEstimate.ExchangeHeight(entries, s > 0 ? outline[starts[s - 1]].Timestamp : null)
                : Exchange(entries, start == TranscriptHistory.ChatStartSeq ? 1 : start, end);
            yield return (first, new TranscriptSummary(new(start, end), height));
        }
    }

    // Until hydration we know text lengths but not line breaks. Sequence gaps represent work
    // omitted from the conversation outline. Preserve the history layout's caps at reference width.
    public static TranscriptHeight Exchange(IReadOnlyList<ChatOutlineEntry> entries, long startSeq, long endSeq)
    {
        ChatOutlineEntry? user = null;
        ChatOutlineEntry? answer = null;
        var work = endSeq - startSeq > entries.Count;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Role == "user") user ??= entry;
            if (entry.Role is not ("assistant" or "error")) continue;
            work |= answer.HasValue;
            answer = entry;
        }

        var height = user is not { } u ? default
            : Lumi.Remote.Protocol.RemoteChatSender.TitleOf(u.Author) is null
                ? OutlineText(UserBubble, u.TextLength, 80, FoldedLines(UserMessageItem.OwnTextHeight))
                : OutlineText(UserBubble + Sender, u.TextLength, 80, FoldedLines(UserMessageItem.SentTextHeight));
        if (user.HasValue && (work || answer.HasValue)) height += new TranscriptHeight(Gap);
        if (work) height += new TranscriptHeight(Work);
        if (answer is { } a) height += OutlineText(40, a.TextLength, 90, 160);
        return height.AtReferenceWidth < TranscriptLayoutMetrics.MinimumEstimatedTurnHeight
            ? new(TranscriptLayoutMetrics.MinimumEstimatedTurnHeight) : height;
    }

    private static int FoldedLines(double textHeight) => (int)Math.Round((textHeight + ReadMore) / Line);

    private static TranscriptHeight UserMessage(UserMessageItem user)
    {
        var chrome = UserBubble + (user.HasSender ? Sender : 0);
        var whole = Text(user.Content, chrome, 80);
        var folded = chrome + user.CollapsedTextHeight + ReadMore;
        return user.IsExpanded || whole.AtReferenceWidth <= folded ? whole : new(folded);
    }

    private static TranscriptHeight OutlineText(double chrome, int length, double columns, int cap)
    {
        var lines = Math.Min(cap, Math.Ceiling(length / columns));
        return new(chrome + Math.Min(1, lines) * Line, Math.Max(0, lines - 1) * Line);
    }

    public static TranscriptTurnEstimate Turn(TranscriptTurn turn) => new(turn.StableId, Items(turn.Items), TranscriptRailMarks.Kinds(turn));

    private static TranscriptHeight Items(IEnumerable<TranscriptItem> items)
    {
        var height = default(TranscriptHeight);
        foreach (var item in items)
        {
            if (!item.IsItemVisible) continue;
            if (height != default) height += new TranscriptHeight(Gap);
            height += item switch
            {
                CompanionTranscriptItem => CompanionLayoutEstimate.Item(item),
                UserMessageItem user => UserMessage(user),
                AssistantMessageItem answer => Text(answer.Content, 40, 90),
                ErrorMessageItem error => Text(error.Content, 40, 90),
                TurnSummaryItem { IsExpanded: true } summary => new TranscriptHeight(Work) + Items(summary.InnerItems),
                ReasoningItem { IsExpanded: true } reasoning => Text(reasoning.Content, Work, 90),
                ToolGroupItem group when group.HasExpandedContent => new(Work + Math.Min(420, group.ToolCalls.Count * Work)),
                SingleToolItem { IsExpanded: true } => new(Work + 120),
                TurnSummaryItem or ReasoningItem or SingleToolItem or ToolGroupItem or SubagentToolCallItem => new(Work),
                TurnModelItem or TypingIndicatorItem or WorkerUpdatesItem { IsExpanded: false } => new(30),
                QuestionItem or ApprovalItem or InputRequestItem or PlanCardItem => new(168),
                _ => new(TranscriptLayoutMetrics.MinimumEstimatedTurnHeight),
            };
        }
        return height;
    }

    // Explicit lines and horizontally scrolling fenced code don't wrap with the reading column.
    // Count spans once on projection, never parse markdown or retain the text in the index.
    private static TranscriptHeight Text(string? text, double chrome, int columns)
    {
        var lines = 0;
        var wraps = 0;
        var code = false;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            lines++;
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) code = !code;
            else if (!code) wraps += Math.Max(0, line.Length - 1) / columns;
        }
        return new(chrome + lines * Line, wraps * Line);
    }
}
