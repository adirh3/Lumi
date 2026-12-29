using Avalonia.Controls;
using Avalonia.Interactivity;
using Lumi.Views.Controls;
using StrataTheme.Controls;

namespace Lumi.Views;

public partial class ChatView
{
    private SideChatHost? _sideChatHost;

    private void OnPreparingMessageMenu(object? sender, StrataMessageMenuEventArgs e)
    {
        if (e.Source is not StrataChatMessage { IsEditing: false } message || !IsInTranscript(message))
            return;

        e.Items.Insert(0, CreateAskItem(e.SelectedText));
        e.Items.Insert(1, new Separator());
    }

    private void OnChatMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_subscribedVm is not { IsChatVisible: true, IsLoadingChat: false } || _transcript is null)
        {
            e.Cancel = true;
            return;
        }
        if (sender is ContextMenu menu)
            menu.ItemsSource = new[] { CreateAskItem(StrataTextSelection.GetActiveSelectedText(_transcript)) };
    }

    private MenuItem CreateAskItem(string? selection)
    {
        var chatId = _subscribedVm?.CurrentChat?.Id;
        return SideChatHost.CreateAskItem(selection, () =>
        {
            if (_subscribedVm?.CurrentChat?.Id == chatId)
                OpenSideChat(selection);
        });
    }

    private void OnAskLumiClick(object? sender, RoutedEventArgs e) => OpenSideChat(null);

    private void OnSelectionAskRequested(object? sender, StrataAskRequestedEventArgs e)
    {
        if (!IsInTranscript(e.Source))
            return;

        e.Handled = true;
        OpenSideChat(e.Text);
    }

    private void OpenSideChat(string? selection)
    {
        if (_sideChatHost is null || _transcript is null || _subscribedVm is not { CurrentChat: { } chat, IsLoadingChat: false } vm)
            return;

        _sideChatHost.Open(() => vm.CreateSideChat(chat), selection, _transcript);
    }
}
