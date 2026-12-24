using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Resources;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed record OpenSfmWorkstationCapacity(int LogicalProcessors, double? TotalRamGiB, double? AvailableRamGiB);

/// <summary>Explicit workstation limits for an OpenSfM run. Null settings keep the pinned engine defaults.</summary>
public sealed record OpenSfmResourceLimits(int? MaximumCpuThreads = null, int? MaximumRamGiB = null,
    int? MaximumGpuImageDimension = null, int? GpuDepthJobsPerDevice = null, int? GpuOrthoCachePercent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaximumOperationHours = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool UseAutomaticWorkstationBudget = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? NoOperationTimeLimit = null)
{
    public const int WorkstationDefaultPercent = 80;
    public const int MaximumAllowedOperationHours = 168;
    internal const long BytesPerGiB = 1024L * 1024 * 1024;
    internal const double MinimumAutomaticFreeRamGiB = 100.0 / WorkstationDefaultPercent;
    internal int CpuWorkers => MaximumCpuThreads ?? 1;
    internal bool HasProcessBudget => MaximumCpuThreads is not null || MaximumRamGiB is not null;
    internal bool UsesWorkstationDefaults { get; init; }
    internal TimeSpan? OperationTimeoutOverride => MaximumOperationHours switch
    {
        null => null,
        int hours when hours is >= 1 and <= MaximumAllowedOperationHours => TimeSpan.FromHours(hours),
        _ => throw new ArgumentOutOfRangeException(nameof(MaximumOperationHours),
            $"Choose 1 to {MaximumAllowedOperationHours} hours per engine operation.")
    };

    /// <summary>Resolve stored preferences into the limits for the current workstation.</summary>
    public static OpenSfmResourceLimits? ResolvePreferences(OpenSfmResourceLimits? preferences, OpenSfmWorkstationCapacity capacity)
    {
        if (preferences is null || preferences.UseAutomaticWorkstationBudget)
            return WorkstationDefaults(capacity) with
            {
                MaximumOperationHours = preferences?.MaximumOperationHours,
                NoOperationTimeLimit = preferences?.NoOperationTimeLimit
            };
        return preferences == new OpenSfmResourceLimits() ? null : preferences;
    }

    /// <summary>Derives automatic Studio limits from the workstation's measured capacity.</summary>
    public static OpenSfmResourceLimits WorkstationDefaults(OpenSfmWorkstationCapacity capacity)
    {
        ArgumentNullException.ThrowIfNull(capacity);
        int threads = Math.Max(1, (int)((long)capacity.LogicalProcessors * WorkstationDefaultPercent / 100));
        double? installed = capacity.TotalRamGiB is double total && double.IsFinite(total) && total >= 1 ? total : null;
        double? available = capacity.AvailableRamGiB is double free && double.IsFinite(free) && free >= 0 ? free : null;
        double? usable = installed is { } installedGiB && available is { } availableGiB
            ? Math.Min(installedGiB, availableGiB) : available ?? installed;
        int? ram = usable is { } gib ? (int)Math.Clamp(Math.Floor(gib * WorkstationDefaultPercent / 100), 1, int.MaxValue) : null;
        return new(threads, ram, GpuOrthoCachePercent: WorkstationDefaultPercent) { UsesWorkstationDefaults = true };
    }

    public static OpenSfmWorkstationCapacity Detect()
    {
        int cores = Environment.ProcessorCount;
        if (!OperatingSystem.IsWindows())
            return new(cores, null, null);
        var memory = new WindowsWorkstation.MemoryStatus { Length = (uint)Marshal.SizeOf<WindowsWorkstation.MemoryStatus>() };
        return WindowsWorkstation.GlobalMemoryStatusEx(ref memory)
            ? new(cores, memory.TotalPhysical / (double)BytesPerGiB, memory.AvailablePhysical / (double)BytesPerGiB)
            : new(cores, null, null);
    }

    public void Validate()
    {
        _ = OperationTimeoutOverride;
        if (NoOperationTimeLimit == true && MaximumOperationHours.HasValue)
            throw new ArgumentOutOfRangeException(nameof(NoOperationTimeLimit), "Choose either an operation time limit or no elapsed-time limit.");
        var capacity = Detect();
        if (MaximumCpuThreads is int cores && (cores < 1 || cores > capacity.LogicalProcessors))
            throw new ArgumentOutOfRangeException(nameof(MaximumCpuThreads), $"Choose 1 to {capacity.LogicalProcessors} logical processors.");
        if (MaximumRamGiB is int gib && (gib < 1 || capacity.TotalRamGiB is double total && gib > total))
            throw new ArgumentOutOfRangeException(nameof(MaximumRamGiB), "Choose at least 1 GiB within the workstation's installed RAM.");
        if (MaximumGpuImageDimension is < 320 or > 3200)
            throw new ArgumentOutOfRangeException(nameof(MaximumGpuImageDimension), "Choose a GPU image ceiling of 320 to 3,200 pixels.");
        if (GpuDepthJobsPerDevice is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(GpuDepthJobsPerDevice), "Choose 1 to 3 concurrent depth jobs per GPU.");
        if (GpuOrthoCachePercent is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(GpuOrthoCachePercent), "Choose 0 to 100 percent for the orthomosaic cache ceiling.");
    }

    internal void ApplyEnvironment(IDictionary<string, string?> environment)
    {
        if (GpuDepthJobsPerDevice is int jobs)
            environment["WYLAS_OPENSFM_GPU_DEPTH_JOBS"] = jobs.ToString(CultureInfo.InvariantCulture);
    }
}
