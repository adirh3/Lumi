using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lumi.MemoryDiagnostics;

/// <summary>Windows private residency, sampled without collecting GC or touching dump pages.</summary>
internal static class MemoryProcessProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MachineMemory
    {
        public uint Size, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [SupportedOSPlatform("windows")]
    public static MemoryMachineSample CaptureMachine()
    {
        var memory = new MachineMemory { Size = (uint)Marshal.SizeOf<MachineMemory>() };
        if (!GlobalMemoryStatusEx(ref memory) || !GetSystemTimes(out var idle, out var kernel, out var user))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot record memory-regression machine pressure.");
        return new(memory.Load, checked((long)memory.TotalPhysical), checked((long)memory.AvailablePhysical),
            idle, checked(kernel + user));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCounters
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
        public nuint PrivateUsage, PrivateWorkingSetSize, SharedCommitUsage;
    }

    private const int SystemProcessInformationClass = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorInvalidParameter = 87;

    internal readonly record struct ProcessSnapshotEntry(
        int ProcessId,
        int ParentProcessId,
        long CreatedAt,
        string Name);

    internal readonly record struct ProcessMemoryMeasurement(
        long CreatedAt,
        long PrivateWorkingSetBytes,
        long WorkingSetBytes,
        long PrivateBytes);

    internal readonly record struct ProcessProbeResult(
        ProcessMemoryMeasurement? Measurement,
        int Win32Error,
        string? Stage);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemProcessInformation
    {
        public uint NextEntryOffset;
        public uint NumberOfThreads;
        public long WorkingSetPrivateSize;
        public uint HardFaultCount;
        public uint NumberOfThreadsHighWatermark;
        public ulong CycleTime;
        public long CreateTime;
        public long UserTime;
        public long KernelTime;
        public ushort ImageNameLength;
        public ushort ImageNameMaximumLength;
        public nint ImageNameBuffer;
        public int BasePriority;
        public nint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
    }

    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<MemoryProcessSample> Capture(int rootId)
        => CaptureFromSnapshot(rootId, ReadProcessSnapshot(), MeasureProcess);

    internal static IReadOnlyList<MemoryProcessSample> CaptureFromSnapshot(
        int rootId,
        IReadOnlyList<ProcessSnapshotEntry> entries,
        Func<int, ProcessProbeResult> measureProcess)
    {
        var root = entries.SingleOrDefault(entry => entry.ProcessId == rootId);
        if (root.ProcessId == 0)
            throw new InvalidOperationException("The memory check process is no longer in the process snapshot.");
        var pending = new Queue<(ProcessSnapshotEntry Entry, long ParentStarted)>();
        pending.Enqueue((root, 0));
        var seen = new HashSet<int>();
        var samples = new List<MemoryProcessSample>();
        while (pending.TryDequeue(out var candidate))
        {
            var entry = candidate.Entry;
            if (!seen.Add(entry.ProcessId))
                continue;
            // A reused parent PID does not make an older orphan process this instance's child;
            // filter it before OpenProcess so inaccessible system/PPL processes do not fail capture.
            if (entry.ProcessId != rootId && entry.CreatedAt < candidate.ParentStarted)
                continue;

            var probe = measureProcess(entry.ProcessId);
            if (probe.Measurement is not { } measured)
            {
                // A transient child that exited between the snapshot and OpenProcess has no live residency.
                if (entry.ProcessId != rootId && probe.Win32Error == ErrorInvalidParameter)
                    continue;
                throw new Win32Exception(probe.Win32Error, $"{probe.Stage} {entry.ProcessId}.");
            }

            // Re-verify process lifetime on the opened handle in case the PID was recycled after the snapshot.
            if (entry.ProcessId != rootId
                && (measured.CreatedAt < candidate.ParentStarted
                    || (entry.CreatedAt > 0 && measured.CreatedAt != entry.CreatedAt)))
                continue;

            samples.Add(new(entry.ProcessId, entry.ParentProcessId, entry.Name,
                measured.PrivateWorkingSetBytes, measured.WorkingSetBytes, measured.PrivateBytes));
            foreach (var child in entries.Where(child =>
                         child.ProcessId != 0
                         && child.ParentProcessId == entry.ProcessId
                         && child.CreatedAt >= measured.CreatedAt))
                pending.Enqueue((child, measured.CreatedAt));
        }
        if (!samples.Any(sample => sample.ProcessId == rootId))
            throw new InvalidOperationException("The memory check process is no longer in the process snapshot.");
        return samples;
    }

    [SupportedOSPlatform("windows")]
    private static List<ProcessSnapshotEntry> ReadProcessSnapshot()
    {
        var length = 512 * 1024;
        nint buffer = 0;
        try
        {
            var status = 0;
            for (var attempt = 0; attempt < 8; attempt++)
            {
                buffer = Marshal.AllocHGlobal(length);
                status = NtQuerySystemInformation(SystemProcessInformationClass, buffer, length, out var needed);
                if (status != StatusInfoLengthMismatch)
                    break;
                Marshal.FreeHGlobal(buffer);
                buffer = 0;
                length = Math.Max(needed + 65536, length * 2);
            }
            if (status != 0)
                throw new Win32Exception((int)RtlNtStatusToDosError(status), "Cannot enumerate Windows processes.");

            var entries = new List<ProcessSnapshotEntry>();
            var minEntrySize = Marshal.SizeOf<SystemProcessInformation>();
            var offset = 0;
            while (offset >= 0 && offset + minEntrySize <= length)
            {
                var current = buffer + offset;
                var info = Marshal.PtrToStructure<SystemProcessInformation>(current);
                var pid = unchecked((int)info.UniqueProcessId);
                var ppid = unchecked((int)info.InheritedFromUniqueProcessId);
                var name = info.ImageNameBuffer != 0 && info.ImageNameLength > 0
                    ? Marshal.PtrToStringUni(info.ImageNameBuffer, info.ImageNameLength / 2) ?? ""
                    : "";
                entries.Add(new(pid, ppid, info.CreateTime, name));
                if (info.NextEntryOffset == 0)
                    break;
                offset = checked(offset + (int)info.NextEntryOffset);
            }
            return entries;
        }
        finally
        {
            if (buffer != 0)
                Marshal.FreeHGlobal(buffer);
        }
    }

    [SupportedOSPlatform("windows")]
    private static ProcessProbeResult MeasureProcess(int processId)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process == 0)
            return new(null, Marshal.GetLastWin32Error(), "Cannot measure owned process");
        try
        {
            if (!GetProcessTimes(process, out var started, out _, out _, out _))
                return new(null, Marshal.GetLastWin32Error(), "Cannot verify process lifetime for");
            var counters = new MemoryCounters { Size = (uint)Marshal.SizeOf<MemoryCounters>() };
            if (!K32GetProcessMemoryInfo(process, ref counters, counters.Size))
                return new(null, Marshal.GetLastWin32Error(), "Cannot read memory for owned process");
            return new(new ProcessMemoryMeasurement(
                started,
                checked((long)counters.PrivateWorkingSetSize),
                checked((long)counters.WorkingSetSize),
                checked((long)counters.PrivateUsage)), 0, null);
        }
        finally { CloseHandle(process); }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, nint buffer, int length, out int returnLength);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(nint process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(nint process, ref MemoryCounters counters, uint size);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MachineMemory memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}
