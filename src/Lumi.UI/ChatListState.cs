namespace Lumi.Models;

/// <summary>
/// How a chat stands in the sidebar, from least to most urgent: each row shows exactly one of these.
/// </summary>
public enum ChatListState
{
    /// <summary>Read, and nothing is running.</summary>
    Idle,

    /// <summary>Read; the reply is done but the session still runs background work (hollow dot).</summary>
    Background,

    /// <summary>A reply the user has not seen yet (blue dot).</summary>
    Unread,

    /// <summary>The assistant is working on a reply (blinking blue dot).</summary>
    Working,

    /// <summary>The user paused the chat (pause glyph).</summary>
    Paused,

    /// <summary>An unseen reply that ends with a form or a pick for the user (orange dot).</summary>
    ReplyNeedsInput,

    /// <summary>The running session is blocked on a question, form or approval (blinking orange dot).</summary>
    NeedsYouNow
}
