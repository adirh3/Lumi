using Lumi.Remote.Protocol;

namespace Lumi.Models;

[Flags]
public enum ChatRunOptions
{
    None = 0,
    Autopilot = 1,
    Parallel = 2,
    Research = 4,
    /// <summary>Makes the chat the manager of a <see cref="FactoryState">Factory</see> with this message; it never travels with one.</summary>
    Factory = 8,
}

internal static class ChatRunOptionsParser
{
    public static bool TryParse(IEnumerable<string> values, out ChatRunOptions options)
    {
        options = ChatRunOptions.None;
        var parsed = ChatRunOptions.None;
        foreach (var value in values)
        {
            var option = RemoteProtocol.RunOptions.Canonicalize(value) switch
            {
                RemoteProtocol.RunOptions.Autopilot => ChatRunOptions.Autopilot,
                RemoteProtocol.RunOptions.Parallel => ChatRunOptions.Parallel,
                RemoteProtocol.RunOptions.Research => ChatRunOptions.Research,
                _ => ChatRunOptions.None
            };
            if (option == ChatRunOptions.None)
                return false;
            parsed |= option;
        }

        if (parsed.HasFlag(ChatRunOptions.Research) && parsed != ChatRunOptions.Research)
            return false;

        options = parsed;
        return true;
    }
}
