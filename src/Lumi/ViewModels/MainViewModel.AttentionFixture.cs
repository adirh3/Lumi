#if DEBUG
using System.Diagnostics;
using Lumi.Models;
using Microsoft.Copilot;

namespace Lumi.ViewModels;

public partial class MainViewModel
{
    private async Task OpenAttentionFixtureAsync()
    {
        try
        {
            _dataStore.Data.Settings.AutoSaveChats = false;
            _dataStore.Data.Settings.NotificationsEnabled = false;
            var project = new Project { Name = "Needs you preview" };
            _dataStore.Data.Projects.Add(project);
            RefreshProjects();
            // One tag spans all four states, both in and outside the sample project.
            var review = _dataStore.Data.FindChatTagByName("Review");
            if (review is null)
            {
                review = new ChatTag { Name = "Review", Color = "#A78BFA" };
                _dataStore.Data.ChatTags.Add(review);
                _dataStore.NotifyChatTagCatalogChanged(review.Id);
            }
            var question = new Chat { Title = "Cross-project questions", ProjectId = project.Id };
            question.Messages.Add(new() { Role = "user", Content = "Help me keep track of questions while several chats are working." });
            question.Messages.Add(new()
            {
                Role = "assistant",
                Content = "The notification list puts waiting requests above unread replies. Open a row to answer in its original conversation."
            });
            var form = new Chat { Title = "Weekend plans" };
            form.Messages.Add(new() { Role = "user", Content = "Find a quiet weekend stay with a good breakfast. Do not book anything." });
            form.Messages.Add(new() { Role = "assistant", Content = "I need your destination and budget before narrowing the options. Providing these details will not authorize a booking." });
            var approval = new Chat { Title = "Review changes", ProjectId = project.Id, TagId = review.Id, ApprovalMode = ApprovalMode.AskFirst };
            approval.Messages.Add(new() { Role = "user", Content = "Review the changes in my repository." });
            approval.Messages.Add(new() { Role = "assistant", Content = "I would like to check the working tree before reviewing the diff. This is a synthetic approval; no command will actually run." });
            _dataStore.Data.Chats.AddRange([question, form, approval]);
            var questionOwner = await _chatSessionStore.AcquireChatAsync(question);
            var formOwner = await _chatSessionStore.AcquireChatAsync(form);
            var approvalOwner = await _chatSessionStore.AcquireChatAsync(approval);
            _ = FinishAttentionFixtureAsync(questionOwner, questionOwner.RunAttentionQuestionFixtureAsync(question));
            _ = FinishAttentionFixtureAsync(formOwner, formOwner.AskInputAsync(form.Id, "form",
                """{"id":"weekend","title":"Where should I look, and what is your budget?","fields":[{"id":"city","label":"Destination","required":true},{"id":"budget","label":"Nightly budget","type":"number","minimum":1,"required":true,"unit":"USD"}]}""",
                CancellationToken.None));
            approvalOwner.PresentPermissionRequest(approval, "preview", "preview-approval",
                new PermissionPromptRequestCommands
                {
                    FullCommandText = "git status --short", Intention = "Check the working tree",
                    CommandIdentifiers = ["git status"], CanOfferSessionApproval = true
                }, false, (_, _, _) => Task.FromResult(true));
            _chatSessionStore.Release(approvalOwner);
            await AddSeveralApprovalsAsync(project);
            var reply = new Chat { Title = "Unread summary", TagId = review.Id, HasUnreadMessages = true };
            reply.Messages.Add(new() { Role = "assistant", Content = "The synthetic summary is ready to read. No input is needed." });
            _dataStore.Data.Chats.Add(reply);
            AddChatStateFixtures(project, review.Id);
            RefreshChatList();
            RefreshProjectRunningState();
            SelectedNavIndex = 0;
            ChatVM.PromptText = "Keep this draft while I answer the waiting chats.";
        }
        catch (Exception error)
        {
            Trace.TraceError("[NeedsYou fixture] {0}", error);
            ChatVM.StatusText = error.Message;
        }
    }

    /// <summary>One chat that waits for several approvals: an edit, a long command, and one that asks to leave the sandbox.</summary>
    private async Task AddSeveralApprovalsAsync(Project project)
    {
        var chat = new Chat { Title = "Tidy the notes", ProjectId = project.Id, ApprovalMode = ApprovalMode.AskFirst };
        chat.Messages.Add(new() { Role = "user", Content = "Tidy my notes and publish them." });
        chat.Messages.Add(new() { Role = "assistant", Content = "Three things need your approval first. They are synthetic; nothing will run." });
        _dataStore.Data.Chats.Add(chat);
        var owner = await _chatSessionStore.AcquireChatAsync(chat);
        Ask("edit", new PermissionPromptRequestWrite
        {
            FileName = "docs/notes.md", Intention = "Sort the release notes by date", CanOfferSessionApproval = true,
            Diff = "--- a/docs/notes.md\n+++ b/docs/notes.md\n@@ -1,4 +1,5 @@\n # Notes\n-- Faster start\n-- New sidebar\n+- New sidebar (12 Dec)\n+- Faster start (4 Dec)\n+- Shared chat view (26 Dec)\n \n"
        });
        Ask("long", new PermissionPromptRequestCommands
        {
            FullCommandText = "Get-ChildItem -Path .\\docs -Recurse -Filter *.md | " + string.Join(" | ", Enumerable.Range(1, 40).Select(step =>
                $"ForEach-Object {{ $_ | Add-Member -NotePropertyName Step{step} -NotePropertyValue {step} -PassThru }}")) + " | Publish-Notes -Force",
            Intention = "Publish every note", CommandIdentifiers = ["Get-ChildItem", "Publish-Notes"], CanOfferSessionApproval = true,
            AssistedApproval = new PermissionAssistedApproval
            {
                Recommendation = AssistedApprovalRecommendation.RequireApproval,
                Reason = "It publishes files outside this project."
            }
        });
        Ask("sandbox", new PermissionPromptRequestCommands
        {
            FullCommandText = "git push origin notes", Intention = "Push the notes branch", CommandIdentifiers = ["git push"],
            CanOfferSessionApproval = true, RequestSandboxBypass = true
        });
        _chatSessionStore.Release(owner);

        void Ask(string id, PermissionPromptRequest request) =>
            owner.PresentPermissionRequest(chat, "preview", $"preview-{id}", request, false, (_, _, _) => Task.FromResult(true));
    }

    /// <summary>The sidebar's other chat states beside the live requests: none of them runs anything.</summary>
    private void AddChatStateFixtures(Project project, Guid reviewTagId)
    {
        var replyInput = new Chat { Title = "Plan the team offsite", HasUnreadMessages = true, ReplyAwaitsInput = true };
        replyInput.Messages.Add(new() { Role = "user", Content = "Help me plan a two-day team offsite." });
        replyInput.Messages.Add(new()
        {
            Role = "assistant",
            Content = """
                I sketched three directions. Tell me a little more and I'll narrow them down:

                ```form
                {"id":"offsite","title":"Dates, headcount and budget","fields":[{"id":"date","label":"Start date","type":"date"},{"id":"people","label":"People","type":"number","minimum":1}]}
                ```
                """
        });
        var working = new Chat { Title = "Refactor the markdown parser", ProjectId = project.Id, TagId = reviewTagId };
        working.Messages.Add(new() { Role = "user", Content = "Split the markdown parser into block and inline passes, and keep every test green." });
        working.Messages.Add(new()
        {
            Role = "tool", ToolName = "powershell", ToolStatus = "InProgress",
            Content = """{"command":"dotnet test","description":"Run the parser tests"}"""
        });
        working.IsRunning = true;
        working.IsSessionActive = true;
        var background = new Chat { Title = "Watch the nightly build", ProjectId = project.Id, IsSessionActive = true };
        background.Messages.Add(new() { Role = "user", Content = "Start the nightly build and tell me when it finishes." });
        background.Messages.Add(new() { Role = "assistant", Content = "The build is running in a background shell. I'll report when it finishes." });
        var idle = new Chat { Title = "Notes from the design review", TagId = reviewTagId };
        idle.Messages.Add(new() { Role = "user", Content = "Summarize the design review." });
        idle.Messages.Add(new() { Role = "assistant", Content = "Three decisions: ship the new sidebar, keep one dot per chat, and explain each state on hover." });
        _dataStore.Data.Chats.AddRange([replyInput, working, background, idle]);
    }

    private async Task FinishAttentionFixtureAsync(ChatViewModel owner, Task pending)
    {
        try { await pending; }
        catch (OperationCanceledException) { }
        catch (Exception error) { Trace.TraceError("[NeedsYou fixture] {0}", error); ChatVM.StatusText = error.Message; }
        finally { _chatSessionStore.Release(owner); }
    }
}
#endif
