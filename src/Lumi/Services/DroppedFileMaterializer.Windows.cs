#if WINDOWS
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using MicroCom.Runtime;

namespace Lumi.Services;

[SupportedOSPlatform("windows")]
internal static partial class DroppedFileMaterializer
{
    private const int S_OK = 0;
    private const int S_FALSE = 1;
    private const int E_FAIL = unchecked((int)0x80004005);

    private const ushort CF_HDROP = 15;
    private const uint DVASPECT_CONTENT = 1;
    private const uint TYMED_HGLOBAL = 1;
    private const uint TYMED_ISTREAM = 4;
    private const uint TYMED_ISTORAGE = 8;
    private const uint DROPEFFECT_NONE = 0;
    private const uint DROPEFFECT_COPY = 1;
    private const uint COINIT_MULTITHREADED = 0x0;

    private const uint STGM_READWRITE = 0x00000002;
    private const uint STGM_SHARE_EXCLUSIVE = 0x00000010;
    private const uint STGM_CREATE = 0x00001000;
    private const uint STGC_DEFAULT = 0;

    private static readonly Guid IID_IDataObject = new("0000010e-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDataObjectAsyncCapability = new("3D8B0590-F691-11D2-8EA9-006097DF5BD4");

    private static readonly Lazy<ushort> CfFileGroupDescriptorW = new(() => RegisterClipboardFormatW("FileGroupDescriptorW"));
    private static readonly Lazy<ushort> CfFileGroupDescriptorA = new(() => RegisterClipboardFormatW("FileGroupDescriptor"));
    private static readonly Lazy<ushort> CfFileContents = new(() => RegisterClipboardFormatW("FileContents"));

    private static FieldInfo? s_oleDataObjectField;
    private static bool s_oleDataObjectFieldResolved;

    private static bool HasAnsiVirtualFileFormats(IDataTransfer dataTransfer)
    {
        var hasDescriptor = false;
        var hasContents = false;

        foreach (var format in dataTransfer.Formats)
        {
            if (string.Equals(format.Identifier, "FileGroupDescriptor", StringComparison.Ordinal))
                hasDescriptor = true;
            else if (string.Equals(format.Identifier, "FileContents", StringComparison.Ordinal))
                hasContents = true;

            if (hasDescriptor && hasContents)
                return true;
        }

        return false;
    }

    internal static unsafe CollectedDrop TryCollectFromNativeDataObject(IntPtr nativeDataObject, string baseDirectory)
    {
        if (nativeDataObject == IntPtr.Zero)
            return new CollectedDrop([], []);

        // 1. Try synchronous CF_HDROP first. Normal File Explorer drags (even though Shell's
        // CIDLDataObj advertises IDataObjectAsyncCapability) serve local paths immediately without
        // copying, whereas New Outlook / Chromium delay-rendered CF_HDROP refuses with DV_E_FORMATETC
        // until StartOperation() is called.
        if (QueryHasFormat(nativeDataObject, CF_HDROP))
        {
            var localPaths = ExtractHDropFilesFromDataObject(nativeDataObject, copyToDropDirectory: false, baseDirectory);
            if (localPaths.Count > 0)
                return new CollectedDrop(localPaths, []);
        }

        // 2. Check whether the source supports Windows Shell async data transfer (New Outlook /
        // Chromium DownloadURL delay-rendered CF_HDROP, Explorer ZIP folders, or async virtual files).
        var isAsyncSource = TryQueryAsyncMode(nativeDataObject, out var asyncCapability);
        try
        {
            // 3. Classic Outlook (.msg / attachments) and other synchronous virtual-file sources:
            // extract immediately while inside IDropTarget.Drop on the STA thread (IStorage is
            // apartment-bound).
            if (!isAsyncSource && HasVirtualFileDescriptor(nativeDataObject))
            {
                var paths = ExtractVirtualFilesFromDataObject(nativeDataObject, baseDirectory);
                return new CollectedDrop(paths, []);
            }

            // 4. Asynchronous shell drop (New Outlook .eml, Chromium/Edge dragged files, ZIP entries,
            // or async virtual files): call StartOperation synchronously during Drop, marshal the COM
            // pointers for a background thread, and return immediately so DoDragDrop exits cleanly.
            if (isAsyncSource && asyncCapability != IntPtr.Zero
                && (QueryHasFormat(nativeDataObject, CF_HDROP) || HasVirtualFileDescriptor(nativeDataObject)))
            {
                if (TryBeginAsyncDrop(nativeDataObject, asyncCapability, baseDirectory, out var asyncTaskFactory))
                    return new CollectedDrop([], [], asyncTaskFactory);
            }
        }
        finally
        {
            if (asyncCapability != IntPtr.Zero)
                ComRelease(asyncCapability);
        }

        return new CollectedDrop([], []);
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075",
        Justification = "Avalonia.Win32.OleDataObjectToDataTransferWrapper._oleDataObject is directly accessed by Avalonia's own ProvideFormats/ProvideItems/Dispose methods and is preserved.")]
    internal static IntPtr TryUnwrapNativeDataObject(IDataTransfer dataTransfer)
    {
        var type = dataTransfer.GetType();
        if (!string.Equals(type.FullName, "Avalonia.Win32.OleDataObjectToDataTransferWrapper", StringComparison.Ordinal))
            return IntPtr.Zero;

        if (!s_oleDataObjectFieldResolved)
        {
            s_oleDataObjectField = type.GetField("_oleDataObject", BindingFlags.Instance | BindingFlags.NonPublic);
            s_oleDataObjectFieldResolved = true;
        }

        if (s_oleDataObjectField?.GetValue(dataTransfer) is IUnknown microComUnknown)
        {
            try
            {
                return MicroComRuntime.GetNativeIntPtr(microComUnknown, owned: false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Drop] Failed to unwrap native IDataObject pointer: {ex.Message}");
            }
        }

        return IntPtr.Zero;
    }

    private static unsafe bool TryBeginAsyncDrop(
        IntPtr nativeDataObject,
        IntPtr asyncCapability,
        string baseDirectory,
        out Func<Task<List<string>>>? asyncTaskFactory)
    {
        asyncTaskFactory = null;

        var startHr = ComStartOperation(asyncCapability, IntPtr.Zero);
        if (startHr < 0)
            return false;

        var iidDataObject = IID_IDataObject;
        var marshalDataHr = CoMarshalInterThreadInterfaceInStream(ref iidDataObject, nativeDataObject, out var marshaledDataObject);
        if (marshalDataHr < 0 || marshaledDataObject == IntPtr.Zero)
        {
            ComEndOperation(asyncCapability, E_FAIL, IntPtr.Zero, DROPEFFECT_NONE);
            return false;
        }

        var iidAsyncCap = IID_IDataObjectAsyncCapability;
        var marshalCapHr = CoMarshalInterThreadInterfaceInStream(ref iidAsyncCap, asyncCapability, out var marshaledAsyncCapability);
        if (marshalCapHr < 0 || marshaledAsyncCapability == IntPtr.Zero)
        {
            ReleaseUnconsumedMarshalStream(marshaledDataObject);
            ComEndOperation(asyncCapability, E_FAIL, IntPtr.Zero, DROPEFFECT_NONE);
            return false;
        }

        asyncTaskFactory = () => RunAsyncOleDropOnBackgroundThreadAsync(
            marshaledDataObject,
            marshaledAsyncCapability,
            baseDirectory);
        return true;
    }

    private static Task<List<string>> RunAsyncOleDropOnBackgroundThreadAsync(
        IntPtr marshaledDataObject,
        IntPtr marshaledAsyncCapability,
        string baseDirectory)
    {
        var tcs = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            var comHr = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
            var shouldUninitialize = comHr is S_OK or S_FALSE;
            var dataObject = IntPtr.Zero;
            var asyncCapability = IntPtr.Zero;
            var paths = new List<string>();
            var succeeded = false;

            try
            {
                var iidData = IID_IDataObject;
                var unmarshalDataHr = CoGetInterfaceAndReleaseStream(marshaledDataObject, ref iidData, out dataObject);
                marshaledDataObject = IntPtr.Zero;

                var iidCap = IID_IDataObjectAsyncCapability;
                var unmarshalCapHr = CoGetInterfaceAndReleaseStream(marshaledAsyncCapability, ref iidCap, out asyncCapability);
                marshaledAsyncCapability = IntPtr.Zero;

                if (unmarshalDataHr >= 0 && dataObject != IntPtr.Zero)
                {
                    // Try CF_HDROP first (New Outlook / Chromium DownloadURL delivers the downloaded
                    // .eml in a temporary chrome_drag* folder — copy it into Lumi's drop directory).
                    if (QueryHasFormat(dataObject, CF_HDROP))
                        paths = ExtractHDropFilesFromDataObject(dataObject, copyToDropDirectory: true, baseDirectory);

                    if (paths.Count == 0 && HasVirtualFileDescriptor(dataObject))
                        paths = ExtractVirtualFilesFromDataObject(dataObject, baseDirectory);

                    succeeded = paths.Count > 0;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Drop] Asynchronous OLE drop failed: {ex.Message}");
            }
            finally
            {
                if (marshaledDataObject != IntPtr.Zero)
                    ReleaseUnconsumedMarshalStream(marshaledDataObject);
                if (marshaledAsyncCapability != IntPtr.Zero)
                    ReleaseUnconsumedMarshalStream(marshaledAsyncCapability);

                if (asyncCapability != IntPtr.Zero)
                {
                    try
                    {
                        ComEndOperation(
                            asyncCapability,
                            succeeded ? S_OK : E_FAIL,
                            IntPtr.Zero,
                            succeeded ? DROPEFFECT_COPY : DROPEFFECT_NONE);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[Drop] IDataObjectAsyncCapability.EndOperation failed: {ex.Message}");
                    }

                    ComRelease(asyncCapability);
                }

                if (dataObject != IntPtr.Zero)
                    ComRelease(dataObject);

                if (shouldUninitialize)
                    CoUninitialize();

                tcs.TrySetResult(paths);
            }
        })
        {
            IsBackground = true,
            Name = "Lumi-OleAsyncDrop"
        };

        thread.Start();
        return tcs.Task;
    }

    private static unsafe bool TryQueryAsyncMode(IntPtr nativeDataObject, out IntPtr asyncCapability)
    {
        asyncCapability = IntPtr.Zero;
        var iid = IID_IDataObjectAsyncCapability;
        if (ComQueryInterface(nativeDataObject, ref iid, out asyncCapability) < 0 || asyncCapability == IntPtr.Zero)
            return false;

        int isAsync = 0;
        if (ComGetAsyncMode(asyncCapability, &isAsync) >= 0 && isAsync != 0)
            return true;

        ComRelease(asyncCapability);
        asyncCapability = IntPtr.Zero;
        return false;
    }

    private static unsafe bool QueryHasFormat(IntPtr nativeDataObject, ushort cfFormat)
    {
        if (cfFormat == 0)
            return false;

        var format = new FORMATETC
        {
            cfFormat = cfFormat,
            ptd = IntPtr.Zero,
            dwAspect = DVASPECT_CONTENT,
            lindex = -1,
            tymed = TYMED_HGLOBAL
        };

        return ComQueryGetData(nativeDataObject, &format) == S_OK;
    }

    private static bool HasVirtualFileDescriptor(IntPtr nativeDataObject)
        => QueryHasFormat(nativeDataObject, CfFileGroupDescriptorW.Value)
           || QueryHasFormat(nativeDataObject, CfFileGroupDescriptorA.Value);

    private static unsafe List<string> ExtractHDropFilesFromDataObject(
        IntPtr nativeDataObject,
        bool copyToDropDirectory,
        string baseDirectory)
    {
        var format = new FORMATETC
        {
            cfFormat = CF_HDROP,
            ptd = IntPtr.Zero,
            dwAspect = DVASPECT_CONTENT,
            lindex = -1,
            tymed = TYMED_HGLOBAL
        };

        var medium = default(STGMEDIUM);
        if (ComGetData(nativeDataObject, &format, &medium) != S_OK)
            return [];

        List<string> sourcePaths;
        try
        {
            if (medium.tymed != TYMED_HGLOBAL || medium.unionmember == IntPtr.Zero)
                return [];

            sourcePaths = ReadHDropPaths(medium.unionmember);
        }
        finally
        {
            ReleaseStgMedium(ref medium);
        }

        if (sourcePaths.Count == 0)
            return [];

        if (!copyToDropDirectory)
            return sourcePaths;

        var dropDirectory = CreateDropDirectory(baseDirectory);
        var copiedPaths = new List<string>(sourcePaths.Count);
        try
        {
            foreach (var sourcePath in sourcePaths)
            {
                try
                {
                    if (File.Exists(sourcePath))
                    {
                        var destinationPath = GetUniqueDestinationPath(dropDirectory, Path.GetFileName(sourcePath));
                        File.Copy(sourcePath, destinationPath, overwrite: false);
                        copiedPaths.Add(destinationPath);
                    }
                    else if (Directory.Exists(sourcePath))
                    {
                        copiedPaths.Add(sourcePath);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[Drop] Failed to copy async dropped file '{sourcePath}': {ex.Message}");
                }
            }
        }
        finally
        {
            if (copiedPaths.Count == 0)
                TryDeleteDirectory(dropDirectory);
        }

        return copiedPaths;
    }

    private static unsafe List<string> ReadHDropPaths(IntPtr hDrop)
    {
        var count = DragQueryFileW(hDrop, 0xFFFFFFFF, null, 0);
        if (count == 0 || count > 1024)
            return [];

        var paths = new List<string>((int)count);
        for (uint i = 0; i < count; i++)
        {
            var charLength = DragQueryFileW(hDrop, i, null, 0);
            if (charLength == 0 || charLength > 32768)
                continue;

            var buffer = new char[charLength + 1];
            fixed (char* ptr = buffer)
            {
                var written = DragQueryFileW(hDrop, i, ptr, charLength + 1);
                if (written > 0)
                {
                    var path = new string(ptr, 0, (int)written);
                    if (File.Exists(path) || Directory.Exists(path))
                        paths.Add(path);
                }
            }
        }

        return paths;
    }

    private static unsafe List<string> ExtractVirtualFilesFromDataObject(IntPtr nativeDataObject, string baseDirectory)
    {
        var descriptors = ReadVirtualFileDescriptors(nativeDataObject);
        if (descriptors.Count == 0)
            return [];

        var fileContentsFormat = CfFileContents.Value;
        if (fileContentsFormat == 0)
            return [];

        var dropDirectory = CreateDropDirectory(baseDirectory);
        var writtenPaths = new List<string>(descriptors.Count);

        try
        {
            for (var index = 0; index < descriptors.Count; index++)
            {
                var descriptor = descriptors[index];
                if (descriptor.IsDirectory)
                    continue;

                var destinationPath = GetUniqueDestinationPath(dropDirectory, descriptor.Name);
                if (TryWriteVirtualFileContents(nativeDataObject, fileContentsFormat, index, descriptor.Size, destinationPath))
                    writtenPaths.Add(destinationPath);
            }
        }
        finally
        {
            if (writtenPaths.Count == 0)
                TryDeleteDirectory(dropDirectory);
        }

        return writtenPaths;
    }

    internal readonly record struct VirtualFileDescriptor(string Name, ulong? Size, bool IsDirectory);

    internal static unsafe List<VirtualFileDescriptor> ReadVirtualFileDescriptors(IntPtr nativeDataObject)
    {
        var cfUnicode = CfFileGroupDescriptorW.Value;
        if (cfUnicode != 0)
        {
            var format = new FORMATETC
            {
                cfFormat = cfUnicode,
                ptd = IntPtr.Zero,
                dwAspect = DVASPECT_CONTENT,
                lindex = -1,
                tymed = TYMED_HGLOBAL
            };

            var medium = default(STGMEDIUM);
            if (ComGetData(nativeDataObject, &format, &medium) == S_OK)
            {
                try
                {
                    if (medium.tymed == TYMED_HGLOBAL && medium.unionmember != IntPtr.Zero)
                        return ParseUnicodeDescriptors(medium.unionmember);
                }
                finally
                {
                    ReleaseStgMedium(ref medium);
                }
            }
        }

        var cfAnsi = CfFileGroupDescriptorA.Value;
        if (cfAnsi != 0)
        {
            var format = new FORMATETC
            {
                cfFormat = cfAnsi,
                ptd = IntPtr.Zero,
                dwAspect = DVASPECT_CONTENT,
                lindex = -1,
                tymed = TYMED_HGLOBAL
            };

            var medium = default(STGMEDIUM);
            if (ComGetData(nativeDataObject, &format, &medium) == S_OK)
            {
                try
                {
                    if (medium.tymed == TYMED_HGLOBAL && medium.unionmember != IntPtr.Zero)
                        return ParseAnsiDescriptors(medium.unionmember);
                }
                finally
                {
                    ReleaseStgMedium(ref medium);
                }
            }
        }

        return [];
    }

    internal static unsafe List<VirtualFileDescriptor> ParseUnicodeDescriptors(IntPtr hGlobal)
    {
        var pointer = GlobalLock(hGlobal);
        if (pointer == IntPtr.Zero)
            return [];

        try
        {
            var availableBytes = (long)GlobalSize(hGlobal);
            if (availableBytes < sizeof(uint))
                return [];

            var count = *(uint*)pointer;
            if (count == 0 || count > 1024
                || sizeof(uint) + (long)count * sizeof(FILEDESCRIPTORW) > availableBytes)
                return [];

            var descriptors = new List<VirtualFileDescriptor>((int)count);
            var items = (FILEDESCRIPTORW*)((byte*)pointer + sizeof(uint));
            for (var i = 0; i < (int)count; i++)
            {
                var item = items[i];
                var len = 0;
                while (len < FILEDESCRIPTORW.FileNameLength && item.cFileName[len] != '\0')
                    len++;

                var name = new string(item.cFileName, 0, len);
                ulong? size = (item.dwFlags & FILEDESCRIPTORW.FD_FILESIZE) != 0
                    ? ((ulong)item.nFileSizeHigh << 32) | item.nFileSizeLow
                    : null;
                var isDirectory = (item.dwFlags & FILEDESCRIPTORW.FD_ATTRIBUTES) != 0
                    && (item.dwFileAttributes & FILEDESCRIPTORW.FILE_ATTRIBUTE_DIRECTORY) != 0;

                descriptors.Add(new VirtualFileDescriptor(name, size, isDirectory));
            }

            return descriptors;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    internal static unsafe List<VirtualFileDescriptor> ParseAnsiDescriptors(IntPtr hGlobal)
    {
        var pointer = GlobalLock(hGlobal);
        if (pointer == IntPtr.Zero)
            return [];

        try
        {
            var availableBytes = (long)GlobalSize(hGlobal);
            if (availableBytes < sizeof(uint))
                return [];

            var count = *(uint*)pointer;
            if (count == 0 || count > 1024
                || sizeof(uint) + (long)count * sizeof(FILEDESCRIPTORA) > availableBytes)
                return [];

            var descriptors = new List<VirtualFileDescriptor>((int)count);
            var items = (FILEDESCRIPTORA*)((byte*)pointer + sizeof(uint));
            for (var i = 0; i < (int)count; i++)
            {
                var item = items[i];
                var len = 0;
                while (len < FILEDESCRIPTORA.FileNameLength && item.cFileName[len] != 0)
                    len++;

                var name = Marshal.PtrToStringAnsi((IntPtr)item.cFileName, len);
                ulong? size = (item.dwFlags & FILEDESCRIPTORW.FD_FILESIZE) != 0
                    ? ((ulong)item.nFileSizeHigh << 32) | item.nFileSizeLow
                    : null;
                var isDirectory = (item.dwFlags & FILEDESCRIPTORW.FD_ATTRIBUTES) != 0
                    && (item.dwFileAttributes & FILEDESCRIPTORW.FILE_ATTRIBUTE_DIRECTORY) != 0;

                descriptors.Add(new VirtualFileDescriptor(name, size, isDirectory));
            }

            return descriptors;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    private static unsafe bool TryWriteVirtualFileContents(
        IntPtr nativeDataObject,
        ushort fileContentsFormat,
        int index,
        ulong? expectedSize,
        string destinationPath)
    {
        // Try a combined TYMED mask first (standard shell convention), then individual media for
        // sources that reject combined masks (Classic Outlook .msg uses TYMED_ISTORAGE; attachments
        // and ZIP archives use TYMED_ISTREAM or TYMED_HGLOBAL).
        ReadOnlySpan<uint> tymedAttempts =
        [
            TYMED_ISTREAM | TYMED_ISTORAGE | TYMED_HGLOBAL,
            TYMED_ISTORAGE,
            TYMED_ISTREAM,
            TYMED_HGLOBAL
        ];

        var medium = default(STGMEDIUM);
        var gotData = false;
        foreach (var tymed in tymedAttempts)
        {
            var format = new FORMATETC
            {
                cfFormat = fileContentsFormat,
                ptd = IntPtr.Zero,
                dwAspect = DVASPECT_CONTENT,
                lindex = index,
                tymed = tymed
            };

            medium = default;
            if (ComGetData(nativeDataObject, &format, &medium) == S_OK)
            {
                if (medium.unionmember != IntPtr.Zero)
                {
                    gotData = true;
                    break;
                }

                ReleaseStgMedium(ref medium);
            }
        }

        if (!gotData)
            return false;

        try
        {
            var ok = medium.tymed switch
            {
                TYMED_ISTORAGE => TryWriteStorageToFile(medium.unionmember, destinationPath),
                TYMED_ISTREAM => TryWriteStreamToFile(medium.unionmember, destinationPath),
                TYMED_HGLOBAL => TryWriteHGlobalToFile(medium.unionmember, expectedSize, destinationPath),
                _ => false
            };

            if (!ok)
                TryDeleteFile(destinationPath);

            return ok;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Drop] Failed to write virtual file index {index} (tymed={medium.tymed}): {ex.Message}");
            TryDeleteFile(destinationPath);
            return false;
        }
        finally
        {
            ReleaseStgMedium(ref medium);
        }
    }

    private static unsafe bool TryWriteStorageToFile(IntPtr sourceStorage, string destinationPath)
    {
        var hr = StgCreateDocfile(
            destinationPath,
            STGM_CREATE | STGM_READWRITE | STGM_SHARE_EXCLUSIVE,
            0,
            out var destStorage);
        if (hr < 0 || destStorage == IntPtr.Zero)
            return false;

        try
        {
            var copyHr = ComStorageCopyTo(sourceStorage, 0, null, IntPtr.Zero, destStorage);
            if (copyHr < 0)
                return false;

            var commitHr = ComStorageCommit(destStorage, STGC_DEFAULT);
            return commitHr >= 0;
        }
        finally
        {
            ComRelease(destStorage);
        }
    }

    private static unsafe bool TryWriteStreamToFile(IntPtr sourceStream, string destinationPath)
    {
        using var fileStream = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            StreamCopyBufferSize);

        var buffer = new byte[StreamCopyBufferSize];
        fixed (byte* bufferPtr = buffer)
        {
            while (true)
            {
                uint bytesRead = 0;
                var hr = ComStreamRead(sourceStream, bufferPtr, (uint)buffer.Length, &bytesRead);
                if (hr < 0)
                    return false;
                if (bytesRead == 0)
                    return true;

                fileStream.Write(buffer, 0, (int)bytesRead);
                if (hr == S_FALSE)
                    return true;
            }
        }
    }

    private static unsafe bool TryWriteHGlobalToFile(IntPtr hGlobal, ulong? expectedSize, string destinationPath)
    {
        var pointer = GlobalLock(hGlobal);
        if (pointer == IntPtr.Zero)
            return false;

        try
        {
            var allocatedSize = (ulong)GlobalSize(hGlobal);
            var byteCount = expectedSize.HasValue ? Math.Min(allocatedSize, expectedSize.Value) : allocatedSize;
            if (byteCount > int.MaxValue)
                return false;

            using var fileStream = new FileStream(
                destinationPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                StreamCopyBufferSize);

            var remaining = (int)byteCount;
            var offset = 0;
            while (remaining > 0)
            {
                var chunk = Math.Min(remaining, StreamCopyBufferSize);
                fileStream.Write(new ReadOnlySpan<byte>((byte*)pointer + offset, chunk));
                offset += chunk;
                remaining -= chunk;
            }

            return true;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    // ── Direct COM vtable helpers (trim-safe, apartment-explicit) ──

    private static unsafe int ComQueryInterface(IntPtr unk, ref Guid iid, out IntPtr ppv)
    {
        ppv = IntPtr.Zero;
        fixed (Guid* pIid = &iid)
        fixed (IntPtr* pOut = &ppv)
        {
            var vtable = *(void***)unk;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtable[0];
            return fn(unk, pIid, pOut);
        }
    }

    private static unsafe uint ComRelease(IntPtr unk)
    {
        var vtable = *(void***)unk;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtable[2];
        return fn(unk);
    }

    private static unsafe int ComGetData(IntPtr dataObject, FORMATETC* format, STGMEDIUM* medium)
    {
        var vtable = *(void***)dataObject;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, FORMATETC*, STGMEDIUM*, int>)vtable[3];
        return fn(dataObject, format, medium);
    }

    private static unsafe int ComQueryGetData(IntPtr dataObject, FORMATETC* format)
    {
        var vtable = *(void***)dataObject;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, FORMATETC*, int>)vtable[5];
        return fn(dataObject, format);
    }

    private static unsafe int ComGetAsyncMode(IntPtr asyncCapability, int* pfIsOpAsync)
    {
        var vtable = *(void***)asyncCapability;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtable[4];
        return fn(asyncCapability, pfIsOpAsync);
    }

    private static unsafe int ComStartOperation(IntPtr asyncCapability, IntPtr pbcReserved)
    {
        var vtable = *(void***)asyncCapability;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtable[5];
        return fn(asyncCapability, pbcReserved);
    }

    private static unsafe int ComEndOperation(IntPtr asyncCapability, int hResult, IntPtr pbcReserved, uint dwEffects)
    {
        var vtable = *(void***)asyncCapability;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, uint, int>)vtable[7];
        return fn(asyncCapability, hResult, pbcReserved, dwEffects);
    }

    private static unsafe int ComStreamRead(IntPtr stream, void* pv, uint cb, uint* pcbRead)
    {
        var vtable = *(void***)stream;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, void*, uint, uint*, int>)vtable[3];
        return fn(stream, pv, cb, pcbRead);
    }

    private static unsafe int ComStorageCopyTo(IntPtr storage, uint ciidExclude, Guid* rgiidExclude, IntPtr snbExclude, IntPtr destStorage)
    {
        var vtable = *(void***)storage;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, IntPtr, IntPtr, int>)vtable[7];
        return fn(storage, ciidExclude, rgiidExclude, snbExclude, destStorage);
    }

    private static unsafe int ComStorageCommit(IntPtr storage, uint grfCommitFlags)
    {
        var vtable = *(void***)storage;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)vtable[9];
        return fn(storage, grfCommitFlags);
    }

    // ── Win32 structs and P/Invoke declarations ──

    [StructLayout(LayoutKind.Sequential)]
    internal struct FORMATETC
    {
        public ushort cfFormat;
        public IntPtr ptd;
        public uint dwAspect;
        public int lindex;
        public uint tymed;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct STGMEDIUM
    {
        public uint tymed;
        public IntPtr unionmember;
        public IntPtr pUnkForRelease;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal unsafe struct FILEDESCRIPTORW
    {
        public const uint FD_ATTRIBUTES = 0x00000004;
        public const uint FD_FILESIZE = 0x00000040;
        public const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
        public const int FileNameLength = 260;

        public uint dwFlags;
        public Guid clsid;
        public int sizelCx;
        public int sizelCy;
        public int pointlX;
        public int pointlY;
        public uint dwFileAttributes;
        public uint ftCreationTimeLow;
        public uint ftCreationTimeHigh;
        public uint ftLastAccessTimeLow;
        public uint ftLastAccessTimeHigh;
        public uint ftLastWriteTimeLow;
        public uint ftLastWriteTimeHigh;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public fixed char cFileName[FileNameLength];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct FILEDESCRIPTORA
    {
        public const int FileNameLength = 260;

        public uint dwFlags;
        public Guid clsid;
        public int sizelCx;
        public int sizelCy;
        public int pointlX;
        public int pointlY;
        public uint dwFileAttributes;
        public uint ftCreationTimeLow;
        public uint ftCreationTimeHigh;
        public uint ftLastAccessTimeLow;
        public uint ftLastAccessTimeHigh;
        public uint ftLastWriteTimeLow;
        public uint ftLastWriteTimeHigh;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public fixed byte cFileName[FileNameLength];
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern ushort RegisterClipboardFormatW(string lpszFormat);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);

    [DllImport("ole32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StgCreateDocfile(string pwcsName, uint grfMode, uint reserved, out IntPtr ppstgOpen);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoMarshalInterThreadInterfaceInStream(ref Guid riid, IntPtr pUnk, out IntPtr ppStm);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoGetInterfaceAndReleaseStream(IntPtr pStm, ref Guid riid, out IntPtr ppv);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoReleaseMarshalData(IntPtr pStm);

    private static void ReleaseUnconsumedMarshalStream(IntPtr stream)
    {
        if (stream == IntPtr.Zero)
            return;

        CoReleaseMarshalData(stream);
        ComRelease(stream);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nuint GlobalSize(IntPtr hMem);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern unsafe uint DragQueryFileW(IntPtr hDrop, uint iFile, char* lpszFile, uint cch);
}
#endif
