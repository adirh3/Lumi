namespace Lumi.Mobile.Services;

/// <summary>Content received from another app, waiting for the user to choose its conversation.</summary>
public sealed record MobileShareRequest(string? Text, IReadOnlyList<MobileSharedFile> Files, string? Error = null)
{
    public bool HasContent => !string.IsNullOrWhiteSpace(Text) || Files.Count > 0 || Error is not null;

    public MobileShareRequest Append(MobileShareRequest other) =>
        new(JoinText(Text, other.Text), [.. Files, .. other.Files], JoinText(Error, other.Error));

    internal static string JoinText(string? first, string? second) =>
        string.IsNullOrEmpty(first) ? second ?? ""
        : string.IsNullOrEmpty(second) ? first
        : first + "\n\n" + second;
}

/// <summary>The platform retains the URI grant; file bytes are read only after choosing a chat.</summary>
public sealed record MobileSharedFile(
    string Name,
    long? Size,
    Func<CancellationToken, Task<Stream>> OpenReadAsync);
