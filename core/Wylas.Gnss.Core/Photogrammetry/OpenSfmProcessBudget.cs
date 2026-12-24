using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Wylas.Gnss.Core.Photogrammetry;

/// <summary>Holds the Windows job that constrains a photogrammetry stage and child processes.</summary>
internal sealed class OpenSfmProcessBudget : IDisposable
{
    private const uint LimitAffinity = 0x00000010;
    private const uint LimitJobMemory = 0x00000200;
    private const uint KillOnJobClose = 0x00002000;
    private const int ExtendedLimitInformationClass = 9;
    private const int CpuRateInformationClass = 15;
    private const uint CpuRateEnable = 0x1;
    private const uint CpuRateHardCap = 0x4;
    private const ushort AllProcessorGroups = ushort.MaxValue;
    private const ulong BytesPerGiB = 1UL << 30;
    private readonly SafeFileHandle? job;

    private OpenSfmProcessBudget(SafeFileHandle? job) => this.job = job;

    /// <summary>The caller owns and stops the launched process if Windows refuses a requested limit.</summary>
    internal static OpenSfmProcessBudget Attach(Process process, OpenSfmResourceLimits limits)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.MaximumCpuThreads is null && limits.MaximumRamGiB is null)
            return new OpenSfmProcessBudget(null);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Photogrammetry CPU and memory limits require a Windows worker job.");
        if (limits.MaximumCpuThreads is <= 0 || limits.MaximumRamGiB is <= 0)
            throw new ArgumentOutOfRangeException(nameof(limits), "CPU and memory limits must be positive.");
        if (limits.UsesWorkstationDefaults &&
            OpenSfmResourceLimits.Detect().AvailableRamGiB is < OpenSfmResourceLimits.MinimumAutomaticFreeRamGiB)
            throw new InvalidOperationException("The automatic photogrammetry budget needs at least 1.25 GiB of available RAM.");

        var processHandle = process.SafeHandle;
        var info = new ExtendedLimitInformation();
        uint cpuRate = 0;
        info.Basic.LimitFlags = KillOnJobClose;
        if (limits.MaximumCpuThreads is int maximumCpuThreads)
        {
            if (GetActiveProcessorGroupCount() == 1)
            {
                if (!GetProcessAffinityMask(processHandle, out nuint currentMask, out nuint systemMask))
                    throw WindowsError("read the worker's current CPU affinity");
                info.Basic.Affinity = SelectMask(currentMask & systemMask, maximumCpuThreads);
                if (info.Basic.Affinity == 0)
                    throw new InvalidOperationException("Windows did not report any processors available for the worker CPU limit.");
                info.Basic.LimitFlags |= LimitAffinity;
            }
            else
            {
                uint active = GetActiveProcessorCount(AllProcessorGroups);
                if (active == 0)
                    throw WindowsError("read the number of active logical processors");
                cpuRate = CpuRate(maximumCpuThreads, active);
            }
        }
        if (limits.MaximumRamGiB is int maximumRamGiB)
        {
            ulong bytes = (ulong)maximumRamGiB * BytesPerGiB;
            if (bytes > nuint.MaxValue)
                throw new InvalidOperationException("The memory limit exceeds the address range of this Windows worker.");
            info.JobMemoryLimit = (nuint)bytes;
            info.Basic.LimitFlags |= LimitJobMemory;
        }

        var handle = CreateJobObject(IntPtr.Zero, null);
        try
        {
            if (handle.IsInvalid)
                throw WindowsError("create the worker budget job");
            if (!SetInformationJobObject(handle, ExtendedLimitInformationClass, ref info, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
                throw WindowsError("configure the worker CPU or memory limit");
            if (cpuRate > 0)
                SetCpuRate(handle, cpuRate);
            if (!AssignProcessToJobObject(handle, processHandle))
                throw WindowsError("apply the worker CPU or memory limit");
            if ((info.Basic.LimitFlags & LimitAffinity) != 0)
            {
                if (!GetProcessAffinityMask(processHandle, out nuint effectiveMask, out _))
                    throw WindowsError("verify the worker's effective CPU affinity");
                if (effectiveMask == 0 || (effectiveMask & ~info.Basic.Affinity) != 0)
                    throw new InvalidOperationException("Windows did not apply the requested worker CPU limit.");
            }
            return new OpenSfmProcessBudget(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public void Dispose() => job?.Dispose();

    // Windows specifies the job's CPU cycle quota in hundredths of one percent.
    internal static uint CpuRate(int threads, uint activeProcessors) =>
        (uint)Math.Clamp((long)threads * 10_000 / activeProcessors, 1, 10_000);

    private static void SetCpuRate(SafeFileHandle handle, uint rate)
    {
        const uint flags = CpuRateEnable | CpuRateHardCap;
        var info = new CpuRateInformation { ControlFlags = flags, Rate = rate };
        uint size = (uint)Marshal.SizeOf<CpuRateInformation>();
        if (!SetInformationJobObject(handle, CpuRateInformationClass, ref info, size))
            throw WindowsError("configure the worker CPU rate limit across processor groups");
        if (!QueryInformationJobObject(handle, CpuRateInformationClass, out var effective, size, IntPtr.Zero))
            throw WindowsError("verify the worker CPU rate limit across processor groups");
        if ((effective.ControlFlags & flags) != flags || effective.Rate != rate)
            throw new InvalidOperationException("Windows did not apply the requested worker CPU rate limit.");
    }

    // Clear the lowest available bit on each iteration, then take the difference.
    internal static nuint SelectMask(nuint available, int maximum)
    {
        nuint remainder = available;
        for (int count = 0; count < maximum && remainder != 0; count++)
            remainder &= remainder - 1;
        return available & ~remainder;
    }

    private static InvalidOperationException WindowsError(string operation)
    {
        var error = new Win32Exception(Marshal.GetLastPInvokeError());
        return new InvalidOperationException($"Windows could not {operation}. {error.Message}", error);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long ProcessTimeLimit, JobTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CpuRateInformation
    {
        public uint ControlFlags, Rate;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass,
        ref ExtendedLimitInformation info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass,
        ref CpuRateInformation info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass,
        out CpuRateInformation info, uint infoLength, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll")]
    private static extern ushort GetActiveProcessorGroupCount();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetActiveProcessorCount(ushort group);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(SafeProcessHandle process, out nuint processMask, out nuint systemMask);
}
