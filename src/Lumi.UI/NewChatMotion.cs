using Avalonia.Media;
using Avalonia.Media.Transformation;

namespace Lumi.UI;

/// <summary>
/// How a new chat gives way to the conversation, the same in every app: it fades while its greeting slides toward the
/// composer and its starters fold into it, and the composer settles where a chat has it. The desktop plays it with
/// style transitions, the phone's app on the render thread, since a phone is busy with the message just sent.
/// </summary>
public static class NewChatMotion
{
    /// <summary>The new chat fades, and so do its starters.</summary>
    public static readonly TimeSpan Fade = TimeSpan.FromMilliseconds(180);

    /// <summary>The greeting slides and the starters fold.</summary>
    public static readonly TimeSpan Slide = TimeSpan.FromMilliseconds(260);

    /// <summary>The composer settles.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(320);

    /// <summary>How far the greeting slides.</summary>
    public const double GreetingOffset = 16;

    /// <summary>The greeting where it has slid to.</summary>
    public static readonly ITransform GreetingAway =
        TransformOperations.Parse(FormattableString.Invariant($"translateY({GreetingOffset}px)"));

    /// <summary>A new chat's composer in a desktop window, narrower than a chat's.</summary>
    public const double ComposerWidth = 680;
}
