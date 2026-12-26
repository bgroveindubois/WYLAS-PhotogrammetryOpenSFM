using System.Text.Json;

namespace Wylas.Gnss.Core.Photogrammetry;

public static partial class OpenSfmInitialWorker
{
    internal const string FlightFitEvidence = "flight-brown.json";

    internal static string? FlightFitSkip(CameraGroupManifest roster, bool exact)
    {
        if (roster.FixedIntrinsics) return "Using the operator's approved lens assignment.";
        if (!exact) return "Weighted camera adjustment selected. Flight Brown requires RTK position lock.";
        if (roster.Groups.Length == 0 || roster.Groups.Any(g => g.Group.Key is null or { IsDewarped: true }))
            return "Missing flight or lens identity, or lens correction already applied in the JPEG.";
        if (roster.Groups.Any(g => g.Group.ImageNames.Count < 12))
            return "Automatic Brown needs at least twelve photos per camera and flight group.";
        return null;
    }

    private static async Task FitFlightBrownAsync(OpenSfmInitialRuntime runtime, string exactPackage, string run,
        OpenSfmResourceLimits? resources, CancellationToken token, List<StageRun> stages, IProgress<string>? progress)
    {
        // No modifications to the accepted source images, sparse track measurements or other projects.
        var assembly = typeof(OpenSfmInitialWorker).Assembly;
        string trial = Path.Combine(run, "brown-candidate");
        string logs = Path.Combine(run, "engine-logs");
        async Task<string> Extract(string name)
        {
            string path = Path.Combine(logs, name);
            using var source = assembly.GetManifestResourceStream($"{typeof(OpenSfmInitialWorker).Namespace}.{name}")
                ?? throw new InvalidDataException($"Missing flight calibration component: {name}");
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(file, token).ConfigureAwait(false);
            return path;
        }

        progress?.Report("Calibrating the optical center and Brown distortion for this flight");
        string fitter = await Extract("OpenSfmFlightBrown.py").ConfigureAwait(false);
        string solver = await Extract("refit_locked_lens.py").ConfigureAwait(false);
        stages.Add(await RunProcessAsync(runtime, run, "flight-brown-calibration",
            ["-s", "-B", fitter, run, trial, solver], token, resources).ConfigureAwait(false));

        Directory.CreateDirectory(Path.Combine(trial, "engine-logs"));
        progress?.Report("Rebuilding sparse geometry with the fitted Brown lenses");
        stages.Add(await RunProcessAsync(runtime, trial, "reconstruct-brown",
            ["-s", "-B", "-c", Launcher, runtime.CanonicalTrialPackageDirectory ?? "", runtime.EntryPoint, "reconstruct", trial],
            token, resources).ConfigureAwait(false));
        progress?.Report("Checking the Brown solve against the locked camera centers");
        stages.Add(await RunExactCameraPositionTrialAsync(runtime, exactPackage, trial, resources, token).ConfigureAwait(false));

        using var seed = OpenJson(Path.Combine(run, "reconstruction.json"));
        using var candidate = OpenJson(Path.Combine(trial, "reconstruction.json"));
        var oldShots = seed.RootElement[0].GetProperty("shots");
        var model = candidate.RootElement[0];
        var newShots = model.GetProperty("shots");
        if (oldShots.EnumerateObject().Count() != newShots.EnumerateObject().Count())
            throw new InvalidDataException("Brown calibration changed the registered camera count. Review camera coverage.");
        foreach (var prior in oldShots.EnumerateObject())
        {
            if (!newShots.TryGetProperty(prior.Name, out var updated) ||
                prior.Value.GetProperty("camera").GetString() != updated.GetProperty("camera").GetString() ||
                !prior.Value.GetProperty("gps_position").EnumerateArray().Select(Number)
                    .SequenceEqual(updated.GetProperty("gps_position").EnumerateArray().Select(Number)))
                throw new InvalidDataException("The Brown reconstruction changed a flight member or RTK prior.");
        }
        using var frozen = OpenJson(Path.Combine(trial, "camera_models.json"));
        foreach (var lens in model.GetProperty("cameras").EnumerateObject())
        {
            if (lens.Value.GetProperty("projection_type").GetString() != "brown" ||
                !frozen.RootElement.TryGetProperty(lens.Name, out var expected))
                throw new InvalidDataException("The camera was not reconstructed with its fitted Brown model.");
            foreach (var term in new[] { "focal_x","focal_y","c_x","c_y","k1","k2","k3","p1","p2" })
                if (Math.Abs(Number(lens.Value.GetProperty(term))-Number(expected.GetProperty(term))) > 1e-10)
                    throw new InvalidDataException($"The second pass changed the locked lens · {term}");
        }
        using var fit = OpenJson(Path.Combine(trial, FlightFitEvidence));
        var data = fit.RootElement;
        if (data.GetProperty("tracksSha256").GetString() != await HashFileAsync(Path.Combine(run, "tracks.csv"), token) ||
            data.GetProperty("initialLockedSha256").GetString() != await HashFileAsync(Path.Combine(run, "reconstruction.json"), token) ||
            data.GetProperty("frozenModelsSha256").GetString() != await HashFileAsync(Path.Combine(trial, "camera_models.json"), token) ||
            data.GetProperty("solverSha256").GetString() != await HashFileAsync(solver, token))
            throw new InvalidDataException("Calibration inputs changed during the second pass.");
        // The surrounding worker publishes only after review, stats and receipt verification succeed.
        string seedFolder = Path.Combine(run, "perspective-bootstrap");
        Directory.CreateDirectory(seedFolder);
        foreach (string file in new[] { "camera_models.json", "pre-lock-reconstruction.json",
                     "reconstruction.json", "exact-camera-position-lock.json", "reference_lla.json" })
        {
            string path = Path.Combine(run, file);
            File.Move(path, Path.Combine(seedFolder, file));
            File.Move(Path.Combine(trial, file), path);
        }
        File.Move(Path.Combine(trial, FlightFitEvidence), Path.Combine(run, FlightFitEvidence));
    }
}
