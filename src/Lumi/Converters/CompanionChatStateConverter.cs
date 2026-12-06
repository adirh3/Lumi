using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Lumi.Localization;
using Lumi.Models;

namespace Lumi.Converters;

/// <summary>
/// How a chat My Lumi started stands, in the words its hover card uses: working, waiting for you, a new reply,
/// up to date. The card in My Lumi's conversation shows it live.
/// </summary>
public sealed class CompanionChatStateConverter : IValueConverter
{
    public static readonly CompanionChatStateConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        ChatListState.NeedsYouNow => Loc.ChatHover_StateInput,
        ChatListState.Paused => Loc.Chat_Paused,
        ChatListState.Working => Loc.ChatHover_StateWorking,
        ChatListState.ReplyNeedsInput => Loc.ChatHover_StateReplyInput,
        ChatListState.Unread => Loc.ChatHover_StateUnread,
        ChatListState.Background => Loc.ChatHover_StateBackground,
        ChatListState.Idle => Loc.ChatHover_StateIdle,
        _ => null
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
