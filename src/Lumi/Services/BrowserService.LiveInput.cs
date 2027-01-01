#if WINDOWS
using System.Globalization;
using System.Text.Json;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Microsoft.Web.WebView2.Core;

namespace Lumi.Services;

public sealed partial class BrowserService
{
    // Only explicitly selected excerpts outlive a stream. Keep the crop here, not on the wire or in a phone backup.
    private sealed record MobilePick(Guid Id, string DeviceId, DateTimeOffset PairedAt, MessageComment Comment);
    private readonly Queue<MobilePick> _mobilePicks = [];

    internal MessageComment? ResolveMobilePick(Guid id, RemotePairedDevice device) =>
        !device.AllowLiveBrowser ? null : _mobilePicks.FirstOrDefault(p => p.Id == id &&
            p.DeviceId == device.DeviceId && p.PairedAt == device.PairedAt)?.Comment.Clone();

    internal sealed partial class LiveView
    {
        private bool _dragging;
        private bool _pickingFile;

        private bool Current(RemoteBrowserInput input) =>
            !IsEnding && _state.Epoch == input.Epoch && _state.TabId == input.TabId &&
            _target is { } target && ReferenceEquals(target.Tab, _owner._activeTab) &&
            !target.Tab._isDisposed && target.Tab._documentVersion == target.Document;

        internal async Task HandleAsync(RemoteBrowserInput input)
        {
            if (IsEnding || _owner._isDisposed)
                return;
            if (input.Action == "picking")
            {
                _pickingFile = true;
                _capture?.Cancel();
                return;
            }
            if (input.Action == "picked")
            {
                if (_pickingFile)
                {
                    _pickingFile = false;
                    Sync(resumeCapture: true);
                }
                return;
            }
            if (input.Action == "size")
            {
                if (input.X is < 1 or > 10000 || input.Y is < 1 or > 10000)
                    throw new InvalidDataException("Invalid viewport.");
                var size = new System.Drawing.Size((int)Math.Clamp(input.X, 280, 1600), (int)Math.Clamp(input.Y, 180, 1600));
                if (_deviceSize != size)
                {
                    _deviceSize = size;
                    _owner.ApplyTabPresentation();
                }
                return;
            }

            Sync();
            if (!Current(input) || _pickingFile)
                return;
            if (input.Action is "take" or "release")
            {
                if (input.Action == "take" && _state.Watching)
                    _control ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                else if (input.Action == "release")
                    ReleaseControl();
                _owner.ApplyTabPresentation();
                return;
            }
            if (Watching || _target is not { Page: { } page } target)
                return;

            if (input.Action is "switch" or "close" or "new")
            {
                if (input.Action == "new" ? _owner.Tabs.Count < RemoteBrowser.MaxTabCount
                    : _state.Tabs.Any(t => t.Id == input.Value))
                    await _owner.ManageTabsAsync(input.Action, input.Value);
                return;
            }
            if (input.Action == "navigate")
            {
                if (input.Value is { Length: > 0 and <= 4096 } url && IsWebPage(url))
                    page.Navigate(url);
                else
                    throw new InvalidDataException("Invalid web address.");
                return;
            }
            if (input.Action == "back" && page.CanGoBack) { page.GoBack(); return; }
            if (input.Action == "forward" && page.CanGoForward) { page.GoForward(); return; }
            if (input.Action == "reload") { page.Reload(); return; }
            if (input.Action == "fit" && !_owner._panelVisible)
            {
                _desktopSize = !_desktopSize;
                _owner.ApplyTabPresentation();
                return;
            }
            if (_ready != input.Epoch || !target.Visible || target.Loading || target.NeedsDesktop || !CanDisplay(target.Source) ||
                input.X is < 0 or > 1 || input.Y is < 0 or > 1)
                return;

            // Interception affects the whole tab, including clicks made on the PC. Only enable it
            // while dispatching a phone gesture that can open a chooser.
            var canPick = input.Action is "tap" or "down" or "up" || input is { Action: "key", Value: "Enter" };
            try
            {
                if (canPick)
                    await page.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", """{"enabled":true}""")
                        .WaitAsync(TimeSpan.FromSeconds(3));
                if (Current(input) && !Watching)
                    await DispatchInputAsync(input, target, page);
            }
            finally
            {
                if (canPick)
                    await CleanupAsync(page, "Page.setInterceptFileChooserDialog", """{"enabled":false}""");
            }
        }

        private async Task DispatchInputAsync(RemoteBrowserInput input, Target target, CoreWebView2 page)
        {
            var width = target.Size.Width / target.Scale;
            var height = target.Size.Height / target.Scale;
            var x = Math.Min(input.X * width, width - 1);
            var y = Math.Min(input.Y * height, height - 1);
            var point = FormattableString.Invariant($"\"x\":{x},\"y\":{y}");
            async Task Dispatch(string method, string arguments)
            {
                if (Current(input) && !Watching)
                    await page.CallDevToolsProtocolMethodAsync(method, arguments).WaitAsync(TimeSpan.FromSeconds(3), _lifetime);
            }
            Task Mouse(string type, bool pressed) => Dispatch("Input.dispatchMouseEvent",
                $$"""{"type":"{{type}}",{{point}},"button":"left","buttons":{{(pressed ? 1 : 0)}},"clickCount":1}""");

            switch (input.Action)
            {
                case "comment" when !_chat.IsCompanion && IsWebPage(target.Source) &&
                    input.Dx >= 0 && input.Dy >= 0 && input.X + input.Dx <= 1 && input.Y + input.Dy <= 1:
                    await PickAsync(input, target);
                    break;
                case "dismiss-file":
                    if (_state.FileField.HasValue)
                        Publish(_state with { FileField = null });
                    else
                    {
                        ForgetDownload(_state.TabId);
                        Sync();
                    }
                    break;
                case "tap":
                    // Native pickers are outside the captured surface. Let the phone present one instead.
                    var picker = await page.ExecuteScriptAsync(FormattableString.Invariant($$"""
                        (() => {
                            const element = document.elementFromPoint({{x}},{{y}});
                            const target = element?.closest('label')?.control ?? element;
                            if (!target || target.matches(':disabled')) return null;
                            if (target instanceof HTMLSelectElement && !target.multiple && target.options.length) {
                                target.focus({preventScroll:true});
                                const labels = [];
                                let size = 0;
                                for (const option of target.options) {
                                    const label = option.label.slice(0,120);
                                    size += label.length + 3;
                                    if (size > {{RemoteBrowser.MaxStateBytes}}) return [];
                                    labels.push(label);
                                }
                                return labels;
                            }
                            if (target instanceof HTMLInputElement && target.type === 'date' && !target.readOnly) {
                                target.focus({preventScroll:true});
                                return {value:target.value, min:target.min.slice(0,11), max:target.max.slice(0,11)};
                            }
                            return null;
                        })()
                        """)).WaitAsync(TimeSpan.FromSeconds(3), _lifetime);
                    if (!Current(input) || Watching)
                        return;
                    if (picker != "null")
                    {
                        using var result = JsonDocument.Parse(picker);
                        var field = result.RootElement;
                        if (field.ValueKind == JsonValueKind.Array)
                            Publish(_state with { Editor = "select", Date = null, Options = field.EnumerateArray()
                                .Select(item => item.GetString() ?? "").ToArray() });
                        else
                        {
                            DateOnly? Date(string key) => field.TryGetProperty(key, out var value) &&
                                DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                    DateTimeStyles.None, out var date) ? date : null;
                            Publish(_state with { Editor = "date", Options = null,
                                Date = new RemoteBrowserDate(Date("value"), Date("min"), Date("max")) });
                        }
                        return;
                    }
                    if (_device.IsComputer)
                    {
                        await Mouse("mousePressed", true);
                        await Mouse("mouseReleased", false);
                    }
                    else
                    {
                        await Dispatch("Input.dispatchTouchEvent", "{\"type\":\"touchStart\",\"touchPoints\":[{" + point + ",\"id\":1}]}");
                        await Dispatch("Input.dispatchTouchEvent", """{"type":"touchEnd","touchPoints":[]}""");
                    }
                    await UpdateEditorAsync(input);
                    break;
                case "select" when _state.Options is { } items && int.TryParse(input.Value, CultureInfo.InvariantCulture, out var index)
                    && index >= 0 && index < items.Length:
                    await page.ExecuteScriptAsync($$"""
                        (() => {
                            const field = document.activeElement, option = field?.options?.[{{index}}];
                            if (!(field instanceof HTMLSelectElement) || field.disabled || !option || option.matches(':disabled') ||
                                option.label.slice(0,120) !== {{JsonQuote(items[index])}}) return;
                            field.selectedIndex = {{index}};
                            field.dispatchEvent(new Event('input',{bubbles:true}));
                            field.dispatchEvent(new Event('change',{bubbles:true}));
                        })()
                        """).WaitAsync(TimeSpan.FromSeconds(3), _lifetime);
                    if (Current(input))
                        Publish(_state with { Options = null, Editor = null });
                    break;
                case "date" when _state.Date is not null && DateOnly.TryParseExact(input.Value, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date):
                    await page.ExecuteScriptAsync(FormattableString.Invariant($$"""
                        (() => {
                            const field = document.activeElement;
                            if (!(field instanceof HTMLInputElement) || field.type !== 'date' ||
                                field.matches(':disabled') || field.readOnly) return;
                            const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set;
                            set.call(field,'{{date:yyyy-MM-dd}}');
                            field.dispatchEvent(new Event('input',{bubbles:true}));
                            field.dispatchEvent(new Event('change',{bubbles:true}));
                        })()
                        """)).WaitAsync(TimeSpan.FromSeconds(3), _lifetime);
                    if (Current(input))
                        Publish(_state with { Date = null, Editor = null });
                    break;
                case "scroll":
                    var dx = Math.Clamp(input.Dx, -2, 2) * width;
                    var dy = Math.Clamp(input.Dy, -2, 2) * height;
                    await Dispatch("Input.dispatchMouseEvent",
                        FormattableString.Invariant($$"""{"type":"mouseWheel",{{point}},"deltaX":{{dx}},"deltaY":{{dy}}}"""));
                    break;
                case "move" when _device.IsComputer && !_dragging:
                    await Dispatch("Input.dispatchMouseEvent", $$"""{"type":"mouseMoved",{{point}}}""");
                    break;
                case "down" or "move" or "up":
                    if (!_dragging && input.Action != "down")
                        return;
                    _dragging = input.Action != "up";
                    var type = input.Action switch { "down" => "mousePressed", "up" => "mouseReleased", _ => "mouseMoved" };
                    await Mouse(type, _dragging);
                    if (_device.IsComputer && input.Action == "up")
                        await UpdateEditorAsync(input);
                    break;
                case "text" when input.Value is { Length: > 0 and <= 4096 } text:
                    await Dispatch("Input.insertText", "{\"text\":" + JsonQuote(text) + "}");
                    break;
                case "key":
                    var code = input.Value switch
                    {
                        "Enter" => 13, "Backspace" => 8, "Escape" => 27, "Tab" => 9, "Delete" => 46,
                        "ArrowLeft" => 37, "ArrowUp" => 38, "ArrowRight" => 39, "ArrowDown" => 40,
                        _ => throw new InvalidDataException("Invalid key.")
                    };
                    var key = $"\"key\":\"{input.Value}\",\"code\":\"{input.Value}\",\"windowsVirtualKeyCode\":{code}";
                    await Dispatch("Input.dispatchKeyEvent", "{\"type\":\"rawKeyDown\"," + key + "}");
                    if (code == 13)
                        await Dispatch("Input.dispatchKeyEvent", "{\"type\":\"char\",\"text\":\"\\r\"," + key + "}");
                    await Dispatch("Input.dispatchKeyEvent", "{\"type\":\"keyUp\"," + key + "}");
                    if (code is 9 or 13 or 27)
                        await UpdateEditorAsync(input);
                    break;
                default:
                    throw new InvalidDataException("Invalid live browser action.");
            }
        }

        private async Task PickAsync(RemoteBrowserInput input, Target target)
        {
            var json = await target.Page!.ExecuteScriptAsync(BrowserCommentScript.Pick(input.X, input.Y, input.Dx, input.Dy))
                .WaitAsync(TimeSpan.FromSeconds(3), _lifetime);
            if (!Current(input))
                return;
            if (json.Length > 16384 || JsonSerializer.Deserialize(json, BrowserCommentJson.Default.BrowserCommentSelection)
                is not { IsVisible: true } pick)
            {
                Publish(_state with { Error = "selection" });
                return;
            }

            var title = MessageReplyFormatter.NormalizeQuote(_owner.CurrentTitle, 240);
            string? crop = null;
            if (pick.Action == "region")
            {
                var shot = await _owner.CaptureScreenshotAsync(input.TabId);
                crop = await Task.Run(() => pick.Crop(shot), _lifetime);
                if (!Current(input))
                    return;
                var unchanged = await target.Page.ExecuteScriptAsync(FormattableString.Invariant(
                    $"innerWidth === {pick.ViewportWidth} && innerHeight === {pick.ViewportHeight} && scrollX === {pick.ScrollX} && scrollY === {pick.ScrollY}"));
                if (unchanged != "true" || !Current(input))
                {
                    Publish(_state with { Error = "selection" });
                    return;
                }
            }
            var quote = crop is not null ? $"{pick.Width:0} × {pick.Height:0} · {title}"
                : MessageReplyFormatter.NormalizeQuote(pick.Quote, 1000);
            var id = Guid.NewGuid();
            var comment = new MessageComment
            {
                Quote = quote,
                BrowserSource = new BrowserCommentSource(target.Tab.TabId, target.Source, title, pick.Selector,
                    pick.X + pick.ScrollX, pick.Y + pick.ScrollY, pick.Width, pick.Height, crop)
            };
            var picks = _owner._mobilePicks;
            picks.Enqueue(new MobilePick(id, _device.DeviceId, _device.PairedAt, comment));
            while (picks.Count > RemoteProtocol.MobileCommentCountLimit ||
                   picks.Sum(p => p.Comment.BrowserSource?.CropBase64?.Length ?? 0) > 8 * 1024 * 1024)
                picks.Dequeue();
            Publish(_state with { Selection = new RemoteBrowserSelection(id, quote) });
        }

        private async Task UpdateEditorAsync(RemoteBrowserInput input)
        {
            if (!Current(input) || _target?.Page is not { } page)
                return;
            var kind = await page.ExecuteScriptAsync("""
                (() => {
                    const e = document.activeElement;
                    if (e?.isContentEditable || e instanceof HTMLTextAreaElement) return 'text';
                    if (!(e instanceof HTMLInputElement) || e.readOnly || e.disabled) return null;
                    if (e.type === 'password') return 'password';
                    return ['text','email','number','search','tel','url'].includes(e.type) ? 'text' : null;
                })()
                """).WaitAsync(TimeSpan.FromSeconds(3), _lifetime);
            if (Current(input))
                Publish(_state with { Editor = kind switch { "\"password\"" => "password", "\"text\"" => "text", _ => null },
                    Options = null, Date = null });
        }
    }
}
#endif
