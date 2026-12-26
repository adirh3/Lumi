using Lumi.Models;
using Lumi.Services;
using Xunit;

namespace Lumi.Tests;

public sealed class ChatListStateTests
{
    [Fact]
    public void EachChatShowsItsMostUrgentState()
    {
        var chat = new Chat();
        var raised = new List<string?>();
        chat.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Assert.Equal(ChatListState.Idle, chat.ListState);

        chat.IsSessionActive = true;
        Assert.Equal(ChatListState.Background, chat.ListState);
        Assert.True(chat.ListShowsBackground);

        chat.HasUnreadMessages = true;
        Assert.Equal(ChatListState.Unread, chat.ListState);
        chat.ReplyAwaitsInput = true;
        Assert.Equal(ChatListState.ReplyNeedsInput, chat.ListState);

        // A new turn moves past whatever the last reply asked for.
        chat.IsRunning = true;
        Assert.Equal(ChatListState.Working, chat.ListState);
        Assert.False(chat.ReplyAwaitsInput);

        chat.IsAwaitingApproval = true;
        Assert.Equal(ChatListState.NeedsYouNow, chat.ListState);
        Assert.True(chat.ListShowsNeedsYouNow);
        Assert.False(chat.ListShowsWorking);

        chat.IsAwaitingApproval = false;
        chat.IsRunning = false;
        chat.HasUnreadMessages = false;
        Assert.Equal(ChatListState.Background, chat.ListState);
        Assert.Contains(nameof(Chat.ListShowsUnread), raised);
        Assert.Contains(nameof(Chat.ListState), raised);
    }

    [Fact]
    public void OnlyAFormOrAPickInAReplyWaitsOnTheUser()
    {
        Assert.Equal("Trip details", InteractiveResponseState.FindInputTitle("""
            Tell me a little more:

            ```form
            {"id":"trip","title":"Trip details","fields":[{"id":"where","label":"Where"}]}
            ```
            """));
        Assert.Equal("Next step", InteractiveResponseState.FindInputTitle("""
            ```results
            {"id":"next","title":"Next step","items":[{"id":"a","label":"Tests"}]}
            ```
            """));
        Assert.Equal("Travel dates", InteractiveResponseState.FindInputTitle("""
            ~~~form
            {"id":"dates","title":"Travel dates","fields":[{"id":"day","label":"Day"}]}
            ~~~
            """));
        Assert.Null(InteractiveResponseState.FindInputTitle("""
            ```checklist
            {"id":"list","title":"Packing","items":[{"id":"a","label":"Passport"}]}
            ```
            """));
        Assert.Null(InteractiveResponseState.FindInputTitle("```form\n{\"id\":\"half\",\"title\":\"Still streaming\""));
        Assert.Null(InteractiveResponseState.FindInputTitle("Plain answer."));
    }
}
