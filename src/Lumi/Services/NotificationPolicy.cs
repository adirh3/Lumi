using Lumi.Models;

namespace Lumi.Services;

/// <summary>
/// Central policy deciding whether a chat attention event should alert the user on desktop or phone.
/// </summary>
public static class NotificationPolicy
{
    /// <summary>
    /// True when the event requires the user's direct attention or input (a blocking question,
    /// structured input request, approval prompt, or a finished reply awaiting structured input).
    /// </summary>
    public static bool RequiresDirectAttention(ChatAttentionKind kind, bool replyAwaitsInput = false) =>
        kind != ChatAttentionKind.Reply || replyAwaitsInput;

    public static bool ShouldNotify(
        UserSettings settings,
        ChatAttentionKind kind,
        bool replyAwaitsInput = false,
        bool isJobAlert = false) =>
        !settings.NotifyOnlyWhenAttentionNeeded || isJobAlert || RequiresDirectAttention(kind, replyAwaitsInput);

    public static bool ShouldNotifyDesktop(
        UserSettings settings,
        ChatAttentionKind kind,
        bool replyAwaitsInput = false,
        bool isJobAlert = false) =>
        settings.NotificationsEnabled && ShouldNotify(settings, kind, replyAwaitsInput, isJobAlert);

    public static bool ShouldNotifyPhone(
        UserSettings settings,
        ChatAttentionKind kind,
        bool replyAwaitsInput = false,
        bool isJobAlert = false) =>
        settings.PhoneNotificationsEnabled && ShouldNotify(settings, kind, replyAwaitsInput, isJobAlert);
}
