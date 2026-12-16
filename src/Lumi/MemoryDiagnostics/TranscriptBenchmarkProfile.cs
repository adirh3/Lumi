#if DEBUG || MEMORY_CHECK
using System.Text.Json.Nodes;
using Lumi.Models;

namespace Lumi.MemoryDiagnostics;

/// <summary>Prepared once, then copied byte for byte for history, memory and comparison runs.</summary>
internal static class TranscriptBenchmarkProfile
{
    internal static void Seed(AppData data, string profile)
    {
        if (profile == "everyday")
        {
            foreach (var count in new[] { 2, 6, 10, 16, 32 })
                Add($"Everyday · {count} exchanges", Conversation(count));
            return;
        }
        if (profile != "huge")
            throw new ArgumentException("Unknown transcript workload.", nameof(profile));

        Add("Mixed · folded history", Mixed()).PlanContent = "Review the report, then confirm the totals.";
        Add("Glide · varied heights", Conversation(500, rich: true));
        Add("Oversized · latest exchange", Oversized());
        var companion = Add("Companion · 5,000 exchanges", Bubbles());
        companion.IsCompanion = true;
        data.Settings.MyLumi.Enabled = true;
        data.Settings.MyLumi.ChatId = companion.Id;
        Add("Tools · 50,000 messages", Tools());

        Chat Add(string title, IEnumerable<ChatMessage> rows)
        {
            var index = data.Chats.Count + 1;
            var chat = new Chat { Title = title, Id = Id(0), Messages = rows.ToList() };
            var time = new DateTimeOffset(2026, 6 - index, 1, 12, 0, 0, TimeSpan.Zero);
            for (var i = 0; i < chat.Messages.Count; i++)
            {
                var message = chat.Messages[i];
                message.Id = Id(i + 1);
                if (message.InteractionReceipt is { } receipt)
                    receipt.SourceMessageId = chat.Messages[i - 1].Id;
                message.Timestamp = time = time.AddSeconds(i % 400 == 0 ? 1860 : 15);
            }
            chat.CreatedAt = chat.Messages[0].Timestamp;
            chat.UpdatedAt = time;
            data.Chats.Add(chat);
            return chat;

            Guid Id(int position) => new(position, (short)index, 1, 0, 0, 0, 0, 0, 0, 0, 1);
        }
    }

    private static ChatMessage User(string text) => new() { Role = "user", Author = "Reader", Content = text };
    private static ChatMessage Answer(string text) => new() { Role = "assistant", Author = "Lumi", Content = text };
    private static ChatMessage Tool(string id, string tool, string args) => new()
    {
        Role = "tool", ToolCallId = id, ToolName = tool, Content = args, ToolStatus = "Completed",
        ToolOutput = $"Checked {id}. The input and output totals agree.",
    };

    private const string Table = "\n\n| Day | Morning | Evening |\n|---|---:|---:|\n| Mon | 13 | 21 |\n| Tue | 17 | 24 |";
    private const string Sample = "\n\n```csharp\nvar total = rows.Sum(row => row.Count);\nConsole.WriteLine(total);\n```";

    private static IEnumerable<ChatMessage> Conversation(int exchanges, bool rich = false)
    {
        for (var i = 1; i <= exchanges; i++)
        {
            yield return User($"Compare the morning and evening totals for week {i}.");
            if (i % 7 == 0)
                yield return Tool($"view-{i}", "view", $$"""{"path":"week-{{i}}.csv"}""");
            var text = $"**Week {i}** had more visits in the evening. Monday had the biggest difference, with eight extra visits.";
            if (i % 3 == 0) text += Table;
            if (rich && i % 5 == 0) text += Sample;
            if (rich && i % 9 == 0) text += string.Concat(Enumerable.Repeat("\n\n" + text, 5));
            yield return Answer(text);
        }
    }

    private static IEnumerable<ChatMessage> Tools()
    {
        for (var i = 0; i < 1000; i++)
        {
            yield return User($"Check batch {i} and show any discrepancies.");
            yield return new ChatMessage { Role = "reasoning", Content = "Compare the totals with each source row." };
            for (var step = 0; step < 47; step++)
                yield return Tool($"check-{i}-{step}", step % 3 == 0 ? "grep" : "view",
                    $$"""{"path":"batch-{{i}}.csv","pattern":"row-{{step}}"}""");
            yield return Answer($"Batch {i} matches the original counts." + (i % 4 == 0 ? Table + Sample : ""));
        }
    }

    private static IEnumerable<ChatMessage> Bubbles()
    {
        for (var i = 0; i < 5000; i++)
        {
            var question = User($"Batch {i}?");
            if (i % 8 == 0) question.Reaction = "👍";
            yield return question;
            yield return Answer(i % 6 == 0 ? "The counts agree.\n\nI checked the morning and evening separately." : $"{i}: all good.");
        }
    }

    private static IEnumerable<ChatMessage> Oversized()
    {
        foreach (var row in Conversation(24)) yield return row;
        yield return User("Show the complete implementation and results.");
        for (var i = 0; i < 300; i++)
            yield return Tool($"file-{i}", "view", $$"""{"path":"part-{{i}}.cs"}""");
        var code = string.Join('\n', Enumerable.Range(1, 1000).Select(i => $"total += rows[{i}].Count; // batch {i}"));
        yield return Answer($"## Complete results\n\n```csharp\n{code}\n```\n\nTotals by day:{Table}");
    }

    private static IEnumerable<ChatMessage> Mixed()
    {
        var file = new JsonObject { ["filePath"] = Path.Combine(Path.GetTempPath(), "Lumi-fixture-summary.csv") }.ToJsonString();
        for (var i = 0; i < 48; i++)
        {
            var request = User($"Review week {i}");
            request.ActiveSkills.Add(new SkillReference { Name = "Data review" });
            yield return request;
            yield return Tool($"run-{i}", "task", """{"agent_type":"explore","description":"Check source rows"}""");
            yield return Tool($"file-{i}", "announce_file", file);
            var question = Tool($"question-{i}", "ask_question", "{}");
            question.QuestionId = $"week-{i}";
            question.QuestionText = "Which days should be included?";
            question.QuestionOptions = "[\"All\",\"Weekdays\"]";
            question.ToolOutput = "All";
            yield return question;
            yield return Answer("Choose a format.\n\n```form\n{\"id\":\"format\",\"title\":\"Format\",\"fields\":[{\"id\":\"name\",\"label\":\"Name\"}]}\n```");
            var reply = User("Format: CSV");
            reply.InteractionReceipt = new InteractionReceipt { BlockId = "format", Title = "Format", Summary = "CSV", Status = "Done", Action = "submit" };
            yield return reply;
            var child = Tool($"row-{i}", "view", """{"path":"summary.csv"}""");
            child.ParentToolCallId = $"run-{i}";
            yield return child;
            yield return Answer($"Week {i} results:{Table}{Sample}");
            yield return new ChatMessage { Role = "reasoning", Content = "All rows were accounted for." };
        }
    }
}
#endif
