using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed record LiveBrowserTabItem(RemoteBrowserTab Tab, string Title, bool Active);

public sealed partial class LiveBrowserViewModel : ObservableObject, IDisposable
{
    private readonly Guid _chatId;
    private readonly ILiveBrowserSink _host;
    private readonly Action _close;
    private readonly Action<RemoteBrowserSelection>? _comment;
    private CancellationTokenSource? _lifetime;
    private BrowserConnection? _connection;
    private (int Width, int Height) _size;
    private int _frame;
    private bool _disposed;
    private bool _awaitingEditor;
    private string? _newTabFrom;

    internal LiveBrowserViewModel(Guid chatId, ILiveBrowserSink host, Action close, Action<RemoteBrowserSelection>? comment) =>
        (_chatId, _host, _close, _comment) = (chatId, host, close, comment);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Location), nameof(Status), nameof(HasHandoff), nameof(HandoffLabel))]
    [NotifyPropertyChangedFor(nameof(CanInteract), nameof(CanNavigate), nameof(ViewportLabel))]
    [NotifyPropertyChangedFor(nameof(Tabs), nameof(CanManageTabs), nameof(NeedsDesktopChoice))]
    [NotifyPropertyChangedFor(nameof(HasFileRequest), nameof(FileLabel), nameof(IsDownload), nameof(HasTabs))]
    private RemoteBrowserState _state = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInteract), nameof(ShowSpinner), nameof(HasPicture))]
    private Bitmap? _picture;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(ShowSpinner), nameof(CanInteract), nameof(CanNavigate))]
    private string? _error;
    [ObservableProperty] private bool _tabsOpen;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AddressSheetOpen))]
    private bool _addressOpen;
    [ObservableProperty] private bool _keyboardOpen;
    [ObservableProperty] private bool _optionsOpen;
    [ObservableProperty] private bool _dateOpen;
    [ObservableProperty] private bool _picking;
    [ObservableProperty] private string _draftAddress = "";
    [ObservableProperty] private string? _addressError;
    [ObservableProperty] private string? _fileError;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInteract), nameof(CanNavigate), nameof(CanManageTabs))]
    private bool _pickingFile;
    [ObservableProperty] private bool _savingFile;
    internal bool IsFilePickerOpen { get; private set; }
    public bool ShowsLikePc => _host.Client.IsDesktop;
    public bool AddressSheetOpen
    {
        get => !ShowsLikePc && AddressOpen;
        set { if (!ShowsLikePc) AddressOpen = value; }
    }
    public bool HasTabs => State.Tabs.Length > 0;
    public bool HasFileRequest => State.FileField.HasValue || State.Download is not null;
    public bool IsDownload => !State.FileField.HasValue && State.Download is not null;
    public string FileLabel => State.FileField.HasValue ? Strings.Get("FilesAndPhotos") : State.Download?.Name ?? "";

    public bool HasPicture => Picture is not null;
    public bool SupportsComments => _comment is not null;
    public bool HasError => Error is not null;
    public bool ShowSpinner => !HasPicture && !HasError;
    public bool NeedsDesktopChoice => State.Options is { Length: 0 };
    public bool CanManageTabs => HasTabs && !State.Watching && !PickingFile;
    public bool CanNavigate => State.Epoch > 0 && !State.Watching && !PickingFile && !HasError;
    public bool CanInteract => HasPicture && CanNavigate && !State.IsLoading;
    public bool HasHandoff => State.Watching || State.InControl;
    public string HandoffLabel => Strings.Get(State.TakingControl ? "LiveBrowserWaiting"
        : State.InControl ? "LiveBrowserRelease" : "LiveBrowserTake");
    public string ViewportLabel => Strings.Get(State.FitsDevice ? "LiveBrowserDesktopSize" : "LiveBrowserFit");
    public string Status => State.Watching ? Strings.Get("LiveBrowserWatching")
        : Strings.Get("LiveBrowserLive", _host.HostDisplayName);
    public string Location => Uri.TryCreate(State.Address, UriKind.Absolute, out var url)
        ? url.IdnHost : Strings.Get("LiveBrowserTitle");
    public IEnumerable<LiveBrowserTabItem> Tabs => State.Tabs.Select(tab => new LiveBrowserTabItem(tab,
        string.IsNullOrWhiteSpace(tab.Title) ? Strings.Get("LiveBrowserNewTab") : tab.Title, tab.Id == State.TabId));

    internal void Start()
    {
        if (_disposed || _connection is not null)
            return;
        Error = null;
        State = new();
        var source = _lifetime = new CancellationTokenSource();
        source.CancelAfter(TimeSpan.FromSeconds(RemoteBrowser.TimeoutSeconds));
        var token = source.Token;
        _connection = new BrowserConnection(
            state => ReceiveStateAsync(state, token),
            (epoch, number, bytes) => ReceiveFrameAsync(epoch, number, bytes, token));
        if (_size.Width > 0)
            SendSize();
        _ = RunAsync(_connection, source);
    }

    private async Task RunAsync(BrowserConnection connection, CancellationTokenSource source)
    {
        var message = Strings.Get("LiveBrowserDisconnected");
        try
        {
            await _host.RunBrowserAsync(_chatId, connection, source.Token);
        }
        catch (BrowserConnectionException ex) { message = ex.Message; }
        catch (RemoteGatewaySignInException) { message = Strings.Get("BrowserGatewaySignIn"); }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException
            or HttpRequestException or InvalidOperationException or InvalidDataException or JsonException or ArgumentException)
        {
            if (!source.IsCancellationRequested)
                System.Diagnostics.Trace.TraceInformation($"[Mobile] Browser ended: {ex.GetType().Name}");
        }
        finally
        {
            if (_lifetime == source)
                Stop(message);
            source.Dispose();
        }
    }

    private async Task ReceiveStateAsync(RemoteBrowserState state, CancellationToken token)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested)
                return;
            var previous = State;
            if (previous.Epoch != state.Epoch)
            {
                ClearImage();
                OptionsOpen = DateOpen = false;
                if (previous.TabId != state.TabId || previous.Address != state.Address || state.Watching || state.IsLoading)
                    KeyboardOpen = AddressOpen = TabsOpen = Picking = false;
            }
            State = state;
            if (state.TabId != previous.TabId || state.IsLoading ||
                state.FileField.HasValue && state.FileField != previous.FileField ||
                state.Download is not null && state.Download != previous.Download)
                FileError = null;
            if (state.Selection is { } selection && Picking)
            {
                Picking = false;
                _comment?.Invoke(selection);
                return;
            }
            // A protected page or PC prompt has no first frame. Its other tabs are still usable.
            if (state.Error is "protected" or "desktop")
                _lifetime?.CancelAfter(Timeout.InfiniteTimeSpan);
            Error = state.Error switch
            {
                null => null,
                "protected" or "desktop" => Strings.Get("LiveBrowserDesktopPrompt"),
                _ => Strings.Get("LiveBrowserUnavailable")
            };
            if (_newTabFrom is { } previousTab && state.TabId != previousTab && !state.IsLoading)
            {
                _newTabFrom = null;
                if (CanNavigate && state.Address.Length == 0)
                    OpenAddress();
            }
            if (_awaitingEditor && !state.Watching && !state.IsLoading)
            {
                _awaitingEditor = false;
                KeyboardOpen = !ShowsLikePc && state.Editor is ("text" or "password");
                OptionsOpen = state.Options is not null;
                DateOpen = state.Date is not null;
            }
        });
    }

    private async Task ReceiveFrameAsync(int epoch, int number, Stream bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bitmap = new Bitmap(bytes);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested || epoch != State.Epoch || number <= _frame)
            {
                bitmap.Dispose();
                return;
            }
            var old = Picture;
            if (old is null)
                _lifetime?.CancelAfter(Timeout.InfiniteTimeSpan);
            _frame = number;
            Picture = bitmap;
            old?.Dispose();
        });
    }

    private void ClearImage()
    {
        var picture = Picture;
        _frame = 0;
        Picture = null;
        picture?.Dispose();
    }

    private void Stop(string? error)
    {
        var source = _lifetime;
        _lifetime = null;
        _connection = null;
        _awaitingEditor = false;
        _newTabFrom = null;
        source?.Cancel();
        KeyboardOpen = AddressOpen = TabsOpen = OptionsOpen = DateOpen = Picking = false;
        DraftAddress = "";
        FileError = null;
        State = new();
        ClearImage();
        Error = error;
    }

    internal void Resize(int width, int height)
    {
        if (_size == (width, height) || width < 100 || height < 100)
            return;
        _size = (width, height);
        SendSize();
    }

    private void SendSize() => Send(new RemoteBrowserInput { Action = "size", X = _size.Width, Y = _size.Height });

    internal void Pointer(string action, double x, double y, double dx = 0, double dy = 0)
    {
        if (CanInteract)
        {
            if (action == "tap")
                _awaitingEditor = true;
            Send(new RemoteBrowserInput { Action = action, X = x, Y = y, Dx = dx, Dy = dy });
        }
    }

    private void Send(RemoteBrowserInput input)
    {
        if (_connection is not null && !_connection.Send(input with
            { TabId = State.TabId, Epoch = State.Epoch, Frame = _frame }))
            Stop(Strings.Get("LiveBrowserDisconnected"));
    }

    internal void Insert(string text)
    {
        if (text.Length > 4096)
            System.Diagnostics.Trace.TraceWarning("[Browser] The text is too long for one browser input.");
        else if (CanInteract && text.Length > 0)
            Send(new RemoteBrowserInput { Action = "text", Value = text });
    }

    internal async Task<IStorageFile?> ChooseFileAsync(Func<Task<IStorageFile?>> choose)
    {
        var connection = _connection;
        IsFilePickerOpen = true;
        Send(new RemoteBrowserInput { Action = "picking" });
        try { return await choose(); }
        finally
        {
            IsFilePickerOpen = false;
            if (_connection == connection)
                ResumeAfterPicker();
        }
    }

    // Android can deliver the picker result before OnResume. Both must have happened.
    internal void ResumeAfterPicker()
    {
        if (!IsFilePickerOpen && _host.IsApplicationActive)
            Send(new RemoteBrowserInput { Action = "picked" });
    }

    internal async Task PickFileAsync(Func<Task<IStorageFile?>> pick)
    {
        if (_lifetime is not { } source || State.FileField is not { } field || PickingFile)
            return;
        var token = source.Token;
        FileError = null;
        PickingFile = true;
        try
        {
            using var file = await ChooseFileAsync(pick);
            if (file is null || token.IsCancellationRequested || State.FileField != field)
                return;
            var size = (await file.GetBasicPropertiesAsync()).Size;
            if (size > (ulong)RemoteProtocol.MaxUploadBytes)
            {
                FileError = Strings.Get("FileTooLargeToSend");
                return;
            }
            await using var input = await file.OpenReadAsync();
            var (bytes, tooLarge) = await MobileAttachmentReader.ReadBoundedAsync(input, (int)RemoteProtocol.MaxUploadBytes, token);
            using (bytes)
            {
                if (tooLarge)
                {
                    FileError = Strings.Get("FileTooLargeToSend");
                    return;
                }
                if (State.FileField == field && !token.IsCancellationRequested)
                {
                    var result = await _host.Client.UploadBrowserFileAsync(_chatId, field, file.Name,
                        bytes.GetBuffer().AsMemory(0, (int)bytes.Length), token);
                    if (!result.Ok)
                        FileError = Strings.Get("AttachFileFailed");
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or NotSupportedException or ArgumentException or OperationCanceledException)
        {
            FileError = Strings.Get("AttachFileFailed");
        }
        finally { PickingFile = false; }
    }

    internal async Task SaveFileAsync(Func<string, string, Task> save)
    {
        if (_lifetime is not { } source || State.Download is not { } file || SavingFile)
            return;
        var token = source.Token;
        FileError = null;
        SavingFile = true;
        try
        {
            var path = await _host.Client.DownloadBrowserFileAsync(_chatId, file, token)
                ?? throw new IOException();
            try
            {
                if (new FileInfo(path).Length != file.Length)
                    throw new InvalidDataException();
                if (!token.IsCancellationRequested)
                    await save(path, file.Name);
            }
            finally { File.Delete(path); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or NotSupportedException or ArgumentException or OperationCanceledException)
        {
            FileError = Strings.Get("FilePreviewSaveFailed");
        }
        finally { SavingFile = false; }
    }

    [RelayCommand]
    private void Press(string key)
    {
        if (CanInteract)
            Send(new RemoteBrowserInput { Action = "key", Value = key });
    }

    [RelayCommand]
    private void Navigate(string action)
    {
        if (action == "dismiss-file")
            FileError = null;
        if (CanNavigate)
            Send(new RemoteBrowserInput { Action = action });
    }

    [RelayCommand]
    private void OpenAddress()
    {
        DraftAddress = State.Address;
        AddressError = null;
        KeyboardOpen = false;
        AddressOpen = true;
    }

    [RelayCommand]
    private void Visit()
    {
        var url = DraftAddress.Trim();
        if (!url.Contains("://", StringComparison.Ordinal))
            url = "https://" + url;
        if (url.Length > 4096 || !Uri.TryCreate(url, UriKind.Absolute, out var address) ||
            address.Scheme is not ("http" or "https") || address.UserInfo.Length != 0)
        {
            AddressError = Strings.Get("LiveBrowserInvalidAddress");
            return;
        }
        if (CanNavigate)
        {
            Send(new RemoteBrowserInput { Action = "navigate", Value = address.AbsoluteUri });
            AddressOpen = false;
        }
    }

    [RelayCommand]
    private void OpenTabs()
    {
        KeyboardOpen = false;
        TabsOpen = true;
    }

    [RelayCommand] private void ActivateTab(RemoteBrowserTab tab) => ChangeTab("switch", tab.Id);
    [RelayCommand] private void CloseTab(RemoteBrowserTab tab) => ChangeTab("close", tab.Id);
    [RelayCommand] private void NewTab() => ChangeTab("new", null);

    private void ChangeTab(string action, string? id)
    {
        if (!CanManageTabs)
            return;
        TabsOpen = false;
        _newTabFrom = ShowsLikePc && action == "new" && State.Tabs.Length < RemoteBrowser.MaxTabCount ? State.TabId : null;
        Send(new RemoteBrowserInput { Action = action, Value = id });
    }

    internal void ChooseOption(int index)
    {
        if (CanInteract && index >= 0)
            Send(new RemoteBrowserInput { Action = "select", Value = index.ToString(CultureInfo.InvariantCulture) });
        OptionsOpen = false;
    }

    internal void ChooseDate(DateTime value)
    {
        if (CanInteract && DateOpen && State.Date is not null)
            Send(new RemoteBrowserInput { Action = "date", Value = value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
        DateOpen = false;
    }

    [RelayCommand]
    private void Handoff()
    {
        if (HasHandoff && !State.TakingControl)
            Send(new RemoteBrowserInput { Action = State.InControl ? "release" : "take" });
    }

    [RelayCommand] private void Close() => _close();
    [RelayCommand] private void TogglePick()
    {
        if (CanInteract && SupportsComments)
        {
            KeyboardOpen = false;
            Picking = !Picking;
        }
    }
    [RelayCommand] private void Retry()
    {
        Stop(null);
        Start();
    }

    internal bool DismissOverlay()
    {
        if (DateOpen) DateOpen = false;
        else if (OptionsOpen) OptionsOpen = false;
        else if (TabsOpen) TabsOpen = false;
        else if (AddressOpen) AddressOpen = false;
        else if (KeyboardOpen) KeyboardOpen = false;
        else if (Picking) Picking = false;
        else return false;
        return true;
    }

    public void Dispose()
    {
        _disposed = true;
        Stop(null);
    }
}
