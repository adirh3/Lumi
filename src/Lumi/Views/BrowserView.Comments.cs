using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;

namespace Lumi.Views;

public partial class BrowserView
{
    internal ChatViewModel? CommentOwner { get; init; }
    private ToggleButton? _commentToggle;
    private Control? _captureStatus;
    private TopLevel? _commentHost;
    private BrowserCommentEditor? _commentEditor;
    private (string Tab, string Url, long? Version)? _commentPage;
    private string? _commentToken;

    private void AttachComments()
    {
        if (CommentOwner is not { IsCompanionChat: false } owner || !ShowBrowserChrome || _commentToggle is not null)
            return;
        _commentToggle = this.FindControl<ToggleButton>("BrowserCommentToggle")!;
        _captureStatus = this.FindControl<Control>("BrowserCommentCapture")!;
        _commentToggle.IsVisible = true;
        owner.PendingComments.CollectionChanged += OnCommentsChanged;
        owner.ComposerDraftSubmitted += ExitCommentMode;
        _browserService!.CommentMessage += OnCommentMessage;
        _commentHost = TopLevel.GetTopLevel(this);
        _commentHost?.AddHandler(KeyDownEvent, OnCommentKey, RoutingStrategies.Tunnel);
        SyncCommentPage();
    }

    private void DetachComments()
    {
        if (_commentToggle is null)
            return;
        _commentHost?.RemoveHandler(KeyDownEvent, OnCommentKey);
        _commentHost = null;
        CommentOwner!.PendingComments.CollectionChanged -= OnCommentsChanged;
        CommentOwner.ComposerDraftSubmitted -= ExitCommentMode;
        _browserService!.CommentMessage -= OnCommentMessage;
        _commentToggle.IsVisible = false;
        _commentToggle.IsChecked = false;
        _commentToggle = null;
        ClearCommentPage();
    }

    private void OnCommentKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _commentToggle?.IsChecked == true)
        {
            e.Handled = true;
            ExitCommentMode();
        }
    }

    private void ExitCommentMode()
    {
        if (_commentToggle is null)
            return;
        _commentEditor?.Close();
        if (_commentToggle.IsChecked == true)
        {
            _commentToggle.IsChecked = false;
            RenderComments();
        }
    }

    private void OnCommentToggle(object? sender, RoutedEventArgs e)
    {
        if (_liveBrowser is { } live)
        {
            live.TogglePickCommand.Execute(null);
            return;
        }
        ShowBrowserError(null);
        RenderComments();
    }

    private void OnCommentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_commentEditor is null)
            RenderComments();
    }

    private void ClearCommentPage()
    {
        _captureStatus!.IsVisible = false;
        if (_commentPage is { } old && _commentToken is not null
            && _browserService!.Tabs.Any(tab => tab.Id == old.Tab))
            _ = RunCommentScriptAsync(_browserService, old.Tab, BrowserCommentScript.Remove);
        _commentPage = null;
        _commentToken = null;
        _commentEditor?.Close();
    }

    private void SyncCommentPage()
    {
        if (_commentToggle is null || _browserService is not { } service)
            return;
        var page = (service.ActiveTabId, service.CurrentUrl, service.CommentDocument);
        _commentToggle.IsEnabled = page.CommentDocument.HasValue && DescribeLocation(page.CurrentUrl).Kind != BrowserSiteKind.Blank;
        if (_commentPage == page)
            return;
        ClearCommentPage();
        _commentPage = page;
        RenderComments();
    }

    private void RenderComments(BrowserCommentSource? reveal = null)
    {
        _captureStatus!.IsVisible = false;
        if (_commentPage is not { Version: not null } page || _browserService is not { } service
            || _commentToggle is not { IsEnabled: true } toggle)
            return;
        var pins = CommentOwner!.PendingComments
            .Where(item => item.Comment.BrowserSource is { } source && source.TabId == page.Tab && source.Url == page.Url)
            .Select(item => BrowserCommentScript.Mark(item.Comment.BrowserSource!, item.Number)).ToArray();
        if (toggle.IsChecked != true && pins.Length == 0 && reveal is null)
        {
            if (_commentToken is not null)
                _ = RunCommentScriptAsync(service, page.Tab, BrowserCommentScript.Remove);
            _commentToken = null;
            return;
        }

        var accent = this.TryFindResource("Brush.AccentDefault", out var brush) && brush is ISolidColorBrush solid
            ? $"#{solid.Color.R:X2}{solid.Color.G:X2}{solid.Color.B:X2}" : "#3468db";
        _commentToken = Guid.NewGuid().ToString("N");
        var script = BrowserCommentScript.Install(_commentToken, page.Url, toggle.IsChecked == true, pins,
            Loc.Get("Chat_CommentEdit"), accent, reveal);
        _ = RunCommentScriptAsync(service, page.Tab, script);
    }

    private static bool IsCommentError(Exception ex) =>
        ex is InvalidOperationException or COMException or TimeoutException or OperationCanceledException
            or JsonException or NotSupportedException;

    private async Task RunCommentScriptAsync(BrowserService service, string tab, string script)
    {
        var token = _commentToken;
        try
        {
            var result = await service.RunCommentScriptAsync(tab, script);
            if (script != BrowserCommentScript.Remove && result != "true")
                throw new InvalidOperationException("The page did not accept the browser comment layer.");
        }
        catch (Exception ex) when (IsCommentError(ex))
        {
            Debug.WriteLine($"[Browser] Comment layer failed: {ex.Message}");
            if (_browserService == service && _commentToken == token && script != BrowserCommentScript.Remove)
            {
                _commentToggle!.IsChecked = false;
                ShowBrowserError(Loc.Get("Browser_CommentUnavailable"));
            }
        }
    }

    internal async Task RevealCommentAsync(BrowserCommentSource source)
    {
        if (_browserService is not { } service)
            return;
        _commentEditor?.Dismiss();
        if (service.Tabs.Any(tab => tab.Id == source.TabId && tab.Url == source.Url))
        {
            if (service.ActiveTabId != source.TabId)
                await RunTabActionAsync("switch", source.TabId);
            if (_browserService != service)
                return;
            SyncCommentPage();
            if (_commentPage is { } current && current.Tab == source.TabId && current.Url == source.Url)
            {
                RenderComments(source);
                return;
            }
        }
        ShowBrowserError(Loc.Get("Browser_CommentUnavailable"));
    }

    private void OnCommentMessage(string text) => Dispatcher.UIThread.Post(() => HandleCommentAsync(text));

    private async void HandleCommentAsync(string text)
    {
        if (_commentToken is not { } token || _commentPage is not { } page || _browserService is not { } service
            || !IsEffectivelyVisible || TopLevel.GetTopLevel(this) is not Window window
            || _cookieOnboardingOverlay?.IsVisible == true || text.Length > 16384)
            return;
        var prefix = BrowserCommentScript.Prefix + token + ":";
        if (!text.StartsWith(prefix, StringComparison.Ordinal) || !IsCurrent())
            return;

        bool IsCurrent() => _commentToken == token && _browserService == service && service.ActiveTabId == page.Tab
            && service.CurrentUrl == page.Url && service.CommentDocument == page.Version;

        try
        {
            var pick = JsonSerializer.Deserialize(text.AsSpan(prefix.Length), BrowserCommentJson.Default.BrowserCommentSelection);
            if (pick?.Action == "exit")
            {
                ExitCommentMode();
                return;
            }
            if (_commentEditor is not null)
                return;
            if (pick is not { IsVisible: true })
            {
                RenderComments();
                return;
            }
            PendingCommentItem? item = null;
            BrowserCommentSource source;
            string quote;
            if (pick.Action == "edit")
            {
                item = CommentOwner!.PendingComments.FirstOrDefault(i => i.Number == pick.Number);
                if (item?.Comment.BrowserSource is not { } existing || existing.TabId != page.Tab || existing.Url != page.Url)
                    return;
                source = existing;
                quote = item.Comment.Quote;
            }
            else
            {
                if (_commentToggle?.IsChecked != true)
                    return;
                var title = MessageReplyFormatter.NormalizeQuote(service.CurrentTitle, 240);
                string? crop = null;
                if (pick.Action == "region")
                {
                    _captureStatus!.IsVisible = true;
                    var shot = await service.CaptureScreenshotAsync(page.Tab);
                    crop = await Task.Run(() => pick.Crop(shot));
                    if (!IsCurrent())
                        return;
                    quote = $"{pick.Width:0} × {pick.Height:0} · {(title.Length > 0 ? title : DescribeLocation(page.Url).Host)}";
                }
                else if (pick.Action == "element" && !string.IsNullOrWhiteSpace(pick.Selector)
                    && !string.IsNullOrWhiteSpace(pick.Quote))
                    quote = MessageReplyFormatter.NormalizeQuote(pick.Quote, 1000);
                else
                    throw new InvalidOperationException("Invalid browser selection.");

                source = new BrowserCommentSource(page.Tab, page.Url, title, pick.Selector,
                    pick.X + pick.ScrollX, pick.Y + pick.ScrollY, pick.Width, pick.Height, crop) { Anchor = pick.Target };
                item = CommentOwner!.FindBrowserComment(source);
                if (crop is not null)
                {
                    var mark = JsonSerializer.Serialize(BrowserCommentScript.Mark(source, 0), BrowserCommentJson.Default.BrowserCommentMark);
                    var shown = await service.RunCommentScriptAsync(page.Tab, FormattableString.Invariant(
                        $"innerWidth === {pick.ViewportWidth} && innerHeight === {pick.ViewportHeight} && scrollX === {pick.ScrollX} && scrollY === {pick.ScrollY} && window.__lumiComments?.show({mark})"));
                    if (!IsCurrent()) return;
                    if (shown != "true") throw new InvalidOperationException("The page moved during capture.");
                    _captureStatus!.IsVisible = false;
                }
            }

            if (CalculateNativeWebViewLayout(window) is not { } layout)
                throw new InvalidOperationException("No browser viewport.");
            var origin = window.PointToScreen(default);
            var editor = _commentEditor = new BrowserCommentEditor();
            editor.Closed += (_, _) =>
            {
                if (!IsCurrent())
                {
                    _commentEditor = null;
                    return;
                }
                if (editor.ExitMode)
                    _commentToggle!.IsChecked = false;
                if (editor.Remove && item is not null)
                    CommentOwner!.RemoveComment(item);
                else if (editor.SubmittedText is { } note)
                {
                    if (item is null)
                        CommentOwner!.AddBrowserComment(source, quote, note);
                    else
                        CommentOwner!.UpdateComment(item, note);
                }
                _commentEditor = null;
                RenderComments();
            };
            editor.ShowAt(window, new PixelRect(origin.X + layout.X, origin.Y + layout.Y, layout.Width, layout.Height),
                pick.Anchor, item?.Text);
        }
        catch (Exception ex) when (IsCommentError(ex))
        {
            Debug.WriteLine($"[Browser] Comment selection failed: {ex.Message}");
            if (_commentToken == token)
            {
                ShowBrowserError(Loc.Get("Browser_CommentUnavailable"));
                RenderComments();
            }
        }
    }
}
