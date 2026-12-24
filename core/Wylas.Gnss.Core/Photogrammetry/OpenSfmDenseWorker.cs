using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Projects;
using Wylas.Gnss.Core.Resources;

namespace Wylas.Gnss.Core.Photogrammetry;

public enum OpenSfmDenseResolution { Fast, Moderate, Max }

public sealed record OpenSfmDenseSettings(int MaximumImageSize = 1600, string? OutputHorizontalCrs = null, bool ExportLaz = false,
    PhotogrammetryOutputReference? OutputReference = null, OpenSfmResourceLimits? Resources = null, bool MatchOrthoTarget = false,
    OpenSfmDenseTargetEvidence? OrthoTargetEvidence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OpenSfmDenseResolution? SourceResolution = null,
    bool MergeCloudTiles = true)
{
    private const double BaseTimeoutImageSize = 1600;
    internal int EffectiveMaximumImageSize => Math.Min(MaximumImageSize, Resources?.MaximumGpuImageDimension ?? MaximumImageSize);
    internal TimeSpan? DepthMapTimeoutOverride => DepthMapTimeout(EffectiveMaximumImageSize);

    internal static TimeSpan? DepthMapTimeout(int effectiveMaximum)
    {
        double sizeRatio = Math.Min(effectiveMaximum / BaseTimeoutImageSize, 2);
        return sizeRatio > 1 ? OpenSfmInitialWorker.StandardStageTimeout * (sizeRatio * sizeRatio) : null;
    }

    /// <summary>Gets the requested long edge for one original, subject to the selected workstation image ceiling.</summary>
    public static int SourceRelativeImageSize(OpenSfmDenseResolution resolution, int sourceLongEdge, int? workstationCap = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceLongEdge);
        if (workstationCap is int cap)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cap, nameof(workstationCap));
        int divisor = resolution switch
        {
            OpenSfmDenseResolution.Fast => 4,
            OpenSfmDenseResolution.Moderate => 2,
            OpenSfmDenseResolution.Max => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(resolution))
        };
        int requested = Math.Max(1, sourceLongEdge / divisor);
        return Math.Min(requested, workstationCap ?? requested);
    }

    internal void Validate()
    {
        if (MaximumImageSize is < 320 or > 3200)
            throw new ArgumentOutOfRangeException(nameof(MaximumImageSize), "Choose a maximum dense image dimension from 320 to 3200 pixels.");
        if (SourceResolution is { } relative && !Enum.IsDefined(relative))
            throw new ArgumentException("Choose a valid source-relative depth preset.", nameof(SourceResolution));
        if (OutputHorizontalCrs is { } crs && (!crs.StartsWith("EPSG:", StringComparison.Ordinal) ||
            !int.TryParse(crs.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out int code) || code <= 0))
            throw new ArgumentException("Enter a projected horizontal CRS as EPSG: followed by its code.", nameof(OutputHorizontalCrs));
        if (OutputReference is { } output)
        {
            CoordinateUnits.RequireKnown(output.HeightUnit);
            if (OutputHorizontalCrs is not null || output.HorizontalEpsg is <= 0 ||
                output.Geoid is not (ProjectGeoid.NoneEllipsoidal or ProjectGeoid.Geoid18Navd88))
                throw new ArgumentException("Supply one supported project projection and height reference.", nameof(OutputReference));
        }
        Resources?.Validate();
    }
}

public sealed record OpenSfmDenseResult(string RunDirectory, string ReceiptPath, string? PointCloudPath, string? LasPath,
    long PointCount, string HorizontalCrs, string HeightReference, string GeographicCrs, decimal? CoordinateEpoch,
    int UndistortedViews, int ViewsWithValidDepth, IReadOnlyDictionary<string, string> Artifacts,
    IReadOnlyDictionary<string, string> Products, double? MeanPointsPerBoundingSquareMetre = null,
    double? OccupiedFractionOfBoundingGrid = null, double HorizontalMetresPerUnit = 1,
    LinearUnit HeightUnit = LinearUnit.Meter, ProjectGeoid Geoid = ProjectGeoid.NoneEllipsoidal, string? GeoidGridSha256 = null,
    string? ResumedDepthRevision = null, bool MergeCloudTiles = true);

/// <summary>Stages an immutable sparse revision and runs the pinned OpenSfM dense pipeline.</summary>
public static partial class OpenSfmDenseWorker
{
    public const string ReceiptName = "dense-run.json";
    private const string ViewImagePlanName = "dense-view-image-plan.json";
    private const string ToolResource = "Wylas.Gnss.Core.Photogrammetry.OpenSfmDenseTool.py";
    private const string PlyRelative = "undistorted/depthmaps/fused.ply";
    private const string LasRelative = "undistorted/depthmaps/fused.las";
    private const string LazRelative = "undistorted/depthmaps/fused.laz";
    private const string CloudTilePrefix = "undistorted/depthmaps/las-tiles/fused_batch_";
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly string[] SparseCopies = ["reconstruction.json", "reference_lla.json", "camera_models.json"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        AllowDuplicateProperties = false
    };

    internal static async Task<OpenSfmDenseResult> RunAsync(OpenSfmInitialRuntime runtime, string sparseEngineDirectory,
        string runDirectory, OpenSfmDenseSettings settings, IProgress<string>? progress = null, CancellationToken token = default,
        PhotogrammetrySurfaceTelemetry? telemetry = null, DepthCheckpointLineage? checkpointLineage = null,
        OpenSfmSurfaceRun? previousAttempt = null, IReadOnlyDictionary<string, SourcePhoto>? verifiedPhotoPaths = null,
        IReadOnlyCollection<string>? retainedImages = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        string sparse = Path.GetFullPath(sparseEngineDirectory);
        string run = Path.GetFullPath(runDirectory);
        if (Path.Exists(run) || IsWithin(run, sparse))
            throw new IOException("Select a new dense run directory outside the sparse engine dataset.");

        await OpenSfmInitialWorker.WorkerSlot.WaitAsync(token).ConfigureAwait(false);
        var locks = new List<FileStream>();
        try
        {
            telemetry?.Begin(1, "Verifying and staging registered images");
            var verified = await OpenSfmInitialWorker.VerifyRuntimeAsync(runtime, token).ConfigureAwait(false);
            await using var sourceSeal = File.OpenRead(Path.Combine(sparse, "initial-run.json"));
            string sourceDigest = await DigestAsync(sourceSeal, token).ConfigureAwait(false);
            sourceSeal.Position = 0;
            using var source = await JsonDocument.ParseAsync(sourceSeal, cancellationToken: token).ConfigureAwait(false);
            var receipt = source.RootElement;
            string? wheel = receipt.GetProperty("wheelSha256").GetString();
            string expectedWheel = verified.CanonicalTrialPackageDirectory is null
                ? OpenSfmInitialWorker.WheelSha256 : OpenSfmInitialWorker.CanonicalTrialWheelSha256;
            if (receipt.GetProperty("state").GetString() != "review" || wheel != expectedWheel ||
                receipt.GetProperty("sourceCommit").GetString() != OpenSfmInitialWorker.SourceCommit)
                throw new InvalidDataException("The dense runtime must match the completed sparse revision.");
            string? crs = receipt.GetProperty("coordinateCrs").GetString();
            if (crs is not ("EPSG:4979" or "EPSG:6319") || receipt.GetProperty("geoidOffsetMetres").GetDouble() != 0)
                throw new InvalidDataException("Choose a supported elliptic sparse reference with zero geoid offset.");
            decimal? epoch = receipt.TryGetProperty("coordinateEpoch", out var epochElement) && epochElement.ValueKind == JsonValueKind.Number
                ? epochElement.GetDecimal() : null;
            var admitted = receipt.GetProperty("files").Deserialize<SourcePhoto[]>(Json) ??
                throw new InvalidDataException("The sparse receipt has no original image roster.");

            Directory.CreateDirectory(run);
            using var marker = new FileStream(Path.Combine(run, "active-run.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            Directory.CreateDirectory(Path.Combine(run, "engine-logs"));
            string receiptPath = Path.Combine(run, ReceiptName);
            var stages = new List<OpenSfmInitialWorker.StageRun>();
            var running = new RunReceipt(1, "running", DateTimeOffset.UtcNow, null, sparse, sourceDigest, expectedWheel,
                settings, stages, null, null, null, null, null, null, null,
                settings.SourceResolution is null ? settings.EffectiveMaximumImageSize : null);
            WriteReceipt(receiptPath, running);
            try
            {
                var geoid = settings.OutputReference?.Geoid ?? ProjectGeoid.NoneEllipsoidal;
                var heightUnit = settings.OutputReference?.HeightUnit ?? LinearUnit.Meter;
                await using var grid = await ResolveGridAsync(geoid, crs, epoch, token).ConfigureAwait(false);
                string[] heightArguments = HeightArguments(heightUnit, grid);
                string horizontal = settings.OutputReference?.HorizontalEpsg is int epsg
                    ? FormattableString.Invariant($"EPSG:{epsg}") : settings.OutputHorizontalCrs ?? "";
                progress?.Report("Verifying the sparse revision and original image roster");
                var artifacts = receipt.GetProperty("artifacts");
                foreach (string file in SparseCopies)
                    await CopyVerifiedAsync(sparse, run, file, artifacts.GetProperty(file).GetString(), token).ConfigureAwait(false);
                var (photos, roster) = ReadRegisteredRoster(run, receipt.GetProperty("result"), admitted, retainedImages);
                if (verifiedPhotoPaths is not null)
                    photos = BindVerifiedPhotoPaths(photos, verifiedPhotoPaths);
                running = running with { PhotoRoster = roster };
                WriteReceipt(receiptPath, running);
                var registered = roster.RegisteredImages.ToHashSet(StringComparer.Ordinal);
                var admittedNames = admitted.Select(photo => photo.Name).ToHashSet(StringComparer.Ordinal);
                bool partial = roster.OmittedImages.Length != 0;
                bool subset = roster.ReviewExcludedImages is { Length: > 0 };
                var viewSizes = settings.SourceResolution.HasValue ? new SortedDictionary<string, int>(StringComparer.Ordinal) : null;
                int verifiedPhotos = 0;
                foreach (var photo in photos)
                {
                    if (Path.GetFileName(photo.Path) != photo.Name || !Path.IsPathFullyQualified(photo.Path) ||
                        photo.Path.IndexOfAny(['\r', '\n']) >= 0 || IsWithin(photo.Path, run))
                        throw new InvalidDataException("The sparse image reference is invalid for the dense dataset.");
                    var image = File.OpenRead(photo.Path);
                    locks.Add(image);
                    if (await DigestAsync(image, token).ConfigureAwait(false) != photo.Sha256)
                        throw new InvalidDataException($"The original image changed after Step 1. {photo.Name}");
                    if (viewSizes is not null && settings.SourceResolution is { } sourceResolution)
                    {
                        image.Position = 0;
                        var jpeg = DjiRtkPhoto.Read(image);
                        viewSizes.Add(photo.Name, OpenSfmDenseSettings.SourceRelativeImageSize(sourceResolution,
                            Math.Max(jpeg.Width, jpeg.Height), settings.Resources?.MaximumGpuImageDimension));
                    }
                    verifiedPhotos++;
                    if (verifiedPhotos % 8 == 0 || verifiedPhotos == photos.Length)
                        telemetry?.Items(verifiedPhotos, photos.Length, "verified photos");
                }
                string? viewImagePlanHash = null;
                int effectiveMaximum = settings.EffectiveMaximumImageSize;
                if (viewSizes is not null)
                {
                    effectiveMaximum = viewSizes.Values.Max();
                    byte[] plan = JsonSerializer.SerializeToUtf8Bytes(viewSizes, Json);
                    viewImagePlanHash = Convert.ToHexStringLower(SHA256.HashData(plan));
                    await File.WriteAllBytesAsync(StageFile(run, ViewImagePlanName), plan, token).ConfigureAwait(false);
                    running = running with { EffectiveMaximumImageSize = effectiveMaximum };
                    WriteReceipt(receiptPath, running);
                }
                await File.WriteAllLinesAsync(Path.Combine(run, "image_list.txt"), photos.Select(photo => photo.Path), token).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(run, "config.yaml"), Config(settings, effectiveMaximum, viewImagePlanHash), token)
                    .ConfigureAwait(false);
                string? trackHash = artifacts.GetProperty("tracks.csv").GetString();
                if (partial)
                {
                    await StageRegisteredTracksAsync(sparse, run, trackHash, admittedNames, registered, token).ConfigureAwait(false);
                    if (subset)
                        await StageReviewedReconstructionAsync(run, registered, token).ConfigureAwait(false);
                }
                else
                    await CopyVerifiedAsync(sparse, run, "tracks.csv", trackHash, token).ConfigureAwait(false);
                if (receipt.GetProperty("inputs").TryGetProperty("exif_overrides.json", out var priorDigest))
                {
                    if (partial)
                        await StageRegisteredPriorsAsync(sparse, run, priorDigest.GetString(), admittedNames, registered, token)
                            .ConfigureAwait(false);
                    else
                        await CopyVerifiedAsync(sparse, run, "exif_overrides.json", priorDigest.GetString(), token).ConfigureAwait(false);
                }
                var registeredMasks = registered.Select(name => "masks/" + name + ".png").ToHashSet(StringComparer.Ordinal);
                foreach (var input in receipt.GetProperty("inputs").EnumerateObject()
                             .Where(item => item.Name.StartsWith("masks/", StringComparison.Ordinal) &&
                                 (!partial || registeredMasks.Contains(item.Name))))
                    await CopyVerifiedAsync(sparse, run, input.Name, input.Value.GetString(), token).ConfigureAwait(false);

                using var hardware = new WindowsWorkstationProbe(run);
                var snapshot = hardware.Capture(activeWorkers: 1);
                long maxSamples = viewSizes?.Values.Sum(size => (long)size * size) ?? (long)photos.Length * effectiveMaximum * effectiveMaximum;
                long requiredDisk = Math.Max(GiB, 32L * maxSamples);
                if (snapshot.AvailableDiskBytes < requiredDisk || snapshot.AvailableMemoryBytes < 2 * GiB)
                    throw new InvalidOperationException("The dense run needs more free workspace disk space or available physical memory.");
                running = running with { Workstation = snapshot };

                async Task Native(int index, string label, string stage, Action<string>? observeStderr = null,
                    TimeSpan? timeoutOverride = null)
                {
                    progress?.Report(stage.Replace('_', ' '));
                    telemetry?.Begin(index, label);
                    stages.Add(await OpenSfmInitialWorker.RunProcessAsync(verified, run, stage,
                        ["-s", "-B", "-c", OpenSfmInitialWorker.Launcher, verified.CanonicalTrialPackageDirectory ?? "", verified.EntryPoint, stage, run],
                        token, settings.Resources, telemetry?.Enabled == true ? observeStderr : null, timeoutOverride).ConfigureAwait(false));
                    WriteReceipt(receiptPath, running);
                }

                async Task Tool(int index, string label, string stage, params string[] args)
                {
                    progress?.Report(stage.Replace('_', ' '));
                    telemetry?.Begin(index, label);
                    stages.Add(await RunToolAsync(verified, run, stage, args, token, settings.Resources).ConfigureAwait(false));
                    WriteReceipt(receiptPath, running);
                }

                await Tool(2, "Checking the GPU and output reference", "dense_probe", ["probe", crs, horizontal, .. heightArguments]).ConfigureAwait(false);
                using var probeDoc = ReadLog(run, "dense-probe.json");
                string projected = probeDoc.RootElement.GetProperty("horizontalCrs").GetString()!;
                double horizontalMetresPerUnit = probeDoc.RootElement.GetProperty("horizontalMetresPerUnit").GetDouble();
                running = running with { ProjectionAndGpu = probeDoc.RootElement.Clone(),
                    AdapterSha256 = await HashFileAsync(Path.Combine(run, "engine-logs", "dense-tool.py"), token).ConfigureAwait(false) };
                DepthCheckpointIdentity? checkpointIdentity = checkpointLineage is null ? null
                    : new(checkpointLineage, sourceDigest, expectedWheel, running.AdapterSha256!,
                        DepthCheckpointSettingsSha256(settings),
                        await HashFileAsync(Path.Combine(run, "config.yaml"), token).ConfigureAwait(false));
                string? resumed = checkpointIdentity is null ? null
                    : await TryRestorePreviousDepthCheckpointAsync(previousAttempt, run, checkpointIdentity, registered, progress, token)
                        .ConfigureAwait(false);
                if (resumed is null)
                {
                    await Native(3, "Undistorting registered images", "undistort").ConfigureAwait(false);
                    if (partial || viewSizes is not null)
                        VerifyUndistortedRoster(run, registered);
                    telemetry?.LoadViewMapping(run, registered);
                    await Native(4, "Grouping overlapping views", "dense_clustering").ConfigureAwait(false);
                    await Native(5, "Computing raw depth maps", "compute_depthmaps", line => telemetry?.ObserveDepth(run, line),
                        OpenSfmDenseSettings.DepthMapTimeout(effectiveMaximum)).ConfigureAwait(false);
                }
                else
                {
                    running = running with { ResumedDepthRevision = resumed };
                    WriteReceipt(receiptPath, running);
                    telemetry?.LoadViewMapping(run, registered);
                }

                await Tool(7, "Checking useful depth in the cleaned views", "dense_depth_validation", "depth-check").ConfigureAwait(false);
                using var depths = ReadLog(run, "dense-depth-validation.json");
                int undistortedViews = depths.RootElement.GetProperty("undistortedViews").GetInt32();
                int validDepths = depths.RootElement.GetProperty("validDepthViews").GetArrayLength();
                telemetry?.ValidatedDepth(depths.RootElement);
                running = running with { DepthValidation = depths.RootElement.Clone() };
                if (checkpointIdentity is not null)
                {
                    telemetry?.Begin(7, "Saving the verified cleaned-depth checkpoint");
                    progress?.Report("Saving the verified cleaned-depth checkpoint");
                    string? checkpointHash = await SaveDepthCheckpointAsync(run, checkpointIdentity, registered, progress, token)
                        .ConfigureAwait(false);
                    running = running with { DepthCheckpointSha256 = checkpointHash };
                    WriteReceipt(receiptPath, running);
                    if (checkpointHash is not null)
                        progress?.Report("Verified cleaned-depth checkpoint saved");
                }
                await Native(8, "Fusing cleaned depths into a point cloud", "fuse_depthmaps", line => telemetry?.ObserveFusion(line, run, crs)).ConfigureAwait(false);
                string[] cloudArguments = settings.ExportLaz ? ["--laz", .. heightArguments] : heightArguments;
                if (settings.MergeCloudTiles)
                {
                    await Tool(9, "Merging and projecting the point cloud", "dense_merging", ["merge", crs, projected, .. heightArguments])
                        .ConfigureAwait(false);
                    await Tool(10, "Checking the exported point cloud", "dense_cloud_validation", ["cloud-check", crs, projected, .. cloudArguments])
                        .ConfigureAwait(false);
                }
                else
                {
                    await Tool(9, "Writing separate project-grid cloud tiles", "dense_cloud_tiles", ["cloud-tiles", crs, projected, .. cloudArguments])
                        .ConfigureAwait(false);
                    await Tool(10, "Checking each exported cloud tile", "dense_cloud_validation", ["cloud-tiles-check", crs, projected, .. cloudArguments])
                        .ConfigureAwait(false);
                }
                using var cloud = ReadLog(run, "dense-cloud-validation.json");
                long count = cloud.RootElement.GetProperty("pointCount").GetInt64();
                var cloudStatistics = cloud.RootElement.GetProperty("localCloudStatistics");

                telemetry?.Begin(11, "Recording dense outputs and provenance");
                var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
                var dependencyFiles = Directory.EnumerateFiles(run)
                    .Where(path => Path.GetFileName(path) is not (ReceiptName or "active-run.lock"));
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
                    IgnoreInaccessible = false };
                dependencyFiles = dependencyFiles.Concat(Directory.EnumerateFiles(Path.Combine(run, "undistorted"), "*", options));
                if (running.DepthCheckpointSha256 is not null)
                    dependencyFiles = dependencyFiles.Concat([StageFile(run, DepthProofPath), StageFile(run, DepthReviewPath)]);
                string masks = Path.Combine(run, "masks");
                if (Directory.Exists(masks))
                    dependencyFiles = dependencyFiles.Concat(Directory.EnumerateFiles(masks, "*", options));
                foreach (string file in dependencyFiles.Order(StringComparer.Ordinal))
                    hashes.Add(Path.GetRelativePath(run, file).Replace('\\', '/'), await HashFileAsync(file, token).ConfigureAwait(false));
                string[] outputPaths = settings.MergeCloudTiles
                    ? settings.ExportLaz ? [PlyRelative, LasRelative, LazRelative] : [PlyRelative, LasRelative]
                    : ReadCloudTileProducts(cloud.RootElement, count, settings.ExportLaz);
                var products = outputPaths.ToDictionary(path => path, path => hashes[path], StringComparer.Ordinal);
                var result = new OpenSfmDenseResult(run, receiptPath, settings.MergeCloudTiles ? StageFile(run, PlyRelative) : null,
                    settings.MergeCloudTiles ? StageFile(run, LasRelative) : null,
                    count, projected, HeightReference(geoid, heightUnit), crs, epoch, undistortedViews, validDepths, hashes, products,
                    ReadNumber(cloudStatistics, "meanPointsPerBoundingSquareMetre"),
                    ReadNumber(cloudStatistics, "occupiedFractionOfBoundingGrid"), horizontalMetresPerUnit,
                    heightUnit, geoid, grid?.Sha256, resumed, settings.MergeCloudTiles);
                WriteReceipt(receiptPath, running with { State = "review", FinishedUtc = DateTimeOffset.UtcNow, Result = result,
                    CloudValidation = cloud.RootElement.Clone() });
                return result;
            }
            catch (Exception error)
            {
                WriteReceipt(receiptPath, running with { State = error is OperationCanceledException ? "cancelled" : "failed",
                    FinishedUtc = DateTimeOffset.UtcNow, Detail = error.Message });
                throw;
            }
        }
        finally
        {
            foreach (var locked in locks)
                await locked.DisposeAsync().ConfigureAwait(false);
            OpenSfmInitialWorker.WorkerSlot.Release();
        }
    }

    public static async Task<OpenSfmDenseResult> VerifyAsync(string runDirectory, CancellationToken token = default)
    {
        string run = Path.GetFullPath(runDirectory);
        string receiptPath = Path.Combine(run, ReceiptName);
        if (File.Exists(Path.Combine(run, "active-run.lock")))
        {
            // A completed attempt leaves its marker file in place, but an active process holds it exclusively.
            using var marker = File.OpenRead(Path.Combine(run, "active-run.lock"));
        }
        using var stream = File.OpenRead(receiptPath);
        var receipt = await JsonSerializer.DeserializeAsync<RunReceipt>(stream, Json, token).ConfigureAwait(false);
        if (receipt is not { Schema: 1, State: "review", Result: { PointCount: > 0 } result } ||
            result.GeographicCrs is not ("EPSG:4979" or "EPSG:6319") ||
            result.HorizontalMetresPerUnit is not (1 or 0.3048) && Math.Abs(result.HorizontalMetresPerUnit - 1200d / 3937d) > 1e-12 ||
            !double.IsFinite(result.HorizontalMetresPerUnit) || result.HeightReference != HeightReference(result.Geoid, result.HeightUnit) ||
            (result.Geoid == ProjectGeoid.Geoid18Navd88 && (result.CoordinateEpoch != 2010m || result.GeographicCrs != "EPSG:6319" ||
                result.GeoidGridSha256 != ProjectCoordinateTools.Geoid18ConusGridSha256)) ||
            (result.Geoid != ProjectGeoid.Geoid18Navd88 && result.GeoidGridSha256 is not null) ||
            receipt.Settings is null || result.MergeCloudTiles != receipt.Settings.MergeCloudTiles ||
            (result.MergeCloudTiles && (!result.Products.ContainsKey(PlyRelative) || !result.Products.ContainsKey(LasRelative))) ||
            !result.Artifacts.ContainsKey("config.yaml") || !result.Artifacts.ContainsKey("reference_lla.json") ||
            result.Products.Any(file => !result.Artifacts.TryGetValue(file.Key, out string? hash) || hash != file.Value) ||
            !result.Artifacts.Keys.Any(path => path.StartsWith("undistorted/depthmaps/", StringComparison.Ordinal) &&
                path.EndsWith(".clean.npz", StringComparison.Ordinal)))
            throw new InvalidDataException("The dense receipt lacks verified products or reusable depth artifacts.");
        if (!result.MergeCloudTiles && (receipt.CloudValidation is not { } validation ||
            !ReadCloudTileProducts(validation, result.PointCount, receipt.Settings.ExportLaz).ToHashSet(StringComparer.Ordinal)
                .SetEquals(result.Products.Keys)))
            throw new InvalidDataException("The dense receipt has a mismatch with its verified cloud tile roster.");
        foreach (var file in result.Artifacts)
        {
            string path = StageFile(run, file.Key);
            if (await HashFileAsync(path, token).ConfigureAwait(false) != file.Value)
                throw new InvalidDataException($"A retained Step 2 artifact changed. {file.Key}");
        }
        if (receipt.PhotoRoster is { OmittedImages.Length: > 0 } roster)
        {
            var registered = roster.RegisteredImages.ToHashSet(StringComparer.Ordinal);
            var omitted = roster.OmittedImages.ToHashSet(StringComparer.Ordinal);
            if (registered.Count < 3 || registered.Count != roster.RegisteredImages.Length ||
                omitted.Count != roster.OmittedImages.Length || registered.Overlaps(omitted) ||
                registered.Count + omitted.Count != roster.AdmittedCount ||
                !result.Artifacts.ContainsKey("undistorted/undistorted_shot_ids.json") ||
                !result.Artifacts.ContainsKey("undistorted/reconstruction.json"))
                throw new InvalidDataException("The retained dense revision has inconsistent sparse photo roster evidence.");
            VerifyUndistortedRoster(run, registered);
        }
        return result with { RunDirectory = run, ReceiptPath = receiptPath,
            PointCloudPath = result.MergeCloudTiles ? StageFile(run, PlyRelative) : null,
            LasPath = result.MergeCloudTiles ? StageFile(run, LasRelative) : null };
    }

    private static string[] ReadCloudTileProducts(JsonElement validation, long pointCount, bool exportLaz)
    {
        if (pointCount <= 0 || validation.ValueKind != JsonValueKind.Object ||
            !validation.TryGetProperty("tiles", out var tiles) || tiles.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The cloud-tile validation is missing its tile roster.");
        var output = new List<string>();
        var batches = new HashSet<int>();
        long pointsRemaining = pointCount;
        foreach (var tile in tiles.EnumerateArray())
        {
            if (tile.ValueKind != JsonValueKind.Object || !tile.TryGetProperty("batchIndex", out var batchIndex) ||
                batchIndex.ValueKind != JsonValueKind.Number || !batchIndex.TryGetInt32(out int batch) || batch < 0 || !batches.Add(batch) ||
                !tile.TryGetProperty("pointCount", out var tilePoints) || tilePoints.ValueKind != JsonValueKind.Number ||
                !tilePoints.TryGetInt64(out long count) || count <= 0 || count > pointsRemaining ||
                !tile.TryGetProperty("pointClouds", out var clouds) || clouds.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("A cloud tile lacks valid output or point-count evidence.");
            pointsRemaining -= count;
            string stem = CloudTilePrefix + batch.ToString("D4", CultureInfo.InvariantCulture);
            string[] expected = exportLaz ? [stem + ".las", stem + ".laz"] : [stem + ".las"];
            var paths = clouds.EnumerateArray().Select(cloud => cloud.GetProperty("relativePath").GetString()).ToArray();
            if (!paths.SequenceEqual(expected, StringComparer.Ordinal))
                throw new InvalidDataException("A cloud tile's generated LAS or LAZ path differs from its validated batch.");
            output.AddRange(expected);
        }
        if (pointsRemaining != 0)
            throw new InvalidDataException("The validated cloud tile counts do not add up to the dense point count.");
        return output.ToArray();
    }

    internal static (SourcePhoto[] Registered, DensePhotoRoster Roster) ReadRegisteredRoster(string run,
        JsonElement result, SourcePhoto[] admitted, IReadOnlyCollection<string>? retainedImages = null)
    {
        var admittedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var photo in admitted)
        {
            if (photo is null || string.IsNullOrWhiteSpace(photo.Name) || !admittedNames.Add(photo.Name) ||
                photo.Name.IndexOfAny(['\r', '\n', '\t']) >= 0 ||
                string.IsNullOrWhiteSpace(photo.Path) || Path.GetFileName(photo.Path) != photo.Name ||
                photo.Sha256 is not { Length: 64 } || !photo.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("The sparse receipt has an invalid or repeated original image reference.");
        }
        var registered = ReadModelShotNames(StageFile(run, "reconstruction.json"));
        var photos = admitted.Where(photo => registered.Contains(photo.Name)).ToArray();
        var omitted = admitted.Where(photo => !registered.Contains(photo.Name)).Select(photo => photo.Name).ToArray();
        string[]? reportedOmissions = result.TryGetProperty("unregisteredImages", out var missing) && missing.ValueKind != JsonValueKind.Null
            ? missing.Deserialize<string[]>(Json) : null;
        if (registered.Count < 3 || registered.Count != photos.Length ||
            result.GetProperty("cameraCount").GetInt32() != registered.Count ||
            omitted.Length != (reportedOmissions?.Length ?? 0) ||
            !omitted.ToHashSet(StringComparer.Ordinal).SetEquals(reportedOmissions ?? []))
            throw new InvalidDataException("Dense processing requires at least three registered cameras and a single verified component whose omissions match the sparse receipt.");
        string[]? excluded = null;
        if (retainedImages is not null)
        {
            var retained = retainedImages.ToHashSet(StringComparer.Ordinal);
            if (retained.Count != retainedImages.Count || retained.Count < 3 || !retained.IsSubsetOf(registered))
                throw new InvalidDataException("The camera review must retain at least three distinct registered cameras.");
            if (retained.Count < registered.Count)
            {
                excluded = photos.Where(photo => !retained.Contains(photo.Name)).Select(photo => photo.Name).ToArray();
                omitted = admitted.Where(photo => !retained.Contains(photo.Name)).Select(photo => photo.Name).ToArray();
                photos = photos.Where(photo => retained.Contains(photo.Name)).ToArray();
            }
        }
        return (photos, new(admitted.Length, photos.Select(photo => photo.Name).ToArray(), omitted, excluded));
    }

    internal static SourcePhoto[] BindVerifiedPhotoPaths(SourcePhoto[] sealedRoster, IReadOnlyDictionary<string, SourcePhoto> verified) =>
        sealedRoster.Select(photo =>
        {
            if (!verified.TryGetValue(photo.Name, out var current) || current.Name != photo.Name || current.Sha256 != photo.Sha256 ||
                !Path.IsPathFullyQualified(current.Path) || Path.GetFileName(current.Path) != photo.Name ||
                current.Path.IndexOfAny(['\r', '\n']) >= 0)
                throw new InvalidDataException($"The verified JPEG does not match the accepted Step 1 roster. {photo.Name}");
            return photo with { Path = current.Path };
        }).ToArray();

    private static HashSet<string> ReadModelShotNames(string path)
    {
        using var file = File.OpenRead(path);
        using var model = JsonDocument.Parse(file, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (model.RootElement.ValueKind != JsonValueKind.Array || model.RootElement.GetArrayLength() != 1)
            throw new InvalidDataException("Dense processing requires one connected sparse reconstruction component.");
        return model.RootElement[0].GetProperty("shots").EnumerateObject().Select(shot => shot.Name).ToHashSet(StringComparer.Ordinal);
    }

    internal static void VerifyUndistortedRoster(string run, IReadOnlySet<string> registered)
    {
        using var input = File.OpenRead(StageFile(run, "undistorted/undistorted_shot_ids.json"));
        using var mapping = JsonDocument.Parse(input, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var original = new HashSet<string>(StringComparer.Ordinal);
        var derivatives = new HashSet<string>(StringComparer.Ordinal);
        foreach (var photo in mapping.RootElement.EnumerateObject())
        {
            if (!registered.Contains(photo.Name) || !original.Add(photo.Name) ||
                photo.Value.ValueKind != JsonValueKind.Array || photo.Value.GetArrayLength() == 0)
                throw new InvalidDataException("The undistorted views are outside the registered sparse photo subset.");
            foreach (var view in photo.Value.EnumerateArray())
                if (view.ValueKind != JsonValueKind.String || view.GetString() is not { Length: > 0 } name || !derivatives.Add(name))
                    throw new InvalidDataException("The undistorted dataset contains an invalid or repeated view identity.");
        }
        if (!original.SetEquals(registered) || !derivatives.SetEquals(ReadModelShotNames(StageFile(run, "undistorted/reconstruction.json"))))
            throw new InvalidDataException("The undistorted reconstruction does not match the registered sparse photo subset.");
    }

    internal static async Task StageRegisteredTracksAsync(string source, string run, string? hash, IReadOnlySet<string> admitted,
        IReadOnlySet<string> registered, CancellationToken token)
    {
        const string relative = "tracks.csv";
        const string header = "OPENSFM_TRACKS_VERSION_v2";
        await using var input = await OpenVerifiedSourceAsync(source, relative, hash, token).ConfigureAwait(false);
        using var reader = new StreamReader(input, new UTF8Encoding(false, true));
        if (await reader.ReadLineAsync(token).ConfigureAwait(false) != header)
            throw new InvalidDataException("Partial dense reconstruction requires the pinned OpenSfM version 2 track format.");
        await using var file = new FileStream(StageFile(run, relative), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(file) { NewLine = "\n" };
        await writer.WriteLineAsync(header.AsMemory(), token).ConfigureAwait(false);
        long retained = 0;
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } row)
        {
            int split = row.IndexOf('\t');
            if (split <= 0 || !admitted.Contains(row[..split]))
                throw new InvalidDataException("A sparse track observation does not identify an admitted photograph.");
            if (!registered.Contains(row[..split]))
                continue;
            await writer.WriteLineAsync(row.AsMemory(), token).ConfigureAwait(false);
            retained++;
        }
        if (retained == 0)
            throw new InvalidDataException("The verified sparse track file has no observations for the registered photographs.");
    }

    internal static async Task StageReviewedReconstructionAsync(string run, IReadOnlySet<string> retained, CancellationToken token)
    {
        string modelPath = StageFile(run, "reconstruction.json");
        string pending = modelPath + ".tmp";
        try
        {
            using var model = await LoadAsync().ConfigureAwait(false);
            var modelPoints = model.RootElement[0].GetProperty("points").EnumerateObject()
                .Select(point => point.Name).ToHashSet(StringComparer.Ordinal);
            var sharedTracks = await FindConnectedReviewedTracksAsync(run, retained, modelPoints, token).ConfigureAwait(false);
            await using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var output = new Utf8JsonWriter(stream);
                output.WriteStartArray();
                output.WriteStartObject();
                int points = 0;
                foreach (var property in model.RootElement[0].EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    switch (property.Name)
                    {
                        case "shots":
                            WriteSubset(output, property, retained);
                            break;
                        case "points":
                            points = WriteSubset(output, property, sharedTracks);
                            break;
                        case "rig_instances":
                            output.WriteStartObject(property.Name);
                            foreach (var instance in property.Value.EnumerateObject())
                            {
                                var cameras = instance.Value.GetProperty("rig_camera_ids");
                                if (!cameras.EnumerateObject().Any(camera => retained.Contains(camera.Name)))
                                    continue;
                                output.WriteStartObject(instance.Name);
                                foreach (var field in instance.Value.EnumerateObject())
                                {
                                    if (field.Name == "rig_camera_ids")
                                        WriteSubset(output, field, retained);
                                    else
                                        field.WriteTo(output);
                                }
                                output.WriteEndObject();
                            }
                            output.WriteEndObject();
                            break;
                        case "pano_shots" when property.Value.EnumerateObject().Any():
                            throw new InvalidDataException("Camera review selection requires a standard perspective photo reconstruction.");
                        default:
                            property.WriteTo(output);
                            break;
                    }
                }
                if (points == 0)
                    throw new InvalidDataException("The retained cameras share no verified sparse points.");
                output.WriteEndObject();
                output.WriteEndArray();
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            File.Move(pending, modelPath, overwrite: true);
        }
        finally { File.Delete(pending); }

        async Task<JsonDocument> LoadAsync()
        {
            await using var input = File.OpenRead(modelPath);
            return await JsonDocument.ParseAsync(input, new JsonDocumentOptions { AllowDuplicateProperties = false }, token)
                .ConfigureAwait(false);
        }

        int WriteSubset(Utf8JsonWriter output, JsonProperty property, IReadOnlySet<string> selected)
        {
            int count = 0;
            output.WriteStartObject(property.Name);
            foreach (var item in property.Value.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                if (!selected.Contains(item.Name))
                    continue;
                item.WriteTo(output);
                count++;
            }
            output.WriteEndObject();
            return count;
        }
    }

    private static async Task<HashSet<string>> FindConnectedReviewedTracksAsync(string run, IReadOnlySet<string> retained,
        IReadOnlySet<string> modelPoints, CancellationToken token)
    {
        using var observations = new StreamReader(StageFile(run, "tracks.csv"), new UTF8Encoding(false, true));
        await observations.ReadLineAsync(token).ConfigureAwait(false);
        var roots = retained.ToDictionary(shot => shot, shot => shot, StringComparer.Ordinal);
        var firstPhoto = new Dictionary<string, string>(StringComparer.Ordinal);
        var shared = new HashSet<string>(StringComparer.Ordinal);
        while (await observations.ReadLineAsync(token).ConfigureAwait(false) is { } row)
        {
            int split = row.IndexOf('\t');
            int end = row.IndexOf('\t', split + 1);
            if (split <= 0 || end <= split + 1)
                throw new InvalidDataException("A sparse track observation has no track identifier.");
            string track = row[(split + 1)..end];
            if (!modelPoints.Contains(track))
                continue;
            string photo = row[..split];
            if (!retained.Contains(photo))
                throw new InvalidDataException("A staged track references a camera omitted during review.");
            if (firstPhoto.TryGetValue(track, out string? previous))
            {
                if (previous == photo)
                    continue;
                shared.Add(track);
                roots[Root(photo)] = Root(previous);
            }
            else
                firstPhoto.Add(track, photo);
        }

        string first = Root(retained.First());
        if (retained.Any(photo => Root(photo) != first))
            throw new InvalidDataException("The retained cameras no longer form one connected sparse component. Restore cameras that connect the overlapping image groups before running Step 2.");
        return shared;

        string Root(string photo)
        {
            while (roots[photo] != photo)
            {
                roots[photo] = roots[roots[photo]];
                photo = roots[photo];
            }
            return photo;
        }
    }

    internal static async Task StageRegisteredPriorsAsync(string source, string run, string? hash, IReadOnlySet<string> admitted,
        IReadOnlySet<string> registered, CancellationToken token)
    {
        const string relative = "exif_overrides.json";
        await using var input = await OpenVerifiedSourceAsync(source, relative, hash, token).ConfigureAwait(false);
        using var priors = await JsonDocument.ParseAsync(input, new JsonDocumentOptions { AllowDuplicateProperties = false }, token)
            .ConfigureAwait(false);
        var values = priors.RootElement.EnumerateObject().ToDictionary(prior => prior.Name, prior => prior.Value, StringComparer.Ordinal);
        if (values.Count != admitted.Count || values.Keys.Any(photo => !admitted.Contains(photo)))
            throw new InvalidDataException("The sparse camera priors do not match the admitted photo roster.");
        var selected = values.Where(prior => registered.Contains(prior.Key)).ToDictionary(StringComparer.Ordinal);
        await using var output = new FileStream(StageFile(run, relative), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(output, selected, Json, token).ConfigureAwait(false);
    }

    internal static async Task<ProjectCoordinateTools.Geoid18GridLease?> ResolveGridAsync(ProjectGeoid geoid, string geographicCrs,
        decimal? epoch, CancellationToken token)
    {
        if (geoid == ProjectGeoid.NoneEllipsoidal)
            return null;
        if (geoid != ProjectGeoid.Geoid18Navd88 || geographicCrs != "EPSG:6319" || epoch != 2010m)
            throw new InvalidDataException("GEOID18 requires verified NAD83(2011) epoch 2010.0 ellipsoid coordinates.");
        return await ProjectCoordinateTools.ResolveGeoid18ConusGridAsync(token).ConfigureAwait(false);
    }

    internal static string[] HeightArguments(LinearUnit unit, ProjectCoordinateTools.Geoid18GridLease? grid)
    {
        string token = unit switch
        {
            LinearUnit.Meter => "m",
            LinearUnit.InternationalFoot => "ft",
            LinearUnit.UsSurveyFoot => "us-ft",
            _ => throw new InvalidDataException("Use metres, international feet or US survey feet for the delivery height.")
        };
        return grid is null ? ["--height-unit", token] : ["--height-unit", token, "--geoid-grid", grid.Path];
    }

    internal static string HeightReference(ProjectGeoid geoid, LinearUnit unit)
    {
        string model = geoid switch
        {
            ProjectGeoid.NoneEllipsoidal => "Ellipsoid height",
            ProjectGeoid.Geoid18Navd88 => ProjectCoordinateTools.Geoid18ConusVerticalReference,
            _ => throw new InvalidDataException("This photogrammetry run has an unsupported height reference.")
        };
        return $"{model} ({(unit switch
        {
            LinearUnit.Meter => "metres",
            LinearUnit.InternationalFoot => "international feet",
            LinearUnit.UsSurveyFoot => "US survey feet",
            _ => throw new InvalidDataException("This photogrammetry run has an unsupported height unit.")
        })})";
    }

    internal static async Task<OpenSfmInitialWorker.StageRun> RunToolAsync(OpenSfmInitialRuntime verified, string run,
        string stage, string[] args, CancellationToken token, OpenSfmResourceLimits? resources = null,
        Action<string>? observeStderr = null)
    {
        string tool = await PrepareDenseToolAsync(run, token).ConfigureAwait(false);
        return await OpenSfmInitialWorker.RunProcessAsync(verified, run, stage,
            ["-s", "-B", "-c", OpenSfmInitialWorker.Launcher, verified.CanonicalTrialPackageDirectory ?? "", tool, .. args],
            token, resources, observeStderr)
            .ConfigureAwait(false);
    }

    internal static async Task<string> PrepareDenseToolAsync(string run, CancellationToken token)
    {
        string logs = Directory.CreateDirectory(Path.Combine(run, "engine-logs")).FullName;
        string tool = Path.Combine(logs, "dense-tool.py");
        await using var resource = typeof(OpenSfmDenseWorker).Assembly.GetManifestResourceStream(ToolResource)
            ?? throw new InvalidOperationException("The installed dense adapter is missing.");
        if (File.Exists(tool))
        {
            if (await HashFileAsync(tool, token).ConfigureAwait(false) != await DigestAsync(resource, token).ConfigureAwait(false))
                throw new InvalidDataException("The staged dense adapter differs from the installed code.");
        }
        else
        {
            await using var file = new FileStream(tool, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await resource.CopyToAsync(file, token).ConfigureAwait(false);
        }
        return tool;
    }

    internal static string Config(OpenSfmDenseSettings settings, int effectiveMaximum, string? viewImagePlanSha256 = null) => FormattableString.Invariant($"""
        processes: {settings.Resources?.CpuWorkers ?? 1}
        io_processes: 1
        proj_cdn_enabled: false
        undistorted_image_max_size: {effectiveMaximum}
        depthmap_max_image_size: {effectiveMaximum}
        opencl_ignore_intel_gpu_device: false
        depthmap_delete_raw_after_clean: true
        depthmap_delete_fusion_batches: true
        depthmap_fusion_mesh_enabled: false
        dsm_enabled: false
        dense_pointcloud_export_las: true
        dense_pointcloud_export_laz: {(settings.ExportLaz ? "true" : "false")}
        """) + "\n" + (viewImagePlanSha256 is null ? "" : $"wylas_dense_view_plan_v1_sha256: '{viewImagePlanSha256}'\n");

    private static string StageFile(string directory, string relative)
    {
        char[] invalidCharacters = Path.GetInvalidFileNameChars();
        string path = directory;
        foreach (string part in relative.Split('/'))
        {
            if (part is "" or "." or ".." || part.IndexOfAny(invalidCharacters) >= 0 || part[^1] is '.' or ' ')
                throw new InvalidDataException("A dense receipt contains an invalid artifact path.");
            path = Path.Combine(path, part);
            if (Path.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Dense artifacts must be physical files in their declared revision.");
        }
        return path;
    }

    private static bool IsWithin(string path, string parent)
    {
        string relative = Path.GetRelativePath(parent, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static async Task CopyVerifiedAsync(string source, string destination, string relative, string? hash, CancellationToken token)
    {
        string output = StageFile(destination, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        await using var input = await OpenVerifiedSourceAsync(source, relative, hash, token).ConfigureAwait(false);
        await using var copy = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await input.CopyToAsync(copy, token).ConfigureAwait(false);
    }

    private static async Task<FileStream> OpenVerifiedSourceAsync(string source, string relative, string? hash, CancellationToken token)
    {
        var input = File.OpenRead(StageFile(source, relative));
        try
        {
            if (await DigestAsync(input, token).ConfigureAwait(false) != hash)
                throw new InvalidDataException($"The sparse artifact changed before dense processing. {relative}");
            input.Position = 0;
            return input;
        }
        catch
        {
            await input.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using var input = File.OpenRead(path);
        return await DigestAsync(input, token).ConfigureAwait(false);
    }

    private static async Task<string> DigestAsync(Stream input, CancellationToken token) =>
        Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));

    private static JsonDocument ReadLog(string run, string artifact) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(run, "engine-logs", artifact)));

    private static double? ReadNumber(JsonElement data, string property) =>
        data.TryGetProperty(property, out var number) && number.ValueKind == JsonValueKind.Number ? number.GetDouble() : null;

    private static void WriteReceipt(string path, RunReceipt receipt)
    {
        string pending = path + ".tmp";
        File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(receipt, Json));
        File.Move(pending, path, overwrite: true);
    }

    internal sealed record SourcePhoto(string Name, string Path, string Sha256);
    internal sealed record DensePhotoRoster(int AdmittedCount, string[] RegisteredImages, string[] OmittedImages,
        string[]? ReviewExcludedImages = null);
    private sealed record RunReceipt(int Schema, string State, DateTimeOffset StartedUtc, DateTimeOffset? FinishedUtc,
        string SparseEngineDirectory, string SparseEngineReceiptSha256, string RuntimeWheelSha256, OpenSfmDenseSettings Settings,
        IReadOnlyList<OpenSfmInitialWorker.StageRun> Stages, OpenSfmDenseResult? Result, string? Detail,
        WorkstationSnapshot? Workstation, string? AdapterSha256, JsonElement? ProjectionAndGpu, JsonElement? DepthValidation,
        JsonElement? CloudValidation, int? EffectiveMaximumImageSize = null, DensePhotoRoster? PhotoRoster = null,
        string? DepthCheckpointSha256 = null, string? ResumedDepthRevision = null);
}
