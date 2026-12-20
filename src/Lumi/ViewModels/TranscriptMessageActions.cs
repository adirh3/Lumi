using System;
using CommunityToolkit.Mvvm.Input;

namespace Lumi.ViewModels;

/// <summary>A transcript message that can be pinned: the user's and the assistant's messages.</summary>
internal interface IMessageActionsHost
{
    Guid MessageId { get; }
    bool IsPinned { get; set; }
    void TogglePin();
    void AttachMessageActions(TranscriptMessageActions actions);
}

/// <summary>Pinning on a transcript's messages (their menu's Pin / Unpin and their pin badge). One instance serves a whole transcript.</summary>
internal sealed class TranscriptMessageActions
{
    private readonly Func<Guid, bool> _isPinned;

    public TranscriptMessageActions(Func<Guid, bool> isPinned, Action<Guid> togglePin)
    {
        ArgumentNullException.ThrowIfNull(isPinned);
        ArgumentNullException.ThrowIfNull(togglePin);

        _isPinned = isPinned;
        TogglePinCommand = new RelayCommand<object?>(parameter =>
        {
            if (parameter is Guid messageId)
                togglePin(messageId);
        });
    }

    public IRelayCommand<object?> TogglePinCommand { get; }

    public bool IsPinned(Guid messageId) => _isPinned(messageId);

    /// <summary>Gives a newly built message its actions and its pinned state.</summary>
    public void Attach(IMessageActionsHost item) => item.AttachMessageActions(this);
}
