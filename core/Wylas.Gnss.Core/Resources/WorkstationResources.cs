using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Wylas.Gnss.Core.Resources;

public enum WorkloadRole { Studio, Research }

public sealed record WorkstationSnapshot(
    int LogicalProcessors,
    int ActiveWorkers,
    double? CpuUsagePercent,
    long AvailableMemoryBytes,
    long TotalMemoryBytes,
    long AvailableDiskBytes,
    long TotalDiskBytes,
    long WorkerPeakWorkingSetBytes,
    double WorkerCpuMilliseconds);

internal interface IWorkstationProbe : IDisposable
{
    WorkstationSnapshot Capture(int activeWorkers);
}

internal sealed class WindowsWorkstationProbe(string workspace) : IWorkstationProbe
{
    private readonly Process worker = Process.GetCurrentProcess();
    private (ulong Idle, ulong Total)? previousCpu;

    public WorkstationSnapshot Capture(int activeWorkers)
    {
        var memory = new WindowsWorkstation.MemoryStatus { Length = (uint)Marshal.SizeOf<WindowsWorkstation.MemoryStatus>() };
        if (!WindowsWorkstation.GlobalMemoryStatusEx(ref memory))
            throw new IOException("Windows could not measure available physical memory.");
        if (!WindowsWorkstation.GetDiskFreeSpaceEx(workspace, out var freeDisk, out var diskSize, out _))
            throw new IOException("Windows could not measure free space on the workspace volume.");

        double? usage = null;
        if (WindowsWorkstation.GetSystemTimes(out var idle, out var kernel, out var user))
        {
            var total = kernel + user;
            if (previousCpu is { } previous && total > previous.Total && idle >= previous.Idle)
                usage = Math.Clamp(100.0 * (1.0 - (double)(idle - previous.Idle) / (total - previous.Total)), 0, 100);
            previousCpu = (idle, total);
        }

        worker.Refresh();
        return new WorkstationSnapshot(
            Environment.ProcessorCount, activeWorkers, usage,
            checked((long)memory.AvailablePhysical), checked((long)memory.TotalPhysical),
            checked((long)freeDisk), checked((long)diskSize), worker.PeakWorkingSet64,
            worker.TotalProcessorTime.TotalMilliseconds);
    }

    public void Dispose() => worker.Dispose();
}

internal static class WindowsWorkstation
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeBytesAvailable,
        out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetSystemTimes(out ulong idleTime, out ulong kernelTime, out ulong userTime);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPriorityClass(IntPtr process, uint priorityClass);

    internal static string ApplyWorkerPriority(WorkloadRole role)
    {
        const uint backgroundProcess = 0x00100000;
        const uint belowNormalProcess = 0x00004000;
        if (role == WorkloadRole.Research && SetPriorityClass(GetCurrentProcess(), backgroundProcess))
            return "Windows background CPU and I/O priority applied.";
        if (SetPriorityClass(GetCurrentProcess(), belowNormalProcess))
            return role == WorkloadRole.Studio ? "Windows below-normal CPU priority applied."
                : "Windows background I/O priority unavailable. Below-normal CPU priority applied.";
        return "Windows worker priority could not be lowered. The shared catalog lane remains bounded.";
    }
}
