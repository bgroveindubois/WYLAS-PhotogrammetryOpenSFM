namespace Wylas.Gnss.Core.Photogrammetry;

public sealed partial record OpenSfmInitialRuntime
{
    internal const string ExactTrialWheelName = "opensfm-0.5.2-cp310-cp310-win_amd64.whl";

    internal static string ExactTrialDirectory(string buildDirectory) =>
        Path.Combine(buildDirectory, "experiments", "exact-camera-position");

    public static bool HasExactCameraPositionTrial(string buildDirectory)
    {
        string directory = ExactTrialDirectory(buildDirectory);
        return File.Exists(Path.Combine(directory, ExactTrialWheelName)) &&
            File.Exists(Path.Combine(directory, "package", "opensfm", "pysfm.cp310-win_amd64.pyd"));
    }
}

public static partial class OpenSfmInitialWorker
{
    private const string TrialLockWheelSha256 = "7c34c15d67a47d004f87f851f0ce90ecf883af4881625a0a724759a473926f44";
    private const string TrialLockResource = "Wylas.Gnss.Core.Photogrammetry.OpenSfmExactCameraPosition.py";

    private static async Task<string> VerifyExactCameraPositionTrialAsync(OpenSfmInitialRuntime runtime, byte[]? fittingControl,
        CancellationToken token)
    {
        if (runtime.CanonicalTrialPackageDirectory is null || fittingControl is not null)
            throw new InvalidOperationException("Camera geolocation locking requires the canonical imagery runtime and an adjustment against camera priors.");
        string build = Path.GetDirectoryName(Path.GetDirectoryName(runtime.PythonExecutable))!;
        if (!OpenSfmInitialRuntime.HasExactCameraPositionTrial(build))
            throw new InvalidOperationException("The camera position-lock runtime is missing. Extract the complete Studio package with the position-lock worker.");
        string directory = OpenSfmInitialRuntime.ExactTrialDirectory(build);
        string wheel = Path.Combine(directory, OpenSfmInitialRuntime.ExactTrialWheelName);
        if (await HashFileAsync(wheel, token).ConfigureAwait(false) != TrialLockWheelSha256)
            throw new InvalidDataException("The camera position-lock wheel differs from its verified build.");
        string package = Path.Combine(directory, "package");
        await VerifyPackageAsync(wheel, package, token).ConfigureAwait(false);
        return package;
    }

    private static async Task<StageRun> RunExactCameraPositionTrialAsync(OpenSfmInitialRuntime runtime, string package,
        string run, OpenSfmResourceLimits? resources, CancellationToken token)
    {
        using var source = typeof(OpenSfmInitialWorker).Assembly.GetManifestResourceStream(TrialLockResource)
            ?? throw new InvalidOperationException("The camera position lock worker is missing from this build.");
        string script = Path.Combine(run, "engine-logs", "exact-camera-position-lock.py");
        await using (var target = new FileStream(script, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await source.CopyToAsync(target, token).ConfigureAwait(false);
        return await RunProcessAsync(runtime, run, "exact-camera-position-lock",
            ["-s", "-B", "-c", Launcher, package, script, run], token, resources).ConfigureAwait(false);
    }
}
