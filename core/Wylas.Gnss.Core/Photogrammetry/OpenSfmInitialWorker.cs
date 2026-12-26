using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed partial record OpenSfmInitialRuntime(string PythonExecutable, string EntryPoint, string WheelPath,
    string? CanonicalTrialPackageDirectory = null)
{
    public static OpenSfmInitialRuntime FromBuildDirectory(string directory, bool canonicalTrial = false)
    {
        string path = Path.GetFullPath(directory);
        if (canonicalTrial)
        {
            string candidate = Path.Combine(path, "determinism-v2", "bootstrap-order");
            return new(Path.Combine(path, "runtime", "python.exe"),
                Path.Combine(candidate, "OpenSfM-" + OpenSfmInitialWorker.SourceCommit, "bin", "opensfm_main.py"),
                Path.Combine(candidate, "wheels", "opensfm-0.5.2-cp310-cp310-win_amd64.whl"),
                Path.Combine(candidate, "package"));
        }
        return new(Path.Combine(path, "runtime", "python.exe"),
            Path.Combine(path, "compat-src", "OpenSfM-" + OpenSfmInitialWorker.SourceCommit, "bin", "opensfm_main.py"),
            Path.Combine(path, "built-compat", "opensfm-0.5.2-cp310-cp310-win_amd64.whl"));
    }
}

public sealed record OpenSfmInitialResult(
    string RunDirectory, int CameraCount, int SparsePointCount, double MeanReprojectionErrorPixels,
    string ReconstructionPath, string StatisticsPath, string ReportPath, OpenSfmCalibrationSummary? Calibration = null,
    string? CalibrationReviewSha256 = null, string? GeographicCameraCsvSha256 = null,
    string[]? UnregisteredImages = null, string? GridCameraCsvSha256 = null, string? GridCameraReferenceSha256 = null)
{
    public string ReceiptPath => Path.Combine(RunDirectory, "initial-run.json");
    internal LinearUnit? GridHorizontalUnit { get; init; }
    public string? CameraGroupsSha256 { get; init; }
    public bool? FixedCameraIntrinsics { get; init; }
    public string? FlightLensStatus { get; init; }
}

/// <summary>Runs the pinned OpenSfM sparse stages and retains review artifacts without qualifying them.</summary>
public static partial class OpenSfmInitialWorker
{
    public const string SourceCommit = "dfa8f1cd692161831f3649f1d17700534ca8c951";
    public const string WheelSha256 = "db3d23029e2417c5246a30c6ceeb95d28aa71c09f43e7df25d614807cad0b982";
    public const string CanonicalTrialWheelSha256 = "d697c9d7e52bb80b5e6d3c5f18c7e83663f5de03cb2c8e047d9d23b28970da45";
    private const string EntrySha256 = "ca96fd8883d7ace146c021cb6016699532071fa27c029f20657fccad3e146575";
    private const string PythonSha256 = "8d66e60a031f65b88158b2c25a3b7cf2c0b4b160488be75c89f45fee28d10189";
    private const string ScorerResource = "Wylas.Gnss.Core.Photogrammetry.OpenSfmCheckpointScore.py";
    internal static readonly SemaphoreSlim WorkerSlot = new(1, 1);
    internal static readonly TimeSpan StandardStageTimeout = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    private static readonly (string Command, string Label)[] Stages =
    [
        ("extract_metadata", "Extracting photo metadata"), ("detect_features", "Detecting image features"),
        ("match_features", "Matching image features"), ("create_tracks", "Building feature tracks"),
        ("reconstruct", "Reconstructing cameras and sparse geometry"), ("compute_statistics", "Computing reconstruction statistics"),
        ("export_report", "Exporting the OpenSfM report")
    ];
    internal static int Step1StageCount => Stages.Length + 3;
    private static readonly (string Image, string ImageSha, string MaskSha)[] Berlin =
    [
        ("01.jpg", "4b3fbfb5d2bda883f7e971535fb71ecb7b45c8fcda35606c6d856e1fb923ffce",
            "8e20340f016f97d87960f363f71d399b723f1f3adaa4cd46570e73a3d08329b0"),
        ("02.jpg", "d21b2fd5a3b41b9f244a6317400a8e4a44609dd318213598c2e894f9ead9141a",
            "b2949261d0f465a6b05a252da3946c9876f2246d3b597225e9fdd5c152b1a8da"),
        ("03.jpg", "afec918e18fcf5ec6a66c5e3b2185117d3a04b583c31e8a1371f195a38b45501",
            "e3cb710a9c7fed4fcecaf4c6b90fce212482d11c81c1e36c51224d6d3390ff6c")
    ];
    internal const string Launcher = """
        import os
        from pathlib import Path
        import random
        import runpy
        import sys

        sys.path = [entry for entry in sys.path if entry]
        prefix = Path(sys.prefix).resolve()
        selected = sys.argv.pop(1)
        package = Path(selected).resolve(strict=True) if selected else prefix / "Lib" / "site-packages"
        if selected:
            sys.path.insert(0, str(package))
        dlls = os.add_dll_directory(str(prefix / "Library" / "bin"))
        import cv2
        import numpy as np
        import opensfm
        module = Path(opensfm.__file__).resolve(strict=True)
        if module != (package / "opensfm" / "__init__.py").resolve(strict=True):
            raise RuntimeError(f"Unexpected OpenSfM package location: {module}")
        random.seed(42)
        np.random.seed(42)
        cv2.setRNGSeed(42)
        cv2.setNumThreads(1)
        cv2.ocl.setUseOpenCL(False)
        if selected:
            # Import commands first, as the pinned CLI does, to initialize its reconstruction dependencies.
            from opensfm import commands
            from opensfm import pymap, reconstruction

            def stable_arrays(manager, left, right):
                ids, first, second = manager.get_all_common_observations_arrays(left, right)
                indices = sorted(range(len(ids)), key=ids.__getitem__)
                return first[indices], second[indices]

            original_connectivity = pymap.TracksManager.get_all_pairs_connectivity

            def stable_connectivity(manager, *args, **kwargs):
                connections = original_connectivity(manager, *args, **kwargs)
                return {pair: connections[pair] for pair in sorted(connections)}

            reconstruction._get_common_feature_arrays = stable_arrays
            pymap.TracksManager.get_all_pairs_connectivity = stable_connectivity
        entry = sys.argv.pop(1)
        sys.argv[0] = entry
        if len(sys.argv) > 1 and sys.argv[1] == "extract_metadata":
            from opensfm import context, exif
            metadata_map = context.parallel_map

            def map_metadata(func, args, num_proc, max_batch_size=1, backend="threading"):
                # Windows spawned processes run the upstream source entry instead of the verified wheel launcher.
                return metadata_map(func, args, num_proc, max_batch_size, backend="threading")

            context.parallel_map = map_metadata

            def dji_m4e_gimbal_radians(xmp, _geo):
                # The pinned camera correction hook expects radians before converting to OPK.
                fields = ("GimbalYawDegree", "GimbalPitchDegree", "GimbalRollDegree")
                try:
                    yaw, pitch, roll = (float(xmp["@drone-dji:" + field]) for field in fields)
                except (KeyError, TypeError, ValueError):
                    return (None, None, None), False
                if not (-360 <= yaw <= 360 and -180 <= pitch <= 180 and -180 <= roll <= 180):
                    return (None, None, None), False
                return np.radians([yaw, pitch, roll]), True

            exif.ypr_corrections["dji_m4e"] = dji_m4e_gimbal_radians
        downsample = os.environ.get("WYLAS_OPENSFM_FEATURE_DOWNSAMPLE")
        if downsample and len(sys.argv) > 1 and sys.argv[1] == "detect_features":
            import logging
            from types import SimpleNamespace
            from opensfm import features, features_processing

            divisor = int(downsample)
            original_extract = features.extract_features
            original_processing_size = features_processing.average_processing_size
            feature_log = logging.getLogger("wylas.feature_resolution")

            def extract_at_photo_scale(image, config, is_panorama):
                height, width = image.shape[:2]
                cap = max(3, max(width, height) // divisor)
                feature_log.info("Feature input %dx%d, long-edge limit %d px", width, height, cap)
                return original_extract(image, dict(config, feature_process_size=cap, feature_process_size_panorama=cap), is_panorama)

            def scaled_processing_size(data):
                longest = max(max(camera.width, camera.height) for camera in data.load_camera_models().values())
                cap = max(16, int(longest) // divisor)
                return original_processing_size(SimpleNamespace(config=dict(data.config, feature_process_size=cap)))

            # The pinned extractor uses a threading backend. A per-call configuration keeps mixed image sizes independent.
            features.extract_features = extract_at_photo_scale
            features_processing.average_processing_size = scaled_processing_size
        if len(sys.argv) > 2 and sys.argv[1] == "undistort":
            from opensfm import config

            dataset_path = Path(sys.argv[2])
            with (dataset_path / "config.yaml").open("rb") as settings:
                plan_hash = config.load_config_from_fileobject(settings).get("wylas_dense_view_plan_v1_sha256")
            if plan_hash:
                from copy import copy
                import hashlib
                import json
                import logging
                from opensfm import undistort

                plan_bytes = (dataset_path / "dense-view-image-plan.json").read_bytes()
                if hashlib.sha256(plan_bytes).hexdigest() != plan_hash:
                    raise RuntimeError("The staged depth image plan does not match its recorded checksum.")
                view_sizes = json.loads(plan_bytes)
                original_undistort_view = undistort.undistort_image_and_masks
                depth_log = logging.getLogger("wylas.depth_resolution")

                def undistort_at_photo_scale(arguments):
                    shot, views, data, output = arguments
                    target = view_sizes[shot.id]
                    # The pinned undistort command runs these calls in parallel threads.
                    source = copy(data)
                    source.config = dict(data.config, undistorted_image_max_size=target)
                    per_view_output = copy(output)

                    def save_photo(name, image):
                        height, width = image.shape[:2]
                        if max(width, height) != target:
                            raise RuntimeError(f"Undistorted {shot.id}: expected a {target} px long edge, got {width}x{height}.")
                        depth_log.info("Depth input %s: %dx%d", shot.id, width, height)
                        output.save_undistorted_image(name, image)

                    per_view_output.save_undistorted_image = save_photo
                    return original_undistort_view((shot, views, source, per_view_output))

                undistort.undistort_image_and_masks = undistort_at_photo_scale
        gpu_jobs = os.environ.get("WYLAS_OPENSFM_GPU_DEPTH_JOBS")
        if gpu_jobs and len(sys.argv) > 1 and sys.argv[1] == "compute_depthmaps":
            from opensfm.dense import depthmaps
            depthmaps._MAX_PARALLEL_PER_DEVICE = int(gpu_jobs)
        runpy.run_path(entry, run_name="__main__")
        """;

    private const string AwaitProcessBudget = "import sys; sys.stdin.read(1) == '1' or sys.exit('OpenSfM workstation limits were not applied.'); ";
    private const string RunBoundScript = AwaitProcessBudget + "import runpy; entry = sys.argv.pop(1); sys.argv[0] = entry; runpy.run_path(entry, run_name='__main__')";

    public static async Task<OpenSfmInitialResult> RunAsync(PhotogrammetryProject project, OpenSfmInitialRuntime runtime,
        string runDirectory, IProgress<string>? progress = null, CancellationToken token = default,
        OpenSfmCameraProfile cameraProfile = OpenSfmCameraProfile.AdjustedPerspective,
        OpenSfmTiePointProfile tiePointProfile = OpenSfmTiePointProfile.GeometricPairVerification,
        OpenSfmResourceLimits? resources = null, IProgress<OpenSfmStep1Progress>? stageProgress = null,
        IProgress<OpenSfmStep1WorkProgress>? workProgress = null, bool exactCameraPositionTrial = false,
        PhotogrammetryGcpRematchInput? fittingControl = null, OpenSfmFeatureResolution? featureResolution = null,
        OpenSfmCameraGroupPlan? cameraGroups = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        resources?.Validate();
        var intake = project.RtkIntake ?? throw new InvalidOperationException("Step 1 requires an admitted RTK photo project.");
        if (project.Coordinates != intake.Criteria.CoordinateSettings(project.Name))
            throw new InvalidDataException("Step 1 requires the locked photo ellipsoid coordinate declaration.");
        if (project.OutputReference is not null && !ProjectCoordinateTools.IsAvailable)
            throw new InvalidOperationException("Configure local GDAL/PROJ to use the saved project delivery reference.");
        await using var geoidGrid = project.OutputReference?.Geoid == ProjectGeoid.Geoid18Navd88
            ? await ProjectCoordinateTools.ResolveGeoid18ConusGridAsync(token).ConfigureAwait(false) : null;

        progress?.Report("Verifying included source photos");
        ReportStep1(stageProgress, "Verifying original photos and their metadata", 0, exactCameraPositionTrial);
        var source = await project.AuditRtkSourcesAsync(token).ConfigureAwait(false);
        RequireVerifiedCameraSources(source);
        var plannedGroups = PrepareCameraGroups(GroupCameraInputs(source), cameraGroups, cameraProfile);
        progress?.Report("Normalizing admitted camera heights to ellipsoid metres");
        ReportStep1(stageProgress, "Normalizing admitted camera heights", 0, exactCameraPositionTrial);
        var normalization = await intake.NormalizeCameraPositionsAsync(token).ConfigureAwait(false);
        var images = source.Select(item =>
        {
            var m = item.Photo.Metadata!;
            if (!normalization.Positions.TryGetValue(item.Photo.ImageName, out var coordinates))
                throw new InvalidDataException($"The normalized source position is missing. {item.Photo.ImageName}");
            var prior = new GpsPrior(coordinates.LatitudeDegrees, coordinates.LongitudeDegrees,
                coordinates.EllipsoidHeightMetres, m.NorthSigmaMetres ?? double.NaN,
                m.EastSigmaMetres ?? double.NaN, m.UpSigmaMetres ?? double.NaN);
            prior.Validate();
            return new ImageInput(item.Photo.ImageName, item.VerifiedPath!, item.Photo.Sha256!, prior);
        }).OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        if (exactCameraPositionTrial && fittingControl is not null)
            throw new InvalidOperationException("Rematch with fitting GCPs requires the weighted RTK bundle.");
        fittingControl?.Control.RequireCurrent(token);
        return await RunCoreAsync(runtime, runDirectory, images, [], null, "rtk", project.Id,
            intake.Criteria, progress, token, cameraProfile, tiePointProfile, project.OutputReference, resources,
            normalization, stageProgress, workProgress, exactCameraPositionTrial, fittingControl?.Payload, featureResolution,
            plannedGroups).ConfigureAwait(false);
    }

    /// <summary>Exercises the same worker using the hash-bound public three-image fixture.</summary>
    public static async Task<OpenSfmInitialResult> RunFixtureAsync(string fixtureDirectory, OpenSfmInitialRuntime runtime,
        string runDirectory, string? groundControlJsonPath = null, IProgress<string>? progress = null,
        CancellationToken token = default, IProgress<OpenSfmStep1Progress>? stageProgress = null,
        IProgress<OpenSfmStep1WorkProgress>? workProgress = null, OpenSfmFeatureResolution? featureResolution = null)
    {
        string fixture = Path.GetFullPath(fixtureDirectory);
        var images = Berlin.Select(row => new ImageInput(row.Image, Path.Combine(fixture, "images", row.Image), row.ImageSha, null)).ToArray();
        var masks = Berlin.Select(row => new FileInput(row.Image + ".png",
            Path.Combine(fixture, "masks", row.Image + ".png"), row.MaskSha)).ToArray();
        return await RunCoreAsync(runtime, runDirectory, images, masks, groundControlJsonPath, "berlin-fixture",
            null, null, progress, token, stageProgress: stageProgress, workProgress: workProgress,
            featureResolution: featureResolution).ConfigureAwait(false);
    }

    public static async Task ScoreCheckpointsAsync(OpenSfmInitialRuntime runtime, string runDirectory, string checkpointsPath,
        string outputPath, CancellationToken token = default, OpenSfmResourceLimits? resources = null)
    {
        string run = Path.GetFullPath(runDirectory);
        string checkpoints = Path.GetFullPath(checkpointsPath);
        string output = Path.GetFullPath(outputPath);
        if (IsInside(checkpoints, run) || IsInside(output, run))
            throw new ArgumentException("Keep the frozen checkpoint inputs and score output outside the solver directory.");
        if (File.Exists(output) || Directory.Exists(output))
            throw new IOException("Choose a new checkpoint score output.");
        await WorkerSlot.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var receipt = OpenJson(Path.Combine(run, "initial-run.json"));
            if (receipt.RootElement.GetProperty("state").GetString() != "review")
                throw new InvalidOperationException("A completed Step 1 run is required before checking withheld points.");
            string? crs = receipt.RootElement.TryGetProperty("coordinateCrs", out var declared)
                ? declared.GetString() : RtkIntakeCriteria.Wgs84Crs;
            if (crs is not (RtkIntakeCriteria.Wgs84Crs or RtkIntakeCriteria.Nad83Crs))
                throw new InvalidDataException("The Step 1 receipt has an unsupported checkpoint reference.");
            foreach (string artifact in new[] { "reconstruction.json", "reference_lla.json" })
                if (await HashFileAsync(Path.Combine(run, artifact), token).ConfigureAwait(false) !=
                    receipt.RootElement.GetProperty("artifacts").GetProperty(artifact).GetString())
                    throw new InvalidDataException($"A Step 1 artifact changed before checkpoint scoring. {artifact}");

            var verified = await VerifyRuntimeAsync(runtime, token).ConfigureAwait(false);
            if (verified.CanonicalTrialPackageDirectory is not null)
            {
                string build = Path.GetDirectoryName(Path.GetDirectoryName(verified.PythonExecutable))!;
                verified = await VerifyRuntimeAsync(OpenSfmInitialRuntime.FromBuildDirectory(build), token).ConfigureAwait(false);
            }
            using var frozenInput = File.OpenRead(checkpoints);
            using var resource = typeof(OpenSfmInitialWorker).Assembly.GetManifestResourceStream(ScorerResource)
                ?? throw new InvalidOperationException("The installed scoring component is unavailable.");
            string scorer = Path.Combine(run, "engine-logs", "checkpoint-score.py");
            await using (var target = new FileStream(scorer, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await resource.CopyToAsync(target, token).ConfigureAwait(false);
            await RunProcessAsync(verified, run, "checkpoint-score",
                ["-I", "-B", scorer, "score", run, "--crs", crs, "--checkpoints", checkpoints, "--output", output], token, resources).ConfigureAwait(false);
            RequireFile(output);
        }
        finally
        {
            WorkerSlot.Release();
        }
    }

    private static async Task<OpenSfmInitialResult> RunCoreAsync(OpenSfmInitialRuntime runtime, string runDirectory,
        ImageInput[] images, FileInput[] masks, string? controlPath, string mode, Guid? projectId,
        RtkIntakeCriteria? criteria, IProgress<string>? progress, CancellationToken token,
        OpenSfmCameraProfile cameraProfile = OpenSfmCameraProfile.AdjustedPerspective,
        OpenSfmTiePointProfile tiePointProfile = OpenSfmTiePointProfile.GeometricPairVerification,
        PhotogrammetryOutputReference? outputReference = null, OpenSfmResourceLimits? resources = null,
        RtkPhotoNormalization? normalization = null, IProgress<OpenSfmStep1Progress>? stageProgress = null,
        IProgress<OpenSfmStep1WorkProgress>? workProgress = null, bool exactCameraPositionTrial = false, byte[]? fittedBytes = null,
        OpenSfmFeatureResolution? featureResolution = null, CameraGroupManifest? cameraGroups = null)
    {
        var resolution = featureResolution ?? OpenSfmFeatureResolution.Legacy1024;
        if (!Enum.IsDefined(resolution))
            throw new InvalidDataException("Choose a supported feature image resolution.");
        string run = Path.GetFullPath(runDirectory);
        if (images.Length < 3 || images.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != images.Length ||
            images.Any(item => Path.GetFileName(item.Path) != item.Name || item.Path.IndexOfAny(['\r', '\n']) >= 0 || IsInside(item.Path, run)))
            throw new InvalidDataException("Step 1 requires at least three unique source images outside its run directory.");
        if (Directory.Exists(run) || File.Exists(run))
            throw new IOException("Choose a fresh Step 1 run directory.");
        byte[]? control = fittedBytes is not null ? ValidateFitControl(fittedBytes, images) :
            controlPath is null ? null : ReadFitControl(controlPath, images);

        ReportStep1(stageProgress, "Waiting for the OpenSfM worker", 0, exactCameraPositionTrial);
        await WorkerSlot.WaitAsync(token).ConfigureAwait(false);
        var sourceLocks = new List<FileStream>(images.Length);
        try
        {
            ReportStep1(stageProgress, "Verifying OpenSfM and checking source fingerprints", 0, exactCameraPositionTrial);
            var verified = await VerifyRuntimeAsync(runtime, token).ConfigureAwait(false);
            string? exactPackage = exactCameraPositionTrial
                ? await VerifyExactCameraPositionTrialAsync(verified, control, token).ConfigureAwait(false) : null;
            foreach (var image in images)
            {
                var stream = File.OpenRead(image.Path);
                sourceLocks.Add(stream);
                if (!(await HashAsync(stream, token).ConfigureAwait(false)).Equals(image.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Step 1 source changed. {image.Name}");
            }
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(run);
            using var marker = new FileStream(Path.Combine(run, "active-run.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            Directory.CreateDirectory(Path.Combine(run, "engine-logs"));
            var started = DateTimeOffset.UtcNow;
            string engineWheelSha = verified.CanonicalTrialPackageDirectory is null ? WheelSha256 : CanonicalTrialWheelSha256;
            var stages = new List<StageRun>();
            bool flightBrown = cameraProfile == OpenSfmCameraProfile.AutoRtkFlightBrown;
            string? skipFlightFit = flightBrown ?
                FlightFitSkip(cameraGroups ?? throw new InvalidOperationException("Flight camera identities are required."), exactCameraPositionTrial) : null;
            string? cameraGroupsSha256 = null;
            try
            {
                ReportStep1(stageProgress, "Preparing verified camera inputs for OpenSfM", 0, exactCameraPositionTrial);
                var inputHashes = await StageAsync(run, images, masks, control, cameraGroups, tiePointProfile,
                    resources?.CpuWorkers ?? 1, token, resolution).ConfigureAwait(false);
                var imageGroups = cameraGroups is null ? null : GroupByImage(cameraGroups);
                cameraGroupsSha256 = inputHashes.GetValueOrDefault(CameraGroupsArtifactName);
                var telemetry = workProgress is null ? null : new OpenSfmStep1Telemetry(images.Select(image => image.Name), workProgress);
                int completedStages = 1;
                foreach (var (stage, label) in Stages)
                {
                    progress?.Report(stage.Replace('_', ' '));
                    ReportStep1(stageProgress, label, completedStages, exactCameraPositionTrial);
                    stages.Add(await RunProcessAsync(verified, run, stage,
                        ["-s", "-B", "-c", Launcher, verified.CanonicalTrialPackageDirectory ?? "", verified.EntryPoint, stage, run],
                        token, resources, telemetry?.Observe(stage), featureResolution: resolution).ConfigureAwait(false));
                    if (stage == "extract_metadata")
                    {
                        VerifyExtractedPriors(run, images, imageGroups);
                        if (cameraGroups is not null)
                        {
                            using var cameraModels = OpenJson(Path.Combine(run, "camera_models.json"));
                            VerifyGroupModels(cameraModels.RootElement, cameraGroups,
                                cameraGroups.Groups.Select(group => group.Group.Id).ToHashSet(StringComparer.Ordinal),
                                requireSeedValues: true);
                        }
                    }
                    if (telemetry is not null)
                        await telemetry.ObserveStageArtifactsAsync(stage, run, token).ConfigureAwait(false);
                    completedStages++;
                    if (stage == "reconstruct" && exactPackage is not null)
                    {
                        const string operation = "Holding camera East, North and Up for the final bundle";
                        progress?.Report(operation);
                        ReportStep1(stageProgress, operation, completedStages, exactCameraPositionTrial);
                        stages.Add(await RunExactCameraPositionTrialAsync(verified, exactPackage, run, resources, token)
                            .ConfigureAwait(false));
                        if (flightBrown && skipFlightFit is null)
                        {
                            ReportStep1(stageProgress, "Fitting and verifying full Brown calibration for this flight", completedStages,
                                exactCameraPositionTrial);
                            await FitFlightBrownAsync(verified, exactPackage, run, resources, token, stages, progress)
                                .ConfigureAwait(false);
                        }
                        completedStages++;
                    }
                }
                ReportStep1(stageProgress, "Verifying sparse geometry and camera outputs", completedStages, exactCameraPositionTrial);
                var result = InspectSparseResults(run, images, cameraGroups, criteria, out var review) with
                {
                    CameraGroupsSha256 = cameraGroupsSha256,
                    FixedCameraIntrinsics = cameraGroups?.FixedIntrinsics,
                    FlightLensStatus = !flightBrown ? null : skipFlightFit is null ?
                        "Full Brown refit from this run’s RTK tracks. Verify surface spread and surveyed elevations separately." :
                        $"Flight Brown skipped · {skipFlightFit}"
                };
                telemetry?.ObserveVerifiedRegistration(result.UnregisteredImages, result.CameraCount);
                var artifacts = new Dictionary<string, string>();
                if (flightBrown)
                {
                    if (skipFlightFit is not null)
                    {
                        progress?.Report(skipFlightFit);
                        await File.WriteAllBytesAsync(Path.Combine(run, FlightFitEvidence),
                            JsonSerializer.SerializeToUtf8Bytes(new { Schema = 1, Status = "skipped", Reason = skipFlightFit }, Json),
                            token).ConfigureAwait(false);
                    }
                    else
                    {
                        foreach (string name in new[] { "engine-logs/OpenSfmFlightBrown.py", "engine-logs/refit_locked_lens.py",
                            "perspective-bootstrap/reconstruction.json", "perspective-bootstrap/camera_models.json",
                            "perspective-bootstrap/exact-camera-position-lock.json", "brown-candidate/config.yaml" })
                            artifacts.Add(name, await HashFileAsync(Path.Combine(run, name), token).ConfigureAwait(false));
                    }
                    artifacts.Add(FlightFitEvidence, await HashFileAsync(Path.Combine(run, FlightFitEvidence), token).ConfigureAwait(false));
                }
                foreach (string relative in new[] { "reference_lla.json", "camera_models.json", "tracks.csv",
                    "reconstruction.json", "stats/stats.json", "stats/report.pdf" })
                    artifacts.Add(relative, await HashFileAsync(Path.Combine(run, relative), token).ConfigureAwait(false));
                if (exactPackage is not null)
                    foreach (string relative in new[] { "pre-lock-reconstruction.json", "exact-camera-position-lock.json" })
                        artifacts.Add(relative, await HashFileAsync(Path.Combine(run, relative), token).ConfigureAwait(false));
                if (cameraGroupsSha256 is not null)
                {
                    foreach (string file in new[] { CameraGroupsArtifactName, "config.yaml", "exif_overrides.json", "camera_models_overrides.json" })
                        if (inputHashes.TryGetValue(file, out string? before) &&
                            before != await HashFileAsync(Path.Combine(run, file), token).ConfigureAwait(false))
                            throw new InvalidDataException($"A staged camera group input changed during reconstruction. {file}");
                    artifacts.Add(CameraGroupsArtifactName, cameraGroupsSha256);
                }
                if (result.CalibrationReviewSha256 is string calibrationSha)
                    artifacts.Add(OpenSfmCalibrationReview.ArtifactName, calibrationSha);
                if (result.GeographicCameraCsvSha256 is string geographicCsvSha)
                    artifacts.Add(OpenSfmCalibrationReview.GeographicCameraCsvArtifactName, geographicCsvSha);
                if (outputReference is not null && review is not null)
                {
                    progress?.Report("Writing calibrated camera centres in the project grid and height reference");
                    ReportStep1(stageProgress, "Writing project-grid camera centres", completedStages, exactCameraPositionTrial);
                    var (csv, reference, horizontalUnit) = await OpenSfmGridCameraReport.WriteAsync(run, review, outputReference, token)
                        .ConfigureAwait(false);
                    result = result with { GridCameraCsvSha256 = csv, GridCameraReferenceSha256 = reference, GridHorizontalUnit = horizontalUnit };
                    artifacts.Add(OpenSfmCalibrationReview.GridCameraCsvArtifactName, csv);
                    artifacts.Add(OpenSfmCalibrationReview.GridCameraReferenceArtifactName, reference);
                }

                WriteReceipt(run, new { Mode = mode, State = "review", ProjectId = projectId, CoordinateEvidence = criteria?.CoordinateEvidence,
                    CoordinateEpoch = criteria?.CoordinateEpoch, CoordinateCrs = criteria?.CoordinateCrs ?? RtkIntakeCriteria.Wgs84Crs,
                    Coordinates = criteria?.CanonicalCoordinateDescription, GeoidOffsetMetres = 0, OutputReference = outputReference, Resources = resources,
                    PositionSource = criteria?.PositionSource, ReportedUncertaintySource = criteria is null ? null : "DJI XMP RTK",
                    CoordinateOperation = normalization?.Operation, SourceCoordinates = criteria?.CoordinateDescription,
                    SourceHeightUnit = criteria?.SourceHeightUnit, SourceGeoid = criteria?.SourceGeoid,
                    SourceGrid = normalization?.Grid, SourceGridSha256 = normalization?.GridSha256,
                    SourceGeoidPipeline = normalization?.Pipeline, SourceGeoidEngineVersion = normalization?.EngineVersion,
                    StartedUtc = started, FinishedUtc = DateTimeOffset.UtcNow, SourceCommit, WheelSha256 = engineWheelSha, EntrySha256, PythonSha256,
                    CanonicalOrderingTrial = verified.CanonicalTrialPackageDirectory is not null,
                    ExactCameraPositionTrial = exactCameraPositionTrial, ExactCameraPositionWheelSha256 = exactPackage is not null ? TrialLockWheelSha256 : null,
                    RandomSeed = 42, Matcher = Matcher(tiePointProfile), MatchingGpsNeighbours = GpsNeighbours(tiePointProfile),
                    FeatureResolution = resolution,
                    DjiM4eGimbalPolicy = "Original camera gimbal degrees converted once to local OPK for matching and alignment",
                    Retriangulation = false, CameraProfile = cameraProfile,
                    CameraGroupsSha256 = cameraGroupsSha256, FixedCameraIntrinsics = cameraGroups?.FixedIntrinsics,
                    TiePointProfile = tiePointProfile,
                    Files = images.Select(image => new { image.Name, image.Path, image.Sha256 }), Inputs = inputHashes,
                    Stages = stages, Artifacts = artifacts, Result = result });
                return result;
            }
            catch (Exception error)
            {
                WriteReceipt(run, new { Mode = mode, State = error is OperationCanceledException ? "cancelled" : "failed",
                    ProjectId = projectId, StartedUtc = started, FinishedUtc = DateTimeOffset.UtcNow,
                    CoordinateCrs = criteria?.CoordinateCrs ?? RtkIntakeCriteria.Wgs84Crs, CoordinateEpoch = criteria?.CoordinateEpoch,
                    SourceCommit, WheelSha256 = engineWheelSha, CameraProfile = cameraProfile, TiePointProfile = tiePointProfile,
                    ExactCameraPositionTrial = exactCameraPositionTrial, ExactCameraPositionWheelSha256 = exactPackage is not null ? TrialLockWheelSha256 : null,
                    Resources = resources, FeatureResolution = resolution, CameraGroupsSha256 = cameraGroupsSha256,
                    Stages = stages, Error = error.Message });
                throw;
            }
        }
        finally
        {
            foreach (var stream in sourceLocks)
                await stream.DisposeAsync().ConfigureAwait(false);
            WorkerSlot.Release();
        }
    }

    internal static int Step1TotalStages(bool exactCameraPositionTrial) => Step1StageCount + (exactCameraPositionTrial ? 1 : 0);

    internal static void ReportStep1(IProgress<OpenSfmStep1Progress>? progress, string stage, int completed,
        bool exactCameraPositionTrial = false) => progress?.Report(new(stage, completed, Step1TotalStages(exactCameraPositionTrial)));

    private static void WriteReceipt(string run, object receipt)
    {
        string path = Path.Combine(run, "initial-run.json");
        string pending = Path.Combine(run, $"{Guid.NewGuid():N}.receipt.tmp");
        try
        {
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(file, receipt, Json);
            File.Move(pending, path);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    private static async Task<Dictionary<string, string>> StageAsync(string run, ImageInput[] images, FileInput[] masks,
        byte[]? control, CameraGroupManifest? cameraGroups, OpenSfmTiePointProfile profile, int workers, CancellationToken token,
        OpenSfmFeatureResolution featureResolution)
    {
        var (threshold, minViews) = TiePointSettings(profile);
        var inputs = new List<string> { "image_list.txt", "config.yaml" };
        await File.WriteAllLinesAsync(Path.Combine(run, "image_list.txt"), images.Select(item => item.Path), token).ConfigureAwait(false);
        string config = $"""
            processes: {workers}
            io_processes: {Math.Min(workers, 2)}
            proj_cdn_enabled: false
            feature_process_size: 1024
            matcher_type: {Matcher(profile)}
            matching_gps_neighbors: {GpsNeighbours(profile)}
            retriangulation: false
            use_altitude_tag: true
            bundle_use_gps: true
            bundle_use_gcp: { (control is null ? "false" : "true") }
            bundle_compensate_gps_bias: false
            optimize_camera_parameters: { (cameraGroups?.FixedIntrinsics == true ? "false" : "true") }
            robust_matching_threshold: {threshold}
            robust_matching_calib_threshold: {threshold}
            min_track_length: {minViews}
            """;
        if (profile == OpenSfmTiePointProfile.RtkNeighbourPairs24Features8000)
            config += "\nfeature_min_frames: 8000";
        if (featureResolution != OpenSfmFeatureResolution.Legacy1024)
            config += $"\n# The WYLAS feature adapter applies {featureResolution} resolution to each decoded image.";
        await File.WriteAllTextAsync(Path.Combine(run, "config.yaml"), config + "\n", token).ConfigureAwait(false);
        if (images[0].Prior is not null)
        {
            inputs.Add("exif_overrides.json");
            await using var file = File.Create(Path.Combine(run, inputs[^1]));
            var groupIds = cameraGroups is null ? null : GroupByImage(cameraGroups);
            var metadata = images.ToDictionary(image => image.Name, image => groupIds is null
                ? (object)new { gps = image.Prior!.ToOpenSfm() }
                : new { gps = image.Prior!.ToOpenSfm(), camera = groupIds[image.Name] },
                StringComparer.Ordinal);
            await JsonSerializer.SerializeAsync(file, metadata, Json, token).ConfigureAwait(false);
        }
        if (control is not null)
        {
            inputs.Add("ground_control_points.json");
            await File.WriteAllBytesAsync(Path.Combine(run, inputs[^1]), control, token).ConfigureAwait(false);
        }
        if (cameraGroups is not null)
        {
            inputs.Add(CameraGroupsArtifactName);
            await File.WriteAllBytesAsync(Path.Combine(run, CameraGroupsArtifactName),
                JsonSerializer.SerializeToUtf8Bytes(cameraGroups, Json), token).ConfigureAwait(false);
            var models = cameraGroups.Groups.Where(group => group.OverrideLens is not null).ToDictionary(group => group.Group.Id,
                group => group.OverrideLens!.ToOpenSfmCameraModel(group.Group.Key!), StringComparer.Ordinal);
            if (models.Count > 0)
            {
                inputs.Add("camera_models_overrides.json");
                await using var file = File.Create(Path.Combine(run, inputs[^1]));
                await JsonSerializer.SerializeAsync(file, models, Json, token).ConfigureAwait(false);
            }
        }
        if (masks.Length > 0)
            Directory.CreateDirectory(Path.Combine(run, "masks"));
        foreach (var mask in masks)
        {
            string relative = "masks/" + mask.Name;
            var bytes = await File.ReadAllBytesAsync(mask.Path, token).ConfigureAwait(false);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != mask.Sha256)
                throw new InvalidDataException($"The public fixture mask differs from its pinned source. {mask.Name}");
            await File.WriteAllBytesAsync(Path.Combine(run, relative), bytes, token).ConfigureAwait(false);
            inputs.Add(relative);
        }
        var hashes = new Dictionary<string, string>();
        foreach (string file in inputs)
            hashes.Add(file, await HashFileAsync(Path.Combine(run, file), token).ConfigureAwait(false));
        return hashes;
    }

    internal static (string Threshold, int MinViews) TiePointSettings(OpenSfmTiePointProfile profile) => profile switch
    {
        OpenSfmTiePointProfile.GeometricPairVerification or OpenSfmTiePointProfile.RtkNeighbourPairs or
            OpenSfmTiePointProfile.RtkNeighbourPairs24Features8000 => ("0.004", 2),
        OpenSfmTiePointProfile.TighterPairVerificationTrial => ("0.002", 2),
        OpenSfmTiePointProfile.ThreeVerifiedViewsTrial => ("0.004", 3),
        _ => throw new ArgumentOutOfRangeException(nameof(profile))
    };

    private static string Matcher(OpenSfmTiePointProfile profile) =>
        GpsNeighbours(profile) > 0 ? "FLANN" : "BRUTEFORCE";

    private static int GpsNeighbours(OpenSfmTiePointProfile profile) => profile switch
    {
        OpenSfmTiePointProfile.RtkNeighbourPairs => 12,
        OpenSfmTiePointProfile.RtkNeighbourPairs24Features8000 => 24,
        _ => 0
    };

    private static byte[] ReadFitControl(string path, ImageInput[] images)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 1024 * 1024)
            throw new InvalidDataException("The fixture control input exceeds 1 MiB.");
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return ValidateFitControl(bytes, images);
    }

    private static byte[] ValidateFitControl(byte[] bytes, ImageInput[] images)
    {
        if (bytes.Length is 0 or > 1024 * 1024)
            throw new InvalidDataException("The fitting control input is empty or exceeds 1 MiB.");
        using var json = JsonDocument.Parse(bytes);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = images.Select(image => image.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var point in json.RootElement.GetProperty("points").EnumerateArray())
        {
            string id = point.GetProperty("id").GetString() ?? "";
            if (id.Length == 0 || !ids.Add(id) ||
                (point.TryGetProperty("role", out var role) && role.GetString() != "gcp"))
                throw new InvalidDataException("Only distinct fit controls belong in the solver input.");
            var position = point.GetProperty("position");
            if (Number(position.GetProperty("latitude")) is < -90 or > 90 ||
                Number(position.GetProperty("longitude")) is < -180 or > 180)
                throw new InvalidDataException("Fitting control requires geographic coordinates.");
            _ = Number(position.GetProperty("altitude"));
            var observers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var obs in point.GetProperty("observations").EnumerateArray())
            {
                string image = obs.GetProperty("shot_id").GetString() ?? "";
                if (!names.Contains(image) || !observers.Add(image))
                    throw new InvalidDataException("Fitting control has an unknown or repeated image.");
                var projection = obs.GetProperty("projection");
                if (projection.GetArrayLength() != 2 || projection.EnumerateArray().Any(value => Math.Abs(Number(value)) > 0.5))
                    throw new InvalidDataException("Fitting control requires normalized original-image coordinates.");
            }
        }
        return bytes;
    }

    private static void VerifyExtractedPriors(string run, ImageInput[] images, IReadOnlyDictionary<string, string>? groups)
    {
        foreach (var image in images)
        {
            using var meta = OpenJson(Path.Combine(run, "exif", image.Name + ".exif"));
            if (groups is not null && meta.RootElement.GetProperty("camera").GetString() != groups[image.Name])
                throw new InvalidDataException($"OpenSfM changed a declared photo's flight camera group. {image.Name}");
            if (image.Prior is { } prior)
                foreach (var (key, expected) in prior.ToOpenSfm())
                    if (Number(meta.RootElement.GetProperty("gps").GetProperty(key)) != expected)
                        throw new InvalidDataException($"OpenSfM changed a declared RTK prior. {image.Name} · {key}");
        }
    }

    private static OpenSfmInitialResult InspectSparseResults(string run, ImageInput[] inputs, CameraGroupManifest? cameraGroups,
        RtkIntakeCriteria? criteria, out OpenSfmCalibrationReview.Review? cameraReview)
    {
        string reconstructionPath = Path.Combine(run, "reconstruction.json");
        using var model = OpenJson(reconstructionPath);
        using var reference = OpenJson(Path.Combine(run, "reference_lla.json"));
        foreach (string axis in new[] { "latitude", "longitude", "altitude" })
            _ = Number(reference.RootElement.GetProperty(axis));
        if (model.RootElement.GetArrayLength() != 1)
            throw new InvalidDataException("Expected one connected sparse reconstruction.");
        var reconstruction = model.RootElement[0];
        if (cameraGroups is not null)
            VerifyGroupRoster(reconstruction, cameraGroups);
        var shots = reconstruction.GetProperty("shots").EnumerateObject().ToDictionary(shot => shot.Name, shot => shot.Value);
        var points = reconstruction.GetProperty("points").EnumerateObject();
        var roster = inputs.Select(input => input.Name).ToHashSet(StringComparer.Ordinal);
        string[] unregistered = inputs.Where(input => !shots.ContainsKey(input.Name)).Select(input => input.Name).ToArray();
        if (shots.Count < 2 || shots.Keys.Any(name => !roster.Contains(name)) ||
            (criteria is null && unregistered.Length != 0))
            throw new InvalidDataException($"The sparse result failed its camera roster check. Recovered {shots.Count} of {inputs.Length} inputs.");
        foreach (var input in inputs)
        {
            if (!shots.TryGetValue(input.Name, out var shot))
                continue;
            Triple(shot.GetProperty("rotation"));
            Triple(shot.GetProperty("translation"));
            if (input.Prior is { } prior)
            {
                var sigma = shot.GetProperty("gps_accuracy").EnumerateArray().Select(Number).ToArray();
                if (!sigma.SequenceEqual([prior.East, prior.North, prior.Up]))
                    throw new InvalidDataException($"The reconstructed shot lost its declared RTK uncertainty. {input.Name}");
                Triple(shot.GetProperty("gps_position"));
            }
        }
        int pointCount = 0;
        foreach (var point in points)
        {
            Triple(point.Value.GetProperty("coordinates"));
            pointCount++;
        }
        string statsPath = Path.Combine(run, "stats", "stats.json");
        using var stats = OpenJson(statsPath);
        var summary = stats.RootElement.GetProperty("reconstruction_statistics");
        double reprojection = Number(summary.GetProperty("reprojection_error_pixels"));
        if (pointCount <= 0 || reprojection < 0 || summary.GetProperty("initial_shots_count").GetInt32() != inputs.Length ||
            summary.GetProperty("reconstructed_shots_count").GetInt32() != shots.Count ||
            summary.GetProperty("reconstructed_points_count").GetInt32() != pointCount ||
            summary.GetProperty("observations_count").GetInt64() <= 0)
            throw new InvalidDataException("OpenSfM statistics do not agree with the sparse reconstruction.");
        string report = Path.Combine(run, "stats", "report.pdf");
        using (var pdf = File.OpenRead(report))
        {
            Span<byte> prefix = stackalloc byte[5];
            pdf.ReadExactly(prefix);
            if (!prefix.SequenceEqual("%PDF-"u8))
                throw new InvalidDataException("The expected OpenSfM report is not a PDF.");
        }
        OpenSfmCalibrationSummary? calibration = null;
        string? calibrationSha = null;
        string? geographicCsvSha = null;
        cameraReview = null;
        if (criteria is not null)
        {
            using var priors = OpenJson(Path.Combine(run, "exif_overrides.json"));
            using var initialCameras = OpenJson(Path.Combine(run, "camera_models.json"));
            var review = OpenSfmCalibrationReview.Inspect(reconstruction, reference.RootElement, priors.RootElement,
                initialCameras.RootElement, criteria.CoordinateReference, criteria.CoordinateEpoch);
            cameraReview = review;
            byte[] evidence = JsonSerializer.SerializeToUtf8Bytes(review, Json);
            File.WriteAllBytes(Path.Combine(run, OpenSfmCalibrationReview.ArtifactName), evidence);
            calibration = review.Summary;
            calibrationSha = Convert.ToHexStringLower(SHA256.HashData(evidence));
            string csv = Path.Combine(run, OpenSfmCalibrationReview.GeographicCameraCsvArtifactName);
            OpenSfmCalibrationReview.WriteGeographicCameraCsv(csv, review);
            using var bytes = File.OpenRead(csv);
            geographicCsvSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
        return new(run, shots.Count, pointCount, reprojection, reconstructionPath, statsPath, report,
            calibration, calibrationSha, geographicCsvSha, unregistered);
    }

    private static JsonDocument OpenJson(string file)
    {
        using var stream = File.OpenRead(file);
        return JsonDocument.Parse(stream);
    }

    private static void Triple(JsonElement array)
    {
        if (array.GetArrayLength() != 3)
            throw new InvalidDataException("A sparse coordinate or pose is missing an axis.");
        foreach (var element in array.EnumerateArray())
            _ = Number(element);
    }

    private static double Number(JsonElement element) => element.TryGetDouble(out double value) && double.IsFinite(value)
        ? value : throw new InvalidDataException("Expected a finite numerical value in an OpenSfM artifact.");

    public static async Task<OpenSfmInitialRuntime> VerifyRuntimeAsync(OpenSfmInitialRuntime runtime, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var known = new OpenSfmInitialRuntime(Path.GetFullPath(runtime.PythonExecutable),
            Path.GetFullPath(runtime.EntryPoint), Path.GetFullPath(runtime.WheelPath),
            runtime.CanonicalTrialPackageDirectory is string package ? Path.GetFullPath(package) : null);
        string site = Path.Combine(Path.GetDirectoryName(known.PythonExecutable)!, "Lib", "site-packages");
        if (await HashFileAsync(known.PythonExecutable, token).ConfigureAwait(false) != PythonSha256 ||
            await HashFileAsync(known.EntryPoint, token).ConfigureAwait(false) != EntrySha256 ||
            await HashFileAsync(known.WheelPath, token).ConfigureAwait(false) !=
                (known.CanonicalTrialPackageDirectory is null ? WheelSha256 : CanonicalTrialWheelSha256))
            throw new InvalidDataException("Choose the fingerprinted WYLAS OpenSfM build for the selected profile.");
        await VerifyPackageAsync(known.WheelPath, known.CanonicalTrialPackageDirectory ?? site, token).ConfigureAwait(false);
        return known;
    }

    private static async Task VerifyPackageAsync(string wheelFile, string package, CancellationToken token)
    {
        using var wheel = ZipFile.OpenRead(wheelFile);
        foreach (var entry in wheel.Entries.Where(entry => entry.FullName.StartsWith("opensfm/", StringComparison.Ordinal)
            && entry.Name.Length != 0))
        {
            token.ThrowIfCancellationRequested();
            await using var expected = entry.Open();
            if (await HashAsync(expected, token).ConfigureAwait(false) !=
                await HashFileAsync(Path.Combine(package, entry.FullName), token).ConfigureAwait(false))
                throw new InvalidDataException($"An installed OpenSfM file differs from the tested wheel. {entry.FullName}");
        }
    }

    internal static Task<StageRun> RunProcessAsync(OpenSfmInitialRuntime runtime, string run, string stage,
        string[] arguments, CancellationToken token, OpenSfmResourceLimits? resources = null, Action<string>? observeStderr = null,
        TimeSpan? timeoutOverride = null, OpenSfmFeatureResolution featureResolution = OpenSfmFeatureResolution.Legacy1024) =>
        RunPythonProcessAsync(runtime.PythonExecutable, run, stage, arguments, token, resources, observeStderr, timeoutOverride, featureResolution);

    internal static async Task<StageRun> RunPythonProcessAsync(string pythonExecutable, string run, string stage,
        string[] arguments, CancellationToken token, OpenSfmResourceLimits? resources = null, Action<string>? observeStderr = null,
        TimeSpan? timeoutOverride = null, OpenSfmFeatureResolution featureResolution = OpenSfmFeatureResolution.Legacy1024)
    {
        token.ThrowIfCancellationRequested();
        TimeSpan? timeout = ResolveOperationTimeout(resources, timeoutOverride);
        string prefix = Path.GetDirectoryName(pythonExecutable)!;
        bool gated = resources?.HasProcessBudget == true;
        var start = new ProcessStartInfo(pythonExecutable) { WorkingDirectory = run, CreateNoWindow = true,
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = gated };
        if (gated)
            arguments = BudgetedArguments(arguments);
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment.TryGetValue("PATH", out var inheritedPath);
        start.Environment["PATH"] = string.Join(Path.PathSeparator, Path.Combine(prefix, "Library", "bin"), prefix, inheritedPath);
        foreach (string key in start.Environment.Keys.Where(key => key.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["PYTHONHASHSEED"] = "42";
        start.Environment["PYTHONUTF8"] = "1";
        start.Environment["GDAL_DATA"] = Path.Combine(prefix, "Library", "share", "gdal");
        start.Environment["PROJ_DATA"] = Path.Combine(prefix, "Library", "share", "proj");
        start.Environment["PROJ_NETWORK"] = "OFF";
        start.Environment["MPLBACKEND"] = "Agg";
        start.Environment["MPLCONFIGDIR"] = Path.Combine(run, "matplotlib");
        start.Environment.Remove("WYLAS_OPENSFM_GPU_DEPTH_JOBS");
        start.Environment.Remove("WYLAS_OPENSFM_FEATURE_DOWNSAMPLE");
        if (stage == "detect_features" && featureResolution is OpenSfmFeatureResolution.Full or OpenSfmFeatureResolution.Half)
            start.Environment["WYLAS_OPENSFM_FEATURE_DOWNSAMPLE"] = featureResolution == OpenSfmFeatureResolution.Full ? "1" : "2";
        resources?.ApplyEnvironment(start.Environment);
        foreach (string variable in new[] { "OMP_NUM_THREADS", "OPENBLAS_NUM_THREADS", "MKL_NUM_THREADS", "NUMEXPR_NUM_THREADS" })
            start.Environment[variable] = "1";

        string stdout = Path.Combine(run, "engine-logs", stage + ".stdout.txt");
        string stderr = Path.Combine(run, "engine-logs", stage + ".stderr.txt");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (timeout is { } duration)
            limit.CancelAfter(duration);
        await using var outFile = new FileStream(stdout, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await using var errFile = new FileStream(stderr, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var process = new Process { StartInfo = start };
        var timer = Stopwatch.StartNew();
        if (!process.Start())
            throw new InvalidOperationException($"Could not start OpenSfM {stage}.");
        try
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
            using var budget = gated ? OpenSfmProcessBudget.Attach(process, resources!) : null;
            if (gated)
            {
                await process.StandardInput.WriteAsync("1".AsMemory(), limit.Token).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            var errorStream = process.StandardError.BaseStream;
            var readError = observeStderr is null ? errorStream.CopyToAsync(errFile, limit.Token) :
                OpenSfmStep1Telemetry.CopyLogAsync(errorStream, errFile, observeStderr, limit.Token);
            var drain = Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(outFile, limit.Token), readError);
            var exit = process.WaitForExitAsync(limit.Token);
            await (await Task.WhenAny(drain, exit).ConfigureAwait(false)).ConfigureAwait(false);
            await exit.ConfigureAwait(false);
            await drain.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"OpenSfM {stage} exited with code {process.ExitCode}. See {stderr}.");
            return new(stage, timer.Elapsed.TotalSeconds, process.ExitCode, stdout, stderr, timeout?.TotalSeconds, timeout is null);
        }
        catch (Exception error)
        {
            await limit.CancelAsync().ConfigureAwait(false);
            try { process.Kill(entireProcessTree: true); }
            catch (Exception stopError) when (stopError is InvalidOperationException or Win32Exception) { }
            if (error is not OperationCanceledException)
                throw;
            token.ThrowIfCancellationRequested();
            if (timeout is not { } elapsedLimit)
                throw;
            string timeLimit = elapsedLimit.TotalHours >= 1
                ? $"{elapsedLimit.TotalHours:0.##} hours"
                : $"{elapsedLimit.TotalMinutes:0.##} minutes";
            throw new TimeoutException($"OpenSfM {stage} exceeded the {timeLimit} operation limit. See {stderr}.");
        }
    }

    internal static TimeSpan? ResolveOperationTimeout(OpenSfmResourceLimits? resources, TimeSpan? fallback = null) =>
        resources?.NoOperationTimeLimit == true ? null : resources?.OperationTimeoutOverride ?? fallback ?? StandardStageTimeout;

    private static string[] BudgetedArguments(string[] arguments) => arguments switch
    {
        [var isolation, "-B", "-c", var launcher, .. var rest] => [isolation, "-B", "-c", AwaitProcessBudget + launcher, .. rest],
        [var isolation, "-B", var script, .. var rest] => [isolation, "-B", "-c", RunBoundScript, script, .. rest],
        _ => throw new ArgumentException("The native process does not have a supported resource-bounded launch.", nameof(arguments))
    };

    private static async Task<string> HashFileAsync(string file, CancellationToken token)
    {
        await using var stream = File.OpenRead(file);
        return await HashAsync(stream, token).ConfigureAwait(false);
    }

    private static async Task<string> HashAsync(Stream stream, CancellationToken token) =>
        Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));

    private static void RequireFile(string path)
    {
        if (new FileInfo(path).Length == 0)
            throw new InvalidDataException($"OpenSfM wrote an empty artifact. {path}");
    }

    private static bool IsInside(string path, string directory)
    {
        string relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal sealed record StageRun(string Stage, double ElapsedSeconds, int ExitCode, string Stdout, string Stderr,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? TimeoutSeconds = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NoElapsedTimeLimit = false);
    private sealed record FileInput(string Name, string Path, string Sha256);
    private sealed record ImageInput(string Name, string Path, string Sha256, GpsPrior? Prior);
    private sealed record GpsPrior(double Latitude, double Longitude, double Altitude, double North, double East, double Up)
    {
        public void Validate()
        {
            if (!ToOpenSfm().Values.All(double.IsFinite) || Latitude is < -90 or > 90 || Longitude is < -180 or > 180 ||
                Altitude > 10000 || North < 0.001 || East < 0.001 || Up < 0.001)
                throw new InvalidDataException("RTK camera coordinates or uncertainties exceed the pinned engine's supported range.");
        }

        public Dictionary<string, double> ToOpenSfm() => new()
        {
            ["latitude"] = Latitude, ["longitude"] = Longitude, ["altitude"] = Altitude,
            ["latitude_std"] = North, ["longitude_std"] = East, ["altitude_std"] = Up
        };
    }
}
