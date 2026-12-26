using System.ComponentModel;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Lumi.Services;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class X11ClipboardTests
{
    [Theory]
    [InlineData("wayland", true)]
    [InlineData("WAYLAND", true)]
    [InlineData("x11", false)]
    [InlineData(null, false)]
    public void SessionDetection_LeavesOtherSessionsUnchanged(string? session, bool expected)
        => Assert.Equal(expected, X11Clipboard.IsWaylandSession(session));

    [Theory]
    [InlineData(1)]
    [InlineData(20000)]
    public async Task Capture_PreservesUnicodeAndRichFormatsWithoutLegacyTextTargets(int repetitions)
    {
        var text = string.Concat(Enumerable.Repeat("\u2014 \u201ccurly\u201d \u05e9\u05dc\u05d5\u05dd \u4e2d\u6587 \ud83d\ude80\r\n", repetitions));
        var html = $"<p>{text}</p>";
        const string context = "{\"sources\":[{\"title\":\"Unicode source\"}]}";
        byte[] binary = [0, 128, 255, 10, 0];
        using var data = new DataTransfer();
        var item = new DataTransferItem();
        item.SetText(text);
        item.Set(DataFormat.CreateStringPlatformFormat("text/html"), html);
        item.Set(DataFormat.CreateStringPlatformFormat("text/markdown"), text);
        item.Set(DataFormat.CreateStringApplicationFormat("lumi-chat-context-v1"), context);
        item.Set(DataFormat.CreateBytesPlatformFormat("application/lumi-test"), binary);
        data.Add(item);

        var received = await X11Clipboard.CaptureAsync(data);

        Assert.Equal(7, received.Count);
        Assert.Equal(Encoding.UTF8.GetBytes(text), received["UTF8_STRING"]);
        Assert.Equal(Encoding.UTF8.GetBytes(text), received["text/plain;charset=utf-8"]);
        Assert.Equal(Encoding.UTF8.GetBytes(text), received["text/plain"]);
        Assert.Equal(Encoding.UTF8.GetBytes(html), received["text/html"]);
        Assert.Equal(Encoding.UTF8.GetBytes(text), received["text/markdown"]);
        Assert.Equal(Encoding.UTF8.GetBytes(context), received["application/avn-fmt.lumi-chat-context-v1"]);
        Assert.Equal(binary, received["application/lumi-test"]);
        Assert.DoesNotContain("STRING", received.Keys);
        Assert.DoesNotContain("COMPOUND_TEXT", received.Keys);
        binary[0] = 99;
        Assert.Equal(0, received["application/lumi-test"][0]);
    }

    [Fact]
    public async Task Capture_PreservesEveryFileAlongsideText()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var paths = new[] { Path.Combine(TestProfile.Root, "first file.txt"), Path.Combine(TestProfile.Root, "\u4e2d.txt") };
            var window = new Window();
            using var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText("Two attachments"));
            foreach (var path in paths)
            {
                await File.WriteAllTextAsync(path, "clipboard fixture");
                var file = await window.StorageProvider.TryGetFileFromPathAsync(path);
                Assert.NotNull(file);
                data.Add(DataTransferItem.Create(DataFormat.File, file));
            }

            var captured = await X11Clipboard.CaptureAsync(data);

            Assert.Equal("Two attachments", Encoding.UTF8.GetString(captured["text/plain"]));
            Assert.Equal(string.Concat(paths.Select(path => new Uri(path).AbsoluteUri + "\r\n")),
                Encoding.UTF8.GetString(captured["text/uri-list"]));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task InProcessOnlyData_UsesAvaloniaClipboard()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var fallback = new Window().Clipboard;
            Assert.NotNull(fallback);
            var clipboard = new X11Clipboard(fallback);
            var format = DataFormat.CreateInProcessFormat<object>("clipboard-test");
            var value = new object();
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(format, value));

            await clipboard.SetDataAsync(data);

            using var received = await clipboard.TryGetDataAsync();
            Assert.NotNull(received);
            Assert.Same(value, await received.TryGetValueAsync(format));
            await fallback.ClearAsync();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MixedData_OrdinaryReadsRetainLocalValuesWithoutDisposingTheOwner()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var fallback = new Window().Clipboard!;
            var owned = true;
            var clipboard = new X11Clipboard(fallback, _ => Task.FromResult(owned),
                () => Task.FromResult(true));
            var format = DataFormat.CreateInProcessFormat<object>("clipboard-mixed-test");
            var value = new object();
            var source = new DataTransfer();
            var item = DataTransferItem.CreateText("Mixed \u2014 text");
            item.Set(format, value);
            source.Add(item);
            var tracked = new TrackedTransfer(source);
            await fallback.SetTextAsync("Mixed \u2014 text");
            await clipboard.SetDataAsync(tracked);

            for (var i = 0; i < 2; i++)
            {
                using var received = await clipboard.TryGetDataAsync();
                Assert.NotNull(received);
                Assert.Equal("Mixed \u2014 text", await received.TryGetTextAsync());
                Assert.Same(value, await received.TryGetValueAsync(format));
            }
            Assert.Equal(0, tracked.Disposals);
            Assert.Same(tracked, await clipboard.TryGetInProcessDataAsync());

            owned = false;
            await fallback.SetTextAsync("External copy");
            using var external = await clipboard.TryGetDataAsync();
            Assert.NotNull(external);
            Assert.Equal("External copy", await external.TryGetTextAsync());
            Assert.DoesNotContain(format, external.Formats);
            Assert.NotSame(tracked, await clipboard.TryGetInProcessDataAsync());
            await fallback.ClearAsync();
            tracked.Dispose();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task GtkInitializationFailure_UsesAvaloniaForCopiesReadsFlushAndClear()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var fallback = new Window().Clipboard!;
            var attempts = 0;
            var clipboard = new X11Clipboard(fallback,
                _ => throw new InvalidOperationException("GTK must not be called after initialization fails."),
                () => X11Clipboard.InitializeGtkAsync(() =>
                {
                    attempts++;
                    throw new Win32Exception("Unable to initialize GTK");
                }));
            var format = DataFormat.CreateInProcessFormat<object>("clipboard-fallback-test");
            var value = new object();
            for (var i = 0; i < 2; i++)
            {
                var data = new DataTransfer();
                var item = DataTransferItem.CreateText($"Fallback \u2014 {i}");
                item.Set(DataFormat.CreateStringPlatformFormat("text/html"), "<p>Fallback</p>");
                item.Set(format, value);
                data.Add(item);

                await clipboard.SetDataAsync(data);

                using var received = await clipboard.TryGetDataAsync();
                Assert.NotNull(received);
                Assert.Equal($"Fallback \u2014 {i}", await received.TryGetTextAsync());
                Assert.Equal("<p>Fallback</p>",
                    await received.TryGetValueAsync(DataFormat.CreateStringPlatformFormat("text/html")));
                Assert.Same(value, await received.TryGetValueAsync(format));
                Assert.Same(data, await clipboard.TryGetInProcessDataAsync());
                await clipboard.FlushAsync();
                await clipboard.SetDataAsync(null);
                Assert.Null(await clipboard.TryGetTextAsync());
            }
            Assert.Equal(1, attempts);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GtkInitialization_ReturnsAvailabilityAndRestoresWaylandEnvironment(bool fail)
    {
        var original = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        try
        {
            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", "lumi-test-display");
            var available = await X11Clipboard.InitializeGtkAsync(() =>
            {
                Environment.SetEnvironmentVariable("WAYLAND_DISPLAY",
                    "/proc/fake-display-to-prevent-wayland-initialization-by-gtk3");
                return fail ? Task.FromException(new Win32Exception("Unable to initialize GTK")) : Task.CompletedTask;
            });
            Assert.Equal(!fail, available);
            Assert.Equal("lumi-test-display", Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        }
        finally { Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", original); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GtkInitialization_RestoresWaylandEnvironmentEvenOnFailure(bool fail)
    {
        var original = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        try
        {
            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", "lumi-test-display");
            var initialization = X11Clipboard.InitializeGtkAsync(() =>
            {
                Environment.SetEnvironmentVariable("WAYLAND_DISPLAY",
                    "/proc/fake-display-to-prevent-wayland-initialization-by-gtk3");
                return fail ? Task.FromException(new IOException("GTK initialization failed")) : Task.CompletedTask;
            });
            if (fail)
                await Assert.ThrowsAsync<IOException>(() => initialization);
            else
                await initialization;
            Assert.Equal("lumi-test-display", Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        }
        finally { Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", original); }
    }

    private sealed class TrackedTransfer(IAsyncDataTransfer data) : IAsyncDataTransfer
    {
        public int Disposals { get; private set; }
        public IReadOnlyList<DataFormat> Formats => data.Formats;
        public IReadOnlyList<IAsyncDataTransferItem> Items => data.Items;
        public void Dispose()
        {
            Disposals++;
            data.Dispose();
        }
    }

    [Fact]
    public async Task Reads_PreserveAvaloniaClipboardBehavior()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var fallback = new Window().Clipboard;
            Assert.NotNull(fallback);
            var clipboard = new X11Clipboard(fallback);
            using var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText("Existing clipboard data"));
            await fallback.SetDataAsync(data);

            Assert.Equal("Existing clipboard data", await clipboard.TryGetTextAsync());
        }, CancellationToken.None);
    }
}
