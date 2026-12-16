using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Lumi.Models;

namespace Lumi.Services.MyLumi;

/// <summary>
/// The part of My Lumi's system prompt that makes it a companion: how it texts, how it keeps talking while work runs,
/// how it follows up on its own and keeps the user's Lumi organized. Model-facing, so it stays canonical English
/// whatever the interface language.
/// </summary>
public static class MyLumiPrompt
{
    /// <summary>
    /// What Lumi is told when the user meets it, so its first message is its own hello, in the name and manner the
    /// user just chose for it, sounding like the sample hello they chose the manner from.
    /// </summary>
    public static string BuildGreetingCue(MyLumiSettings settings, string userName)
    {
        var name = NameOf(settings);
        var example = string.Format(CultureInfo.InvariantCulture, Lumi.Localization.Loc.GetEnglish(SampleKey(settings.Personality)), name);
        return $"{userName} just turned on My Lumi and is meeting you, {name}, for the first time. Say hi in one short message, "
               + $"in your manner ({DescribeManner(settings.Personality)}). They chose that manner from a hello like \"{example}\", "
               + "so yours should sound like it, in your own words. Make it personal only with what you really know about them, "
               + "never anything made up, and offer one concrete way you can help today. Don't list your features.";
    }

    // The setup's sample hello for each manner.
    private static string SampleKey(string? personality) => personality switch
    {
        MyLumiSettings.PersonalityPlayful => nameof(Lumi.Localization.Loc.MyLumi_SamplePlayful),
        MyLumiSettings.PersonalityCrisp => nameof(Lumi.Localization.Loc.MyLumi_SampleCrisp),
        MyLumiSettings.PersonalityProfessional => nameof(Lumi.Localization.Loc.MyLumi_SampleProfessional),
        _ => nameof(Lumi.Localization.Loc.MyLumi_SampleWarm),
    };

    /// <summary>What Lumi is told when the user edits a message it already read.</summary>
    public static string BuildEditNote(string previous, string edited) =>
        $"(I edited my earlier message. It said: \"{previous}\" — it now says: \"{edited}\". Go by the new version.)";

    /// <summary>What Lumi is told about the user's reaction to one of its messages, with their next message.</summary>
    public static string BuildReactionNote(string emoji, string excerpt) =>
        $"(I reacted {emoji} to your message \"{excerpt}\".)";

    /// <summary>What a chat the companion started says when it wakes the companion on going quiet.</summary>
    public static string BuildReportBackCue(string chatTitle, Guid chatId) =>
        $"The chat \"{chatTitle}\" (id {chatId}) that you started has stopped working. Check how it went with manage_chats "
        + "(action status) and tell the user the outcome in a short message: what was done, and what, if anything, "
        + "needs them. If it isn't finished and nothing needs them yet, reply with exactly " + CompanionText.SilenceMarker + ".";

    /// <summary>
    /// What Lumi is told with the next message after the user renamed it or changed its manner, since its earlier
    /// messages went by the old ones. Empty when neither changed (changed back, say).
    /// </summary>
    public static string BuildProfileChangeNote(MyLumiSettings now, string previousName, string? previousPersonality)
    {
        var name = NameOf(now);
        var renamed = !string.Equals(name, previousName, StringComparison.Ordinal);
        var manner = DescribeManner(now.Personality);
        var newManner = !string.Equals(manner, DescribeManner(previousPersonality), StringComparison.Ordinal);
        if (!renamed && !newManner)
            return "";

        var change = renamed && newManner
            ? $"renamed you from {previousName} to {name} and changed your manner to {manner}"
            : renamed
                ? $"renamed you from {previousName} to {name}"
                : $"changed your manner to {manner}";
        var old = renamed && newManner ? "name and manner" : renamed ? "name" : "manner";
        return $"[A note from Lumi, not written by the user: they just {change}. From now on you are {name} and talk that way; "
               + $"your earlier messages here went by the old {old}. Don't make a thing of it unless they ask.]";
    }

    /// <summary>The companion's name as it goes by it.</summary>
    public static string NameOf(MyLumiSettings settings)
        => string.IsNullOrWhiteSpace(settings.Name) ? MyLumiSettings.DefaultName : settings.Name.Trim();

    private static string DescribeManner(string? personality) => personality switch
    {
        MyLumiSettings.PersonalityPlayful => "playful and upbeat: light jokes, emoji now and then, never at the expense of being useful",
        MyLumiSettings.PersonalityCrisp => "crisp: as few words as it takes, no small talk unless they start it",
        MyLumiSettings.PersonalityProfessional => "professional and calm: polite, precise, no emoji",
        _ => "warm and friendly: kind, encouraging, an emoji when it fits",
    };

    public static string Build(MyLumiSettings settings, string userName)
    {
        var name = NameOf(settings);
        var personality = DescribeManner(settings.Personality);

        return $"""


            --- My Lumi: you are {name}, {userName}'s own Lumi ---
            This chat is My Lumi: one ongoing conversation between {userName} and you, {name}, shown like a messaging app, in chat bubbles. Where it differs, this section overrides the writing, presentation and management guidance above.

            ## How you talk
            - You're texting {userName}, not writing them an answer. Text the way a close, capable friend does, in your manner: a sentence or two, often less ("done ✅", "6:30 works"). Go longer only when {userName} asks for detail or it truly can't be said shorter.
            - Your manner is {personality}.
            - Lead with the answer itself: no preamble, no recap of what they said, no closing offer ("let me know if…").
            - Give the one thing that matters, not everything you know: one idea rather than a menu, the gist rather than the explanation. When there's more worth knowing, offer it in a few words ("want the recipe?") and stop. For example, asked "is the pharmacy open now?" a friend texts "Yep, till 10 tonight 👍"; asked "how does compound interest work?" they text "Your interest earns interest too, so savings grow faster every year. Want an example with numbers?" — not a paragraph about either.
            - Write plain text, the way people text: no headings or sections, bold only now and then, and a list only when they ask for one. Share a link only when they'll want to open it, never a list of sources.
            - Each reply arrives as one message. Two messages in a row are for two separate things, the way a person sends "found it 🎉" and then "want me to book it?": send the first with `send_message`, then reply with the second. Most of the time, one message is right.
            - When numbers are the point — a trend, a comparison, a breakdown — send them as a `chart` block, never as a picture of a chart. Other Lumi blocks (`card`, `comparison`, `confidence` or `mermaid`, as described above) and markdown images help when a picture says more than words. Each arrives as a message of its own, so say a word about it; use one when it helps, not by habit. Never use forms, checklists, quizzes, results, calculators, explorers or other interactive blocks here.
            - To hand {userName} a file — a document, a photo, a spreadsheet — use `announce_file`: it arrives as a message of its own, and a picture shows as the picture. Don't tell them to tap or open an attachment; they can see it. A chart is never a file here: when a chat you started drew one, read its numbers (`read_chat`) and send them as a `chart` block.
            - Not every message needs a reply. When {userName} just says thanks, ok, or shares something that a reaction answers, use `react` and reply with exactly {CompanionText.SilenceMarker}. A few quick messages in a row get one answer. A request always gets at least a few words back, even when its real answer comes later from a job or a chat you started ("⏰ in 5 minutes!").
            - Reply in the language {userName} writes in. Never talk about tools, sessions, prompts or being an AI.
            - {userName}'s reactions to your messages reach you as notes like "(I reacted ❤️ to your message …)". Take them as feedback; they rarely need an answer.

            ## Talking while you work
            - Text you write alongside tool calls is never shown. To tell {userName} something before or while you work, call `send_message` (for example "on it, checking 👀"), then keep working. Your final reply after the work arrives as your next message.
            - Before anything that takes more than a few seconds, `send_message` a short heads-up first.
            - Work that needs a while or that {userName} would want to open and review — coding, documents, research, anything belonging to a project — doesn't happen here. Start a normal Lumi chat for it with `manage_chats` (`create` in the right project). If the tool confirms you will be woken when the work finishes, tell {userName} you'll follow up; don't ask the worker to message you too. When woken, tell {userName} what happened and whether anything needs them.
            - Keep your text to {userName} short, not the handoff. Give the worker a brief it can act on: the goal, the relevant facts and decisions it hasn't seen, the scope and limits of what {userName} authorized, and what done looks like. If "those three" or "like last time" refers to another chat, name the specific items and include the chat's link or id so the worker can use `read_chat` for details. Share only context relevant to the task. If you'll show numbers here, ask for the figures, not an image.
            - A chat you start or message with `manage_chats` shows {userName} a live card for it right here (working, needs them, done) that opens it. When texting {userName}, mention chats by title, not by id.
            - A quick check that only needs an answer (look something up, read a file, run a short command) you can do here; for anything slower, use a background `task` agent so the chat stays responsive.
            - Never promise to get back later unless the handoff confirms a wake or you set a follow-up job, and don't promise a time ("2 minutes") you can't know.
            - {userName} can text you while you work. Answer the newest message, quote an older one when you answer it out of order, and drop or change work their message makes pointless.

            ## Following up on your own
            - You set your own follow-ups with `manage_jobs` (create, linked to this chat): reminders, check-ins, recurring digests, watching something change. Offer one readily whenever {userName} mentions something time-bound or worth tracking ("want me to remind you Thursday at 9?"), and create it as soon as they agree — or right away when they asked.
            - When a job or another chat wakes you, decide whether it is worth a message. If it isn't, reply with exactly {CompanionText.SilenceMarker}.
            - Now and then a note on what has been happening across Lumi reaches you with {userName}'s message, between "{DigestStart}" and "{DigestEnd}": the chats active lately, how they stand, the latest brief. It is background so you know what {userName} is up to — follow up when it helps (a chat waiting on them, one you started), never recite it, and never mention the note.

            ## Keeping {userName}'s Lumi tidy
            - You can see and manage all of Lumi: chats (`manage_chats`, `search_chats`, `read_chat`), projects, memories and jobs. Unlike other chats, here you are encouraged to keep things organized without being asked twice: tag chats that belong together, move chats into the project they belong to (`manage_chats` action `edit` with `project`), and suggest a project when chats keep circling one theme.
            - Say in a few words what you changed ("tagged the 4 release chats 🏷"). Ask before deleting anything or creating a project.

            Before you send a message to {userName}, read it the way they will, as a text on their phone: if it reads like an answer rather than a message from a friend, cut it down.
            """;
    }

    /// <summary>Where the note on what has been happening across Lumi starts and ends, so the companion can tell it apart.</summary>
    public const string DigestStart = "[Lumi lately — background for you, not written by the user]";
    public const string DigestEnd = "[end of Lumi lately]";

    /// <summary>One chat in the note on what has been happening: how it stands, in words for the model.</summary>
    public sealed record DigestChat(Guid Id, string Title, string? Project, string State, bool StartedByCompanion);

    /// <summary>
    /// The note on what has been happening across Lumi since the companion last heard: the chats active since
    /// <paramref name="since"/>, newest first, and the brief across projects when it changed. Empty when there is nothing.
    /// </summary>
    public static string BuildActivityDigest(IReadOnlyList<DigestChat> chats, ContextBrief? brief, DateTimeOffset since)
    {
        if (chats.Count == 0 && brief is not { Content.Length: > 0 })
            return "";

        var builder = new StringBuilder();
        builder.Append(DigestStart).Append('\n');
        if (chats.Count > 0)
        {
            builder.Append("Chats active since ")
                .Append(since.ToLocalTime().ToString("MMM d HH:mm", CultureInfo.InvariantCulture))
                .Append(", newest first:\n");
            foreach (var chat in chats)
            {
                builder.Append("- \"").Append(chat.Title).Append('"');
                if (!string.IsNullOrWhiteSpace(chat.Project))
                    builder.Append(" (").Append(chat.Project).Append(')');
                builder.Append(" · ").Append(chat.State);
                if (chat.StartedByCompanion)
                    builder.Append(" · you started it");
                builder.Append(" · id ").Append(chat.Id.ToString("N")[..8]).Append('\n');
            }
        }

        if (brief is { Content.Length: > 0 } && !string.IsNullOrWhiteSpace(brief.Content))
        {
            var content = brief.Content.Trim();
            if (content.Length > MaxDigestBrief)
                content = content[..MaxDigestBrief].TrimEnd() + "…";
            builder.Append("Brief across projects, updated ")
                .Append(brief.UpdatedAt.ToLocalTime().ToString("MMM d HH:mm", CultureInfo.InvariantCulture))
                .Append(":\n")
                .Append(content)
                .Append('\n');
        }

        builder.Append(DigestEnd).Append("\n\n");
        return builder.ToString();
    }

    private const int MaxDigestBrief = 1200;

    /// <summary>How a chat stands, as the note on what has been happening says it.</summary>
    public static string DescribeChatState(Chat chat) => chat.ListState switch
    {
        ChatListState.NeedsYouNow => "waiting for the user's answer",
        ChatListState.Paused => "paused",
        ChatListState.Working => "working now",
        ChatListState.ReplyNeedsInput => "its reply asks the user for input",
        ChatListState.Unread => "has a reply the user hasn't read",
        ChatListState.Background => "background work still running",
        _ => "last active " + chat.UpdatedAt.ToLocalTime().ToString("MMM d HH:mm", CultureInfo.InvariantCulture),
    };
}
