using Lumi.Remote.Protocol;

namespace Lumi.Mobile.ViewModels;

/// <summary>What the cards of Lumi's work need of the chat: reading what they hold, and the words the PC streams to them.</summary>
public sealed partial class MobileChatViewModel
{
    private WorkSource? _work;

    internal WorkSource Work => _work ??= new WorkSource(
        ReadWorkAsync,
        () => _post(() => RefreshOpenWork(toggled: true)),
        ShowsLikePc)
    {
        OpenAgent = OpenAgent,
        OpenChat = Messages.OpenChat,
        OpenDiff = OpenFileDiff,
    };

    private IEnumerable<WorkCardViewModel> WorkCards => Turns.SelectMany(static turn => turn.Items).OfType<WorkCardViewModel>();

    /// <summary>The thoughts and commands the user has open while Lumi is at them (<see cref="RemoteEventSubscription.OpenWork"/>).</summary>
    internal IReadOnlyList<string> OpenWork { get; private set; } = [];

    private Task<RemoteActivityDetails?> ReadWorkAsync(string cardId, string? stepId) =>
        _sink is IRemoteActivityDetailSink sink
            ? sink.GetActivityDetailsAsync(ChatId, cardId, stepId)
            : Task.FromResult<RemoteActivityDetails?>(null);

    /// <param name="toggled">The user opened or closed one. The PC knows by itself when one ends, so that isn't worth a request.</param>
    private void RefreshOpenWork(bool toggled = false)
    {
        var open = WorkCards.SelectMany(static card => card.OpenWork).ToList();
        var isNews = toggled ? !open.SequenceEqual(OpenWork) : open.Except(OpenWork).Any();
        OpenWork = open;
        if (isNews)
            OnPropertyChanged(nameof(OpenWork));
    }

    /// <summary>Shows words of a thought or a command the user has open. Closed or ended since, it has no use for them.</summary>
    internal void ShowStreamedWork(RemoteStreamDelta delta)
    {
        if (delta.ChatId == ChatId)
            WorkCards.FirstOrDefault(card => card.OpenWork.Contains(delta.ItemId))?.ShowStreamed(delta);
    }
}