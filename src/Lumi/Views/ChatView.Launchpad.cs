using System.Collections.Generic;
using Avalonia.VisualTree;
using Lumi.ViewModels;

namespace Lumi.Views;

/// <summary>Has the new chat's launchpad observe chats and the clock only while it is on screen.</summary>
public partial class ChatView
{
    private LaunchpadViewModel? _activeLaunchpad;

    /// <summary>A starter went into the composer: focus it and walk the user through its blanks.</summary>
    private void OnComposerFillInRequested(IReadOnlyList<string> blanks) => _composer?.BeginFillIn(blanks);

    /// <summary>
    /// The launchpad observes for the surface this view shows in its new-chat state, so a cached draft or an open chat
    /// never keeps watching chats and the clock.
    /// </summary>
    private void UpdateLaunchpadActivation()
    {
        var target = this.IsAttachedToVisualTree() && _subscribedVm is { IsWelcomeVisible: true } vm
            ? vm.Launchpad
            : null;
        if (ReferenceEquals(target, _activeLaunchpad))
            return;

        DeactivateLaunchpad();
        _activeLaunchpad = target;
        target?.Activate();
    }

    private void DeactivateLaunchpad()
    {
        _activeLaunchpad?.Deactivate();
        _activeLaunchpad = null;
    }
}
