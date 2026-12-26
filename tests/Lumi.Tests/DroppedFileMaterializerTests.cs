using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views;
using Xunit;

namespace Lumi.Tests;

public sealed class DroppedFileMaterializerTests
{
    [Theory]
    [InlineData("RE: Q4/Q5: Budget?.msg", "RE_ Q4_Q5_ Budget_.msg")]
    [InlineData(@"..\..\evil.msg", ".._.._evil.msg")]
    [InlineData("folder/sub/Report.eml", "folder_sub_Report.eml")]
    [InlineData("CON.msg", "_CON.msg")]
    [InlineData("trailing dots...   ", "trailing dots")]
    [InlineData("", "attachment")]
    [InlineData("...", "attachment")]
    public void SanitizeFileName_CleansUntrustedDescriptorNames(string raw, string expected)
    {
        var actual = DroppedFileMaterializer.SanitizeFileName(raw);
        Assert.Equal(expected, actual);
        Assert.Equal(actual, Path.GetFileName(actual));
    }

    [Fact]
    public void SanitizeFileName_CapsLongSubjectWhilePreservingExtension()
    {
        var longSubject = new string('a', 240) + ".msg";
        var sanitized = DroppedFileMaterializer.SanitizeFileName(longSubject);

        Assert.EndsWith(".msg", sanitized, StringComparison.Ordinal);
        Assert.True(sanitized.Length <= 124, $"Expected capped filename length <= 124, got {sanitized.Length}.");
    }

    [Fact]
    public async Task CollectDrop_MaterializesVirtualStorageFiles_DisposesThem_AndKeepsLocalFilesDirect()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var existingLocalPath = Path.Combine(tempRoot, "local.txt");
            await File.WriteAllTextAsync(existingLocalPath, "local-data");

            var localItem = FakeStorageFileProxy.Create("local.txt", new Uri(existingLocalPath), "local-data"u8.ToArray(), out var localState);
            var virtualOne = FakeStorageFileProxy.Create("RE: Update.eml", new Uri("virtual-file:///RE%3A%20Update.eml"), "email-one"u8.ToArray(), out var virtualOneState);
            var virtualDup = FakeStorageFileProxy.Create("RE: Update.eml", new Uri("virtual-file:///RE%3A%20Update.eml"), "email-two"u8.ToArray(), out var virtualDupState);

            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(localItem));
            transfer.Add(DataTransferItem.CreateFile(virtualOne));
            transfer.Add(DataTransferItem.CreateFile(virtualDup));

            var dropBase = Path.Combine(tempRoot, "drops");
            var collected = DroppedFileMaterializer.CollectDrop(transfer, dropBase);

            Assert.Single(collected.LocalPaths, existingLocalPath);
            Assert.Equal(2, collected.VirtualFiles.Count);
            Assert.Null(collected.AsyncFallback);

            var materialized = await DroppedFileMaterializer.MaterializeStorageFilesAsync(collected.VirtualFiles, dropBase);

            Assert.Equal(2, materialized.Count);
            Assert.Equal("RE_ Update.eml", Path.GetFileName(materialized[0]));
            Assert.Equal("RE_ Update (2).eml", Path.GetFileName(materialized[1]));
            Assert.Equal("email-one", await File.ReadAllTextAsync(materialized[0]));
            Assert.Equal("email-two", await File.ReadAllTextAsync(materialized[1]));
            Assert.True(virtualOneState.Disposed);
            Assert.True(virtualDupState.Disposed);
            Assert.False(localState.Disposed);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task MaterializeStorageFilesAsync_CleansEmptyDropDirectoryWhenAllReadsFail()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var dropBase = Path.Combine(tempRoot, "drops");
            var failing = FakeStorageFileProxy.Create("broken.eml", new Uri("virtual-file:///broken.eml"), content: null, out var failingState, throwOnOpen: true);

            var materialized = await DroppedFileMaterializer.MaterializeStorageFilesAsync([failing], dropBase);

            Assert.Empty(materialized);
            Assert.True(failingState.Disposed);
            Assert.True(!Directory.Exists(dropBase) || Directory.GetFileSystemEntries(dropBase).Length == 0);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task MaterializeStorageFilesAsync_PreCancelledToken_StillDisposesAllVirtualFiles()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var dropBase = Path.Combine(tempRoot, "drops");
            var first = FakeStorageFileProxy.Create("one.eml", new Uri("virtual-file:///one.eml"), "a"u8.ToArray(), out var firstState);
            var second = FakeStorageFileProxy.Create("two.eml", new Uri("virtual-file:///two.eml"), "b"u8.ToArray(), out var secondState);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => DroppedFileMaterializer.MaterializeStorageFilesAsync([first, second], dropBase, cts.Token));

            Assert.True(firstState.Disposed);
            Assert.True(secondState.Disposed);
            Assert.False(Directory.Exists(dropBase));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task MaterializeStorageFilesAsync_PartialStreamFailure_DeletesTruncatedFileAndKeepsSibling()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var dropBase = Path.Combine(tempRoot, "drops");
            var good = FakeStorageFileProxy.Create("good.eml", new Uri("virtual-file:///good.eml"), "valid-body"u8.ToArray(), out var goodState);
            var partial = FakeStorageFileProxy.Create(
                "truncated.eml",
                new Uri("virtual-file:///truncated.eml"),
                content: "partial-bytes"u8.ToArray(),
                out var partialState,
                throwMidStream: true);

            var materialized = await DroppedFileMaterializer.MaterializeStorageFilesAsync([good, partial], dropBase);

            var survivingPath = Assert.Single(materialized);
            Assert.Equal("good.eml", Path.GetFileName(survivingPath));
            Assert.True(goodState.Disposed);
            Assert.True(partialState.Disposed);

            var dropDir = Path.GetDirectoryName(survivingPath)!;
            Assert.Single(Directory.GetFiles(dropDir));
            Assert.False(File.Exists(Path.Combine(dropDir, "truncated.eml")));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

#if WINDOWS
    [Fact]
    [SupportedOSPlatform("windows")]
    public unsafe void FileDescriptorW_MatchesWin32StructSize()
    {
        Assert.Equal(592, sizeof(DroppedFileMaterializer.FILEDESCRIPTORW));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ClassicOutlookStorageDrop_MaterializesMultipleMsgCompoundFiles()
    {
        RunOnStaThread(() =>
        {
            var tempRoot = CreateTempDirectory();
            var dropBase = Path.Combine(tempRoot, "drops");
            try
            {
                using var fakeOutlook = new FakeClassicOutlookDataObject(
                    ("RE: Q4/Budget: Plan?.msg", "Subject: Q4 Budget\r\nBody one"),
                    ("RE: Q4/Budget: Plan?.msg", "Subject: Q4 Budget\r\nBody two"));

                var collected = DroppedFileMaterializer.TryCollectFromNativeDataObject(fakeOutlook.DataObjectPtr, dropBase);

                Assert.Empty(collected.VirtualFiles);
                Assert.Null(collected.AsyncFallback);
                Assert.Equal(2, collected.LocalPaths.Count);
                Assert.Equal("RE_ Q4_Budget_ Plan_.msg", Path.GetFileName(collected.LocalPaths[0]));
                Assert.Equal("RE_ Q4_Budget_ Plan_ (2).msg", Path.GetFileName(collected.LocalPaths[1]));

                Assert.Equal("Subject: Q4 Budget\r\nBody one", ReadCompoundFileStreamText(collected.LocalPaths[0], "Payload"));
                Assert.Equal("Subject: Q4 Budget\r\nBody two", ReadCompoundFileStreamText(collected.LocalPaths[1], "Payload"));
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void VirtualHGlobalDrop_ClampsToDescriptorFileSize()
    {
        RunOnStaThread(() =>
        {
            var tempRoot = CreateTempDirectory();
            var dropBase = Path.Combine(tempRoot, "drops");
            try
            {
                var payload = "hello-email-attachment"u8.ToArray();
                using var fakeHGlobal = new FakeHGlobalVirtualFileDataObject("notes.txt", payload, paddingBytes: 64);

                var collected = DroppedFileMaterializer.TryCollectFromNativeDataObject(fakeHGlobal.DataObjectPtr, dropBase);

                Assert.Single(collected.LocalPaths);
                Assert.Equal("notes.txt", Path.GetFileName(collected.LocalPaths[0]));
                Assert.Equal(payload, File.ReadAllBytes(collected.LocalPaths[0]));
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void NewOutlookAsyncHDrop_StartsAsyncOperation_CopiesEml_AndCallsEndOperation()
    {
        RunOnStaThread(() =>
        {
            var tempRoot = CreateTempDirectory();
            var dropBase = Path.Combine(tempRoot, "drops");
            var sourceDir = Path.Combine(tempRoot, "chrome_drag_sim");
            Directory.CreateDirectory(sourceDir);
            try
            {
                var sourceEml = Path.Combine(sourceDir, "Project Status.eml");
                const string emlBody = "From: yariv@example.com\r\nSubject: Project Status\r\n\r\nHello Lumi";

                using var fakeNewOutlook = new FakeNewOutlookAsyncDataObject(sourceEml, emlBody);

                // Before StartOperation, synchronous GetData(CF_HDROP) must fail with DV_E_FORMATETC
                // — matching Chromium's DataObjectImpl::GetData in New Outlook (olk.exe).
                var collected = DroppedFileMaterializer.TryCollectFromNativeDataObject(fakeNewOutlook.DataObjectPtr, dropBase);

                Assert.Empty(collected.LocalPaths);
                Assert.Empty(collected.VirtualFiles);
                Assert.NotNull(collected.AsyncFallback);
                Assert.True(fakeNewOutlook.StartOperationCalled);
                Assert.False(fakeNewOutlook.EndOperationCalled);

                var materialized = collected.AsyncFallback!().GetAwaiter().GetResult();

                Assert.Single(materialized);
                Assert.Equal("Project Status.eml", Path.GetFileName(materialized[0]));
                Assert.True(fakeNewOutlook.EndOperationCalled);
                Assert.Equal(0, fakeNewOutlook.EndOperationHResult);
                Assert.Equal(1u, fakeNewOutlook.EndOperationEffects);

                // Delete the simulated chrome_drag temp file to verify Lumi kept its own persistent copy.
                File.Delete(sourceEml);
                Assert.True(File.Exists(materialized[0]));
                Assert.Equal(emlBody, File.ReadAllText(materialized[0]));
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void AvaloniaOleDataTransferWrapper_UnwrapsNativeDataObjectPointer()
    {
        RunOnStaThread(() =>
        {
            var tempRoot = CreateTempDirectory();
            var dropBase = Path.Combine(tempRoot, "drops");
            try
            {
                using var fakeOutlook = new FakeClassicOutlookDataObject(("Wrapped Mail.msg", "Wrapped body"));

                var avaloniaWin32Assembly = Assembly.Load("Avalonia.Win32");
                var wrapperType = avaloniaWin32Assembly.GetType("Avalonia.Win32.OleDataObjectToDataTransferWrapper", throwOnError: true)!;
                var comInterfaceType = avaloniaWin32Assembly.GetType("Avalonia.Win32.Win32Com.IDataObject", throwOnError: true)!;

                var createProxyMethod = typeof(MicroCom.Runtime.MicroComRuntime)
                    .GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .First(m => m.Name == "CreateProxyFor" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2)
                    .MakeGenericMethod(comInterfaceType);

                // CreateProxyFor(..., ownsHandle: false) does not take ownership of fakeOutlook's handle.
                var proxy = createProxyMethod.Invoke(null, [fakeOutlook.DataObjectPtr, false])!;
                using var dataTransfer = (IDataTransfer)Activator.CreateInstance(wrapperType, [proxy])!;

                // Simulate what ChatView.OnDrop does: Avalonia sees FileGroupDescriptorW + FileContents
                // and advertises DataFormat.File, but its ProvideItems yields no files for TYMED_ISTORAGE.
                Assert.Contains(DataFormat.File, dataTransfer.Formats);

                var unwrapped = DroppedFileMaterializer.TryUnwrapNativeDataObject(dataTransfer);
                Assert.NotEqual(IntPtr.Zero, unwrapped);

                var collected = DroppedFileMaterializer.CollectDrop(dataTransfer, dropBase);
                Assert.Single(collected.LocalPaths);
                Assert.Equal("Wrapped Mail.msg", Path.GetFileName(collected.LocalPaths[0]));
                Assert.Equal("Wrapped body", ReadCompoundFileStreamText(collected.LocalPaths[0], "Payload"));
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void AvaloniaOleWrapper_WithAsyncCapableStorageSource_DoesNotMutateAsyncMode()
    {
        RunOnStaThread(() =>
        {
            var tempRoot = CreateTempDirectory();
            var dropBase = Path.Combine(tempRoot, "drops");
            try
            {
                // Simulates a Shell CIDLDataObj that implements IDataObjectAsyncCapability (with
                // GetAsyncMode == FALSE by default) and serves TYMED_ISTORAGE. CollectDrop must
                // inspect the native IDataObject before touching dataTransfer.Items so Avalonia's
                // OleVirtualFileData cannot flip SetAsyncMode(1) or call StartOperation/EndOperation.
                using var fakeShellStorage = new FakeClassicOutlookDataObject(
                    supportsAsyncCapability: true,
                    ("Shell Mail.msg", "Shell storage body"));

                using var dataTransfer = WrapInAvaloniaOleDataTransfer(fakeShellStorage.DataObjectPtr);

                var collected = DroppedFileMaterializer.CollectDrop(dataTransfer, dropBase);

                Assert.False(fakeShellStorage.SetAsyncModeCalled);
                Assert.False(fakeShellStorage.StartOperationCalled);
                Assert.False(fakeShellStorage.EndOperationCalled);
                Assert.Null(collected.AsyncFallback);
                Assert.Single(collected.LocalPaths);
                Assert.Equal("Shell Mail.msg", Path.GetFileName(collected.LocalPaths[0]));
                Assert.Equal("Shell storage body", ReadCompoundFileStreamText(collected.LocalPaths[0], "Payload"));
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public unsafe void ExplorerLocalHDropWithAsyncCapability_ReturnsOriginalPathWithoutCopyingOrStartingAsync()
    {
        RunOnStaThread(() =>
        {
            var tempRoot = CreateTempDirectory();
            var dropBase = Path.Combine(tempRoot, "drops");
            try
            {
                var localFile = Path.Combine(tempRoot, "report.pdf");
                File.WriteAllText(localFile, "pdf-content");

                var startCalled = false;
                using var shim = new ComDataObjectShim(
                    onQueryGetData: fmt => fmt->cfFormat == CF_HDROP ? S_OK : DV_E_FORMATETC,
                    onGetData: (fmt, med) =>
                    {
                        if (fmt->cfFormat != CF_HDROP)
                            return DV_E_FORMATETC;
                        med->tymed = TYMED_HGLOBAL;
                        med->unionmember = BuildHDropHGlobal([localFile]);
                        med->pUnkForRelease = IntPtr.Zero;
                        return S_OK;
                    },
                    supportsAsync: true,
                    onGetAsyncMode: () => -1,
                    onStartOperation: () => { startCalled = true; return S_OK; });

                var collected = DroppedFileMaterializer.TryCollectFromNativeDataObject(shim.DataObjectPtr, dropBase);

                Assert.False(startCalled);
                Assert.Null(collected.AsyncFallback);
                Assert.Single(collected.LocalPaths, localFile);
                Assert.False(Directory.Exists(dropBase));
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void HasDroppableFiles_RecognizesAnsiFileGroupDescriptorAndFileContents()
    {
        using var transfer = new DataTransfer();
        var item = new DataTransferItem();
        item.Set(DataFormat.CreateBytesPlatformFormat("FileGroupDescriptor"), [0]);
        item.Set(DataFormat.CreateBytesPlatformFormat("FileContents"), [0]);
        transfer.Add(item);

        Assert.True(DroppedFileMaterializer.HasDroppableFiles(transfer));
    }

    [SupportedOSPlatform("windows")]
    private static IDataTransfer WrapInAvaloniaOleDataTransfer(IntPtr nativeDataObjectPtr)
    {
        var avaloniaWin32Assembly = Assembly.Load("Avalonia.Win32");
        var wrapperType = avaloniaWin32Assembly.GetType("Avalonia.Win32.OleDataObjectToDataTransferWrapper", throwOnError: true)!;
        var comInterfaceType = avaloniaWin32Assembly.GetType("Avalonia.Win32.Win32Com.IDataObject", throwOnError: true)!;

        var createProxyMethod = typeof(MicroCom.Runtime.MicroComRuntime)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == "CreateProxyFor" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2)
            .MakeGenericMethod(comInterfaceType);

        var proxy = createProxyMethod.Invoke(null, [nativeDataObjectPtr, false])!;
        return (IDataTransfer)Activator.CreateInstance(wrapperType, [proxy])!;
    }
#endif

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "Lumi-drop-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup failures in tests.
        }
    }

    internal sealed class FakeStorageFileState
    {
        public string Name { get; init; } = "";
        public Uri Path { get; init; } = new("virtual-file:///file");
        public byte[] Content { get; init; } = [];
        public Task<Stream>? DeferredRead { get; set; }
        public bool ThrowOnOpen { get; init; }
        public bool ThrowMidStream { get; init; }
        public bool Disposed { get; set; }
    }

    public class FakeStorageFileProxy : DispatchProxy
    {
        private FakeStorageFileState _state = new();

        internal static IStorageFile Create(
            string name,
            Uri path,
            byte[]? content,
            out FakeStorageFileState state,
            bool throwOnOpen = false,
            bool throwMidStream = false)
        {
            var proxy = Create<IStorageFile, FakeStorageFileProxy>();
            var impl = (FakeStorageFileProxy)(object)proxy;
            state = new FakeStorageFileState
            {
                Name = name,
                Path = path,
                Content = content ?? [],
                ThrowOnOpen = throwOnOpen,
                ThrowMidStream = throwMidStream
            };
            impl._state = state;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                "get_Name" => _state.Name,
                "get_Path" => _state.Path,
                "get_CanBookmark" => false,
                "OpenReadAsync" when _state.DeferredRead is { } pending => pending,
                "OpenReadAsync" => _state.ThrowOnOpen
                    ? Task.FromException<Stream>(new IOException("Simulated virtual stream failure."))
                    : _state.ThrowMidStream
                        ? Task.FromResult<Stream>(new FailingAfterFirstReadStream(_state.Content))
                        : Task.FromResult<Stream>(new MemoryStream(_state.Content, writable: false)),
                "OpenWriteAsync" => Task.FromException<Stream>(new NotSupportedException()),
                "GetBasicPropertiesAsync" => Task.FromResult(new StorageItemProperties((ulong)_state.Content.Length)),
                "SaveBookmarkAsync" => Task.FromResult<string?>(null),
                "GetParentAsync" => Task.FromResult<IStorageFolder?>(null),
                "DeleteAsync" => Task.FromException(new NotSupportedException()),
                "MoveAsync" => Task.FromException<IStorageItem?>(new NotSupportedException()),
                "Dispose" => MarkDisposed(),
                _ => throw new NotSupportedException($"Unexpected call: {targetMethod?.Name}")
            };

            object? MarkDisposed()
            {
                _state.Disposed = true;
                return null;
            }
        }
    }

    private sealed class FailingAfterFirstReadStream(byte[] initialChunk) : Stream
    {
        private bool _sentFirstChunk;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => initialChunk.Length;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!_sentFirstChunk)
            {
                _sentFirstChunk = true;
                var toCopy = Math.Min(count, initialChunk.Length);
                Array.Copy(initialChunk, 0, buffer, offset, toCopy);
                return toCopy;
            }

            throw new IOException("Simulated stream interruption.");
        }
    }

#if WINDOWS
    [SupportedOSPlatform("windows")]
    private static void RunOnStaThread(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
    }

    [SupportedOSPlatform("windows")]
    private static unsafe string ReadCompoundFileStreamText(string compoundFilePath, string streamName)
    {
        const uint STGM_READ = 0x00000000;
        const uint STGM_SHARE_EXCLUSIVE = 0x00000010;

        var hr = StgOpenStorage(compoundFilePath, IntPtr.Zero, STGM_READ | STGM_SHARE_EXCLUSIVE, IntPtr.Zero, 0, out var storage);
        Assert.Equal(0, hr);
        try
        {
            var openHr = ComStorageOpenStream(storage, streamName, IntPtr.Zero, STGM_READ | STGM_SHARE_EXCLUSIVE, 0, out var stream);
            Assert.Equal(0, openHr);
            try
            {
                using var ms = new MemoryStream();
                var buffer = new byte[1024];
                fixed (byte* ptr = buffer)
                {
                    while (true)
                    {
                        uint read = 0;
                        var readHr = ComStreamRead(stream, ptr, (uint)buffer.Length, &read);
                        Assert.True(readHr >= 0);
                        if (read == 0)
                            break;
                        ms.Write(buffer, 0, (int)read);
                        if (readHr == 1)
                            break;
                    }
                }

                return Encoding.UTF8.GetString(ms.ToArray());
            }
            finally
            {
                Marshal.Release(stream);
            }
        }
        finally
        {
            Marshal.Release(storage);
        }
    }

    private const int S_OK = 0;
    private const int E_NOINTERFACE = unchecked((int)0x80004002);
    private const int E_NOTIMPL = unchecked((int)0x80004001);
    private const int DV_E_FORMATETC = unchecked((int)0x80040064);
    private const int DV_E_TYMED = unchecked((int)0x80040069);

    private const ushort CF_HDROP = 15;
    private const uint TYMED_HGLOBAL = 1;
    private const uint TYMED_ISTORAGE = 8;

    [SupportedOSPlatform("windows")]
    private sealed unsafe class FakeClassicOutlookDataObject : IDisposable
    {
        private readonly (string Name, string Payload)[] _messages;
        private readonly ushort _cfDescriptorW = RegisterClipboardFormatW("FileGroupDescriptorW");
        private readonly ushort _cfFileContents = RegisterClipboardFormatW("FileContents");
        private readonly ComDataObjectShim _shim;
        private int _asyncMode;

        public IntPtr DataObjectPtr => _shim.DataObjectPtr;
        public bool SetAsyncModeCalled { get; private set; }
        public bool StartOperationCalled { get; private set; }
        public bool EndOperationCalled { get; private set; }

        public FakeClassicOutlookDataObject(params (string Name, string Payload)[] messages)
            : this(supportsAsyncCapability: false, messages)
        {
        }

        public FakeClassicOutlookDataObject(bool supportsAsyncCapability, params (string Name, string Payload)[] messages)
        {
            _messages = messages;
            _shim = new ComDataObjectShim(
                onQueryGetData: OnQueryGetData,
                onGetData: OnGetData,
                onEnumFormatEtc: OnEnumFormatEtc,
                supportsAsync: supportsAsyncCapability,
                onSetAsyncMode: mode => { SetAsyncModeCalled = true; _asyncMode = mode; return S_OK; },
                onGetAsyncMode: () => _asyncMode,
                onStartOperation: () => { StartOperationCalled = true; return S_OK; },
                onEndOperation: (_, _) => { EndOperationCalled = true; return S_OK; });
        }

        private int OnQueryGetData(DroppedFileMaterializer.FORMATETC* fmt)
        {
            if (fmt->cfFormat == _cfDescriptorW && (fmt->tymed & TYMED_HGLOBAL) != 0)
                return S_OK;
            if (fmt->cfFormat == _cfFileContents && (fmt->tymed & TYMED_ISTORAGE) != 0)
                return S_OK;
            return DV_E_FORMATETC;
        }

        private int OnGetData(DroppedFileMaterializer.FORMATETC* fmt, DroppedFileMaterializer.STGMEDIUM* med)
        {
            if (fmt->cfFormat == _cfDescriptorW)
            {
                if ((fmt->tymed & TYMED_HGLOBAL) == 0)
                    return DV_E_TYMED;
                med->tymed = TYMED_HGLOBAL;
                med->unionmember = BuildFileGroupDescriptorW(_messages.Select(m => (m.Name, (ulong?)null)).ToArray());
                med->pUnkForRelease = IntPtr.Zero;
                return S_OK;
            }

            if (fmt->cfFormat == _cfFileContents)
            {
                // Classic Outlook .msg ONLY supports TYMED_ISTORAGE (not ISTREAM or HGLOBAL).
                if ((fmt->tymed & TYMED_ISTORAGE) == 0)
                    return DV_E_TYMED;
                if (fmt->lindex < 0 || fmt->lindex >= _messages.Length)
                    return DV_E_FORMATETC;

                var storage = CreateInMemoryCompoundStorage("Payload", Encoding.UTF8.GetBytes(_messages[fmt->lindex].Payload));
                med->tymed = TYMED_ISTORAGE;
                med->unionmember = storage;
                med->pUnkForRelease = IntPtr.Zero;
                return S_OK;
            }

            return DV_E_FORMATETC;
        }

        private DroppedFileMaterializer.FORMATETC[] OnEnumFormatEtc() =>
        [
            new DroppedFileMaterializer.FORMATETC { cfFormat = _cfDescriptorW, dwAspect = 1, lindex = -1, tymed = TYMED_HGLOBAL },
            new DroppedFileMaterializer.FORMATETC { cfFormat = _cfFileContents, dwAspect = 1, lindex = -1, tymed = TYMED_ISTORAGE }
        ];

        public void Dispose() => _shim.Dispose();
    }

    [SupportedOSPlatform("windows")]
    private sealed unsafe class FakeHGlobalVirtualFileDataObject : IDisposable
    {
        private readonly string _fileName;
        private readonly byte[] _payload;
        private readonly int _paddingBytes;
        private readonly ushort _cfDescriptorW = RegisterClipboardFormatW("FileGroupDescriptorW");
        private readonly ushort _cfFileContents = RegisterClipboardFormatW("FileContents");
        private readonly ComDataObjectShim _shim;

        public IntPtr DataObjectPtr => _shim.DataObjectPtr;

        public FakeHGlobalVirtualFileDataObject(string fileName, byte[] payload, int paddingBytes)
        {
            _fileName = fileName;
            _payload = payload;
            _paddingBytes = paddingBytes;
            _shim = new ComDataObjectShim(
                onQueryGetData: fmt => fmt->cfFormat == _cfDescriptorW || fmt->cfFormat == _cfFileContents ? S_OK : DV_E_FORMATETC,
                onGetData: OnGetData);
        }

        private int OnGetData(DroppedFileMaterializer.FORMATETC* fmt, DroppedFileMaterializer.STGMEDIUM* med)
        {
            if (fmt->cfFormat == _cfDescriptorW)
            {
                med->tymed = TYMED_HGLOBAL;
                med->unionmember = BuildFileGroupDescriptorW([(_fileName, (ulong)_payload.Length)]);
                med->pUnkForRelease = IntPtr.Zero;
                return S_OK;
            }

            if (fmt->cfFormat == _cfFileContents && fmt->lindex == 0)
            {
                if ((fmt->tymed & TYMED_HGLOBAL) == 0)
                    return DV_E_TYMED;

                var total = _payload.Length + _paddingBytes;
                var hGlobal = GlobalAlloc(0x0042, (nuint)total);
                var ptr = GlobalLock(hGlobal);
                try
                {
                    Marshal.Copy(_payload, 0, ptr, _payload.Length);
                    for (var i = _payload.Length; i < total; i++)
                        *((byte*)ptr + i) = 0xAA;
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }

                med->tymed = TYMED_HGLOBAL;
                med->unionmember = hGlobal;
                med->pUnkForRelease = IntPtr.Zero;
                return S_OK;
            }

            return DV_E_FORMATETC;
        }

        public void Dispose() => _shim.Dispose();
    }

    [SupportedOSPlatform("windows")]
    private sealed unsafe class FakeNewOutlookAsyncDataObject : IDisposable
    {
        private readonly string _sourceEmlPath;
        private readonly string _emlContent;
        private readonly ComDataObjectShim _shim;
        private volatile bool _operationStarted;

        public IntPtr DataObjectPtr => _shim.DataObjectPtr;
        public bool StartOperationCalled => _operationStarted;
        public bool EndOperationCalled { get; private set; }
        public int EndOperationHResult { get; private set; }
        public uint EndOperationEffects { get; private set; }

        public FakeNewOutlookAsyncDataObject(string sourceEmlPath, string emlContent)
        {
            _sourceEmlPath = sourceEmlPath;
            _emlContent = emlContent;
            _shim = new ComDataObjectShim(
                onQueryGetData: fmt => fmt->cfFormat == CF_HDROP ? S_OK : DV_E_FORMATETC,
                onGetData: OnGetData,
                supportsAsync: true,
                onGetAsyncMode: () => -1, // VARIANT_TRUE, matching Chromium DataObjectImpl::GetAsyncMode
                onStartOperation: () => { _operationStarted = true; return S_OK; },
                onEndOperation: (hr, effects) =>
                {
                    EndOperationCalled = true;
                    EndOperationHResult = hr;
                    EndOperationEffects = effects;
                    return S_OK;
                });
        }

        private int OnGetData(DroppedFileMaterializer.FORMATETC* fmt, DroppedFileMaterializer.STGMEDIUM* med)
        {
            if (fmt->cfFormat != CF_HDROP)
                return DV_E_FORMATETC;

            // Match Chromium's DataObjectImpl::GetData: refuse until StartOperation() is called.
            if (!_operationStarted)
                return DV_E_FORMATETC;

            File.WriteAllText(_sourceEmlPath, _emlContent, Encoding.UTF8);

            med->tymed = TYMED_HGLOBAL;
            med->unionmember = BuildHDropHGlobal([_sourceEmlPath]);
            med->pUnkForRelease = IntPtr.Zero;
            return S_OK;
        }

        public void Dispose() => _shim.Dispose();
    }

    /// <summary>
    /// Minimal native COM object implementing <c>IDataObject</c> and optionally <c>IDataObjectAsyncCapability</c>
    /// (plus <c>IEnumFORMATETC</c>) so tests exercise real COM vtables and inter-thread marshaling.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private sealed unsafe class ComDataObjectShim : IDisposable
    {
        private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
        private static readonly Guid IID_IDataObject = new("0000010e-0000-0000-C000-000000000046");
        private static readonly Guid IID_IDataObjectAsyncCapability = new("3D8B0590-F691-11D2-8EA9-006097DF5BD4");

        public delegate int QueryGetDataHandler(DroppedFileMaterializer.FORMATETC* fmt);
        public delegate int GetDataHandler(DroppedFileMaterializer.FORMATETC* fmt, DroppedFileMaterializer.STGMEDIUM* med);

        private readonly QueryGetDataHandler _onQueryGetData;
        private readonly GetDataHandler _onGetData;
        private readonly Func<DroppedFileMaterializer.FORMATETC[]>? _onEnumFormatEtc;
        private readonly bool _supportsAsync;
        private readonly Func<int, int>? _onSetAsyncMode;
        private readonly Func<int>? _onGetAsyncMode;
        private readonly Func<int>? _onStartOperation;
        private readonly Func<int, uint, int>? _onEndOperation;

        private readonly GCHandle _selfHandle;
        private readonly IntPtr _dataObjectVtable;
        private readonly IntPtr _asyncCapVtable;
        private readonly IntPtr _objectBlock;
        private readonly List<Delegate> _pinnedDelegates = [];
        private int _refCount = 1;

        public IntPtr DataObjectPtr => _objectBlock;

        private delegate int QiDelegate(IntPtr self, Guid* riid, IntPtr* ppv);
        private delegate uint AddRefReleaseDelegate(IntPtr self);
        private delegate int GetDataDelegate(IntPtr self, DroppedFileMaterializer.FORMATETC* fmt, DroppedFileMaterializer.STGMEDIUM* med);
        private delegate int QueryGetDataDelegate(IntPtr self, DroppedFileMaterializer.FORMATETC* fmt);
        private delegate int GetCanonicalDelegate(IntPtr self, DroppedFileMaterializer.FORMATETC* fmtIn, DroppedFileMaterializer.FORMATETC* fmtOut);
        private delegate int SetDataDelegate(IntPtr self, DroppedFileMaterializer.FORMATETC* fmt, DroppedFileMaterializer.STGMEDIUM* med, int fRelease);
        private delegate int EnumFormatEtcDelegate(IntPtr self, uint direction, IntPtr* ppEnum);
        private delegate int DAdviseDelegate(IntPtr self, DroppedFileMaterializer.FORMATETC* fmt, uint advf, IntPtr sink, uint* conn);
        private delegate int DUnadviseDelegate(IntPtr self, uint conn);
        private delegate int EnumDAdviseDelegate(IntPtr self, IntPtr* ppEnum);

        private delegate int SetAsyncModeDelegate(IntPtr self, int fDoOpAsync);
        private delegate int GetAsyncModeDelegate(IntPtr self, int* pfIsOpAsync);
        private delegate int StartOperationDelegate(IntPtr self, IntPtr pbc);
        private delegate int InOperationDelegate(IntPtr self, int* pfInOp);
        private delegate int EndOperationDelegate(IntPtr self, int hr, IntPtr pbc, uint effects);

        public ComDataObjectShim(
            QueryGetDataHandler onQueryGetData,
            GetDataHandler onGetData,
            Func<DroppedFileMaterializer.FORMATETC[]>? onEnumFormatEtc = null,
            bool supportsAsync = false,
            Func<int, int>? onSetAsyncMode = null,
            Func<int>? onGetAsyncMode = null,
            Func<int>? onStartOperation = null,
            Func<int, uint, int>? onEndOperation = null)
        {
            _onQueryGetData = onQueryGetData;
            _onGetData = onGetData;
            _onEnumFormatEtc = onEnumFormatEtc;
            _supportsAsync = supportsAsync;
            _onSetAsyncMode = onSetAsyncMode;
            _onGetAsyncMode = onGetAsyncMode;
            _onStartOperation = onStartOperation;
            _onEndOperation = onEndOperation;

            _selfHandle = GCHandle.Alloc(this);

            // Layout: [0] = IDataObject vtable*, [1] = IDataObjectAsyncCapability vtable*, [2] = GCHandle IntPtr
            _objectBlock = Marshal.AllocCoTaskMem(IntPtr.Size * 3);
            _dataObjectVtable = Marshal.AllocCoTaskMem(IntPtr.Size * 12);
            _asyncCapVtable = Marshal.AllocCoTaskMem(IntPtr.Size * 8);

            var dataSlots = (IntPtr*)_dataObjectVtable;
            dataSlots[0] = Pin<QiDelegate>(DataObj_QueryInterface);
            dataSlots[1] = Pin<AddRefReleaseDelegate>(DataObj_AddRef);
            dataSlots[2] = Pin<AddRefReleaseDelegate>(DataObj_Release);
            dataSlots[3] = Pin<GetDataDelegate>((self, fmt, med) => FromDataObj(self)._onGetData(fmt, med));
            dataSlots[4] = Pin<GetDataDelegate>((_, _, _) => E_NOTIMPL);
            dataSlots[5] = Pin<QueryGetDataDelegate>((self, fmt) => FromDataObj(self)._onQueryGetData(fmt));
            dataSlots[6] = Pin<GetCanonicalDelegate>((_, _, _) => E_NOTIMPL);
            dataSlots[7] = Pin<SetDataDelegate>((_, _, _, _) => E_NOTIMPL);
            dataSlots[8] = Pin<EnumFormatEtcDelegate>(DataObj_EnumFormatEtc);
            dataSlots[9] = Pin<DAdviseDelegate>((_, _, _, _, _) => E_NOTIMPL);
            dataSlots[10] = Pin<DUnadviseDelegate>((_, _) => E_NOTIMPL);
            dataSlots[11] = Pin<EnumDAdviseDelegate>((_, _) => E_NOTIMPL);

            var asyncSlots = (IntPtr*)_asyncCapVtable;
            asyncSlots[0] = Pin<QiDelegate>(Async_QueryInterface);
            asyncSlots[1] = Pin<AddRefReleaseDelegate>(Async_AddRef);
            asyncSlots[2] = Pin<AddRefReleaseDelegate>(Async_Release);
            asyncSlots[3] = Pin<SetAsyncModeDelegate>((self, mode) => FromAsync(self)._onSetAsyncMode?.Invoke(mode) ?? S_OK);
            asyncSlots[4] = Pin<GetAsyncModeDelegate>((self, pf) =>
            {
                *pf = FromAsync(self)._onGetAsyncMode?.Invoke() ?? 0;
                return S_OK;
            });
            asyncSlots[5] = Pin<StartOperationDelegate>((self, _) => FromAsync(self)._onStartOperation?.Invoke() ?? S_OK);
            asyncSlots[6] = Pin<InOperationDelegate>((_, pf) => { *pf = 0; return S_OK; });
            asyncSlots[7] = Pin<EndOperationDelegate>((self, hr, _, effects) => FromAsync(self)._onEndOperation?.Invoke(hr, effects) ?? S_OK);

            var obj = (IntPtr*)_objectBlock;
            obj[0] = _dataObjectVtable;
            obj[1] = _asyncCapVtable;
            obj[2] = GCHandle.ToIntPtr(_selfHandle);
        }

        private IntPtr Pin<T>(T del) where T : Delegate
        {
            _pinnedDelegates.Add(del);
            return Marshal.GetFunctionPointerForDelegate(del);
        }

        private static ComDataObjectShim FromDataObj(IntPtr self)
            => (ComDataObjectShim)GCHandle.FromIntPtr(((IntPtr*)self)[2]).Target!;

        private static ComDataObjectShim FromAsync(IntPtr self)
            => (ComDataObjectShim)GCHandle.FromIntPtr(((IntPtr*)(self - IntPtr.Size))[2]).Target!;

        private static int QueryInterfaceCore(ComDataObjectShim shim, Guid* riid, IntPtr* ppv)
        {
            *ppv = IntPtr.Zero;
            if (*riid == IID_IUnknown || *riid == IID_IDataObject)
            {
                Interlocked.Increment(ref shim._refCount);
                *ppv = shim._objectBlock;
                return S_OK;
            }

            if (shim._supportsAsync && *riid == IID_IDataObjectAsyncCapability)
            {
                Interlocked.Increment(ref shim._refCount);
                *ppv = shim._objectBlock + IntPtr.Size;
                return S_OK;
            }

            return E_NOINTERFACE;
        }

        private static int DataObj_QueryInterface(IntPtr self, Guid* riid, IntPtr* ppv) => QueryInterfaceCore(FromDataObj(self), riid, ppv);
        private static uint DataObj_AddRef(IntPtr self) => (uint)Interlocked.Increment(ref FromDataObj(self)._refCount);
        private static uint DataObj_Release(IntPtr self) => (uint)Interlocked.Decrement(ref FromDataObj(self)._refCount);

        private static int Async_QueryInterface(IntPtr self, Guid* riid, IntPtr* ppv) => QueryInterfaceCore(FromAsync(self), riid, ppv);
        private static uint Async_AddRef(IntPtr self) => (uint)Interlocked.Increment(ref FromAsync(self)._refCount);
        private static uint Async_Release(IntPtr self) => (uint)Interlocked.Decrement(ref FromAsync(self)._refCount);

        private static int DataObj_EnumFormatEtc(IntPtr self, uint direction, IntPtr* ppEnum)
        {
            *ppEnum = IntPtr.Zero;
            var shim = FromDataObj(self);
            if (shim._onEnumFormatEtc is null)
                return E_NOTIMPL;

            var enumerator = new ComEnumFormatEtcShim(shim._onEnumFormatEtc());
            *ppEnum = enumerator.Pointer;
            return S_OK;
        }

        public void Dispose()
        {
            if (_selfHandle.IsAllocated)
                _selfHandle.Free();
            Marshal.FreeCoTaskMem(_objectBlock);
            Marshal.FreeCoTaskMem(_dataObjectVtable);
            Marshal.FreeCoTaskMem(_asyncCapVtable);
        }
    }

    [SupportedOSPlatform("windows")]
    private sealed unsafe class ComEnumFormatEtcShim
    {
        private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
        private static readonly Guid IID_IEnumFORMATETC = new("00000103-0000-0000-C000-000000000046");

        private readonly DroppedFileMaterializer.FORMATETC[] _formats;
        private readonly GCHandle _selfHandle;
        private readonly IntPtr _vtable;
        private readonly IntPtr _block;
        private readonly List<Delegate> _pinned = [];
        private int _index;
        private int _refCount = 1;

        public IntPtr Pointer => _block;

        private delegate int QiDelegate(IntPtr self, Guid* riid, IntPtr* ppv);
        private delegate uint AddRefReleaseDelegate(IntPtr self);
        private delegate int NextDelegate(IntPtr self, uint celt, DroppedFileMaterializer.FORMATETC* rgelt, uint* pceltFetched);
        private delegate int SkipDelegate(IntPtr self, uint celt);
        private delegate int ResetDelegate(IntPtr self);
        private delegate int CloneDelegate(IntPtr self, IntPtr* ppEnum);

        public ComEnumFormatEtcShim(DroppedFileMaterializer.FORMATETC[] formats)
        {
            _formats = formats;
            _selfHandle = GCHandle.Alloc(this);
            _vtable = Marshal.AllocCoTaskMem(IntPtr.Size * 7);
            _block = Marshal.AllocCoTaskMem(IntPtr.Size * 2);

            var slots = (IntPtr*)_vtable;
            slots[0] = Pin<QiDelegate>((self, riid, ppv) =>
            {
                *ppv = IntPtr.Zero;
                if (*riid == IID_IUnknown || *riid == IID_IEnumFORMATETC)
                {
                    Interlocked.Increment(ref From(self)._refCount);
                    *ppv = self;
                    return S_OK;
                }
                return E_NOINTERFACE;
            });
            slots[1] = Pin<AddRefReleaseDelegate>(self => (uint)Interlocked.Increment(ref From(self)._refCount));
            slots[2] = Pin<AddRefReleaseDelegate>(self =>
            {
                var inst = From(self);
                var count = Interlocked.Decrement(ref inst._refCount);
                if (count == 0)
                {
                    Marshal.FreeCoTaskMem(inst._block);
                    Marshal.FreeCoTaskMem(inst._vtable);
                    inst._selfHandle.Free();
                }
                return (uint)count;
            });
            slots[3] = Pin<NextDelegate>((self, celt, rgelt, fetched) =>
            {
                var inst = From(self);
                uint copied = 0;
                while (copied < celt && inst._index < inst._formats.Length)
                {
                    rgelt[copied] = inst._formats[inst._index++];
                    copied++;
                }
                if (fetched is not null)
                    *fetched = copied;
                return copied == celt ? S_OK : 1;
            });
            slots[4] = Pin<SkipDelegate>((self, celt) => { From(self)._index += (int)celt; return S_OK; });
            slots[5] = Pin<ResetDelegate>(self => { From(self)._index = 0; return S_OK; });
            slots[6] = Pin<CloneDelegate>((_, ppEnum) => { *ppEnum = IntPtr.Zero; return E_NOTIMPL; });

            var obj = (IntPtr*)_block;
            obj[0] = _vtable;
            obj[1] = GCHandle.ToIntPtr(_selfHandle);
        }

        private IntPtr Pin<T>(T del) where T : Delegate
        {
            _pinned.Add(del);
            return Marshal.GetFunctionPointerForDelegate(del);
        }

        private static ComEnumFormatEtcShim From(IntPtr self)
            => (ComEnumFormatEtcShim)GCHandle.FromIntPtr(((IntPtr*)self)[1]).Target!;
    }

    [SupportedOSPlatform("windows")]
    private static unsafe IntPtr BuildFileGroupDescriptorW((string Name, ulong? Size)[] entries)
    {
        var totalSize = sizeof(uint) + entries.Length * sizeof(DroppedFileMaterializer.FILEDESCRIPTORW);
        var hGlobal = GlobalAlloc(0x0042, (nuint)totalSize);
        var ptr = GlobalLock(hGlobal);
        try
        {
            *(uint*)ptr = (uint)entries.Length;
            var descriptors = (DroppedFileMaterializer.FILEDESCRIPTORW*)((byte*)ptr + sizeof(uint));
            for (var i = 0; i < entries.Length; i++)
            {
                descriptors[i] = default;
                if (entries[i].Size is { } size)
                {
                    descriptors[i].dwFlags = DroppedFileMaterializer.FILEDESCRIPTORW.FD_FILESIZE;
                    descriptors[i].nFileSizeHigh = (uint)(size >> 32);
                    descriptors[i].nFileSizeLow = (uint)(size & 0xFFFFFFFF);
                }

                var name = entries[i].Name;
                var len = Math.Min(name.Length, DroppedFileMaterializer.FILEDESCRIPTORW.FileNameLength - 1);
                for (var c = 0; c < len; c++)
                    descriptors[i].cFileName[c] = name[c];
                descriptors[i].cFileName[len] = '\0';
            }
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        return hGlobal;
    }

    [SupportedOSPlatform("windows")]
    private static unsafe IntPtr BuildHDropHGlobal(string[] paths)
    {
        // DROPFILES header (20 bytes): pFiles=20, pt=(0,0), fNC=0, fWide=1
        const int headerSize = 20;
        var chars = new StringBuilder();
        foreach (var path in paths)
            chars.Append(path).Append('\0');
        chars.Append('\0');

        var textBytes = Encoding.Unicode.GetBytes(chars.ToString());
        var hGlobal = GlobalAlloc(0x0042, (nuint)(headerSize + textBytes.Length));
        var ptr = GlobalLock(hGlobal);
        try
        {
            var header = (int*)ptr;
            header[0] = headerSize; // pFiles
            header[1] = 0;          // pt.x
            header[2] = 0;          // pt.y
            header[3] = 0;          // fNC
            header[4] = 1;          // fWide = TRUE
            Marshal.Copy(textBytes, 0, ptr + headerSize, textBytes.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        return hGlobal;
    }

    [SupportedOSPlatform("windows")]
    private static unsafe IntPtr CreateInMemoryCompoundStorage(string streamName, byte[] data)
    {
        const uint STGM_READWRITE = 0x00000002;
        const uint STGM_SHARE_EXCLUSIVE = 0x00000010;
        const uint STGM_CREATE = 0x00001000;

        var hrLock = CreateILockBytesOnHGlobal(IntPtr.Zero, fDeleteOnRelease: true, out var lockBytes);
        Assert.Equal(0, hrLock);
        try
        {
            var hrStg = StgCreateDocfileOnILockBytes(
                lockBytes,
                STGM_CREATE | STGM_READWRITE | STGM_SHARE_EXCLUSIVE,
                0,
                out var storage);
            Assert.Equal(0, hrStg);

            var hrCreate = ComStorageCreateStream(
                storage,
                streamName,
                STGM_CREATE | STGM_READWRITE | STGM_SHARE_EXCLUSIVE,
                0,
                0,
                out var stream);
            Assert.Equal(0, hrCreate);
            try
            {
                fixed (byte* ptr = data)
                {
                    uint written = 0;
                    var hrWrite = ComStreamWrite(stream, ptr, (uint)data.Length, &written);
                    Assert.Equal(0, hrWrite);
                    Assert.Equal((uint)data.Length, written);
                }
            }
            finally
            {
                Marshal.Release(stream);
            }

            return storage;
        }
        finally
        {
            Marshal.Release(lockBytes);
        }
    }

    private static unsafe int ComStorageCreateStream(IntPtr storage, string name, uint mode, uint r1, uint r2, out IntPtr stream)
    {
        stream = IntPtr.Zero;
        fixed (char* pName = name)
        fixed (IntPtr* pOut = &stream)
        {
            var vtable = *(void***)storage;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, char*, uint, uint, uint, IntPtr*, int>)vtable[3];
            return fn(storage, pName, mode, r1, r2, pOut);
        }
    }

    private static unsafe int ComStorageOpenStream(IntPtr storage, string name, IntPtr reserved1, uint mode, uint reserved2, out IntPtr stream)
    {
        stream = IntPtr.Zero;
        fixed (char* pName = name)
        fixed (IntPtr* pOut = &stream)
        {
            var vtable = *(void***)storage;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr, uint, uint, IntPtr*, int>)vtable[4];
            return fn(storage, pName, reserved1, mode, reserved2, pOut);
        }
    }

    private static unsafe int ComStreamRead(IntPtr stream, void* pv, uint cb, uint* pcbRead)
    {
        var vtable = *(void***)stream;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, void*, uint, uint*, int>)vtable[3];
        return fn(stream, pv, cb, pcbRead);
    }

    private static unsafe int ComStreamWrite(IntPtr stream, void* pv, uint cb, uint* pcbWritten)
    {
        var vtable = *(void***)stream;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, void*, uint, uint*, int>)vtable[4];
        return fn(stream, pv, cb, pcbWritten);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern ushort RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CreateILockBytesOnHGlobal(IntPtr hGlobal, [MarshalAs(UnmanagedType.Bool)] bool fDeleteOnRelease, out IntPtr ppLkbyt);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int StgCreateDocfileOnILockBytes(IntPtr plkbyt, uint grfMode, uint reserved, out IntPtr ppstgOpen);

    [DllImport("ole32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StgOpenStorage(string pwcsName, IntPtr pstgPriority, uint grfMode, IntPtr snbExclude, uint reserved, out IntPtr ppstgOpen);
#endif
}
