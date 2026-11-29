using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;

namespace Lumi.Mobile.Views;

public partial class GitChangesView : UserControl
{
    public static readonly FuncValueConverter<string?, string> KindConverter =
        new(MobileChatViewModel.GitKindDisplay);

    private MobileChatViewModel? _chat;
    private bool _initialized;

    public GitChangesView() : this(deferContent: OperatingSystem.IsBrowser()) { }

    internal GitChangesView(bool deferContent)
    {
        if (!deferContent)
            InitializeContent();
        SizeChanged += (_, _) => UpdatePaneLayout();
        DataContextChanged += (_, _) => AttachChat();
    }

    internal void EnsureInitialized()
    {
        if (!_initialized)
            InitializeContent();
    }

    private void InitializeContent()
    {
        _initialized = true;
        AvaloniaXamlLoader.Load(this);
        UpdatePaneLayout();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachChat();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_chat is not null)
            _chat.PropertyChanged -= OnChatPropertyChanged;
        _chat = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void AttachChat()
    {
        var next = DataContext as MobileChatViewModel;
        if (!ReferenceEquals(next, _chat))
        {
            if (_chat is not null)
                _chat.PropertyChanged -= OnChatPropertyChanged;
            _chat = next;
            if (_chat is not null)
                _chat.PropertyChanged += OnChatPropertyChanged;
        }
        if (!_initialized && _chat?.IsGitChangesOpen == true)
            InitializeContent();
        else
            UpdatePaneLayout();
    }

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileChatViewModel.IsGitChangesOpen)
            && _chat?.IsGitChangesOpen == true)
            EnsureInitialized();
    }

    private void UpdatePaneLayout()
    {
        if (!_initialized)
            return;
        var wide = Bounds.Width >= 720;
        if (DataContext is MobileChatViewModel vm)
        {
            vm.IsGitWideLayout = wide;
            vm.IsGitShortLayout = Bounds.Height < 480;
        }
        var panes = this.FindControl<Grid>("GitPanes")!;
        panes.ColumnDefinitions[0].Width = wide ? new GridLength(280) : new GridLength(1, GridUnitType.Star);
        panes.ColumnDefinitions[1].Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(this.FindControl<Grid>("GitDetailPane")!, wide ? 1 : 0);
    }

    private void OnGitFileSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is MobileChatViewModel vm && e.AddedItems.Count > 0
            && e.AddedItems[0] is RemoteGitFile file && !ReferenceEquals(file, vm.SelectedGitFile))
        {
            vm.OpenGitFileCommand.Execute(file);
        }
    }
}
