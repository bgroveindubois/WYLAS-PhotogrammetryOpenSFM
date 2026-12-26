using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wylas.Gnss.Core.Photogrammetry;

public enum OpenSfmSurfaceState { Running, Review, Failed, Cancelled, Interrupted, Stale }

public sealed record OpenSfmSurfaceCoverage(int RegisteredCameras, int AdmittedCameras, string[] UnregisteredImages,
    string[]? ExcludedRegisteredImages = null)
{
    public int RetainedCameras => RegisteredCameras - (ExcludedRegisteredImages?.Length ?? 0);
}

public sealed record OpenSfmCameraReviewRow(string ImageName, bool Registered, double? HorizontalResidualMetres,
    double? UpResidualMetres, double? HorizontalPriorSigmaMetres, double? UpPriorSigmaMetres,
    bool DefaultIncluded = false, bool Included = false);

public sealed record OpenSfmSurfaceReceipt(int SchemaVersion, int Stage, Guid ProjectId, string ProjectSha256,
    string UpstreamRevision, string UpstreamReviewSha256, string UpstreamEngineSha256, DateTimeOffset StartedUtc,
    DateTimeOffset? FinishedUtc, OpenSfmSurfaceState State, string? Summary, string? Issue,
    IReadOnlyDictionary<string, string>? Artifacts = null, string? ReportSha256 = null, string? EngineReceiptRelativePath = null,
    OpenSfmSurfaceCoverage? Coverage = null, string? UpstreamSelectionSha256 = null);

public sealed record OpenSfmSurfaceRun(string DirectoryPath, OpenSfmSurfaceReceipt Receipt)
{
    /// <summary>A manifest is present for verification on retry. Recovery still verifies the receipt fingerprint, lineage and bytes.</summary>
    public bool HasDenseCheckpointCandidate { get; internal init; }

    public async Task<string> VerifyReviewAsync(CancellationToken token = default)
    {
        string file = Path.Combine(DirectoryPath, OpenSfmSurfaceSession.ReportName);
        if (Receipt.State != OpenSfmSurfaceState.Review || Receipt.ReportSha256 is null || Receipt.Artifacts is not { Count: > 0 } ||
            await OpenSfmSurfaceSession.HashAsync(file, token).ConfigureAwait(false) != Receipt.ReportSha256)
            throw new InvalidDataException("The surface run has no current verified review.");
        foreach (var (path, expected) in Receipt.Artifacts)
            if (await OpenSfmSurfaceSession.HashAsync(OpenSfmSurfaceSession.OwnedFile(DirectoryPath, path), token)
                    .ConfigureAwait(false) != expected)
                throw new InvalidDataException($"A surface review artifact changed after processing. {path}");
        return await OpenSfmSurfaceSession.ReviewForDisplayAsync(this, file, token).ConfigureAwait(false);
    }
}

public sealed record OpenSfmSurfaceStatus(OpenSfmStep1Session? Step1, OpenSfmSurfaceRun? Step2, OpenSfmSurfaceRun? Step3,
    bool CanAcceptStep1, bool Step1Accepted, bool CanAcceptStep2, bool Step2Accepted, string? BlockReason)
{
    public bool CanRunStep2 => Step1Accepted && Step2?.Receipt.State != OpenSfmSurfaceState.Running &&
        Step3?.Receipt.State != OpenSfmSurfaceState.Running;
    public bool CanRunStep3 => Step2Accepted && Step2?.Receipt.State != OpenSfmSurfaceState.Running &&
        Step3?.Receipt.State != OpenSfmSurfaceState.Running;
}

/// <summary>Revision and operator-acceptance gates for local evaluation products.</summary>
public static partial class OpenSfmSurfaceSession
{
    internal const string ReportName = "surface-review.html";
    internal const string ReceiptName = "surface-run.json";
    private const string AcceptanceName = "accepted-for-surface-review.json";
    private const string RunLockName = "active-surface.lock";
    private const string SparseReceiptName = "initial-run.json";
    private const string SparseStatsName = "stats/stats.json";
    private const int MaximumReceiptBytes = 24 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public static async Task<OpenSfmSurfaceStatus> StatusAsync(PhotogrammetryProject project, CancellationToken token = default) =>
        (await CurrentAsync(project, token).ConfigureAwait(false)).Status;

    /// <summary>Returns the GSD in metres per pixel from the current, fingerprinted Step 1 statistics.</summary>
    public static async Task<double?> ReadStep1GsdAsync(PhotogrammetryProject project, CancellationToken token = default)
    {
        var current = await CurrentAsync(project, token).ConfigureAwait(false);
        return (await ReadGsdEvidenceAsync(project, current, token).ConfigureAwait(false))?.GsdMetres;
    }

    public static async Task AcceptStep1Async(PhotogrammetryProject project, string expectedDirectoryPath,
        CancellationToken token = default, bool allowPartialRegistration = false,
        IReadOnlyCollection<string>? retainedImages = null)
    {
        string workspace = ManagedDirectory(project);
        if (!Directory.Exists(workspace))
            throw new InvalidOperationException("A current Step 1 review with eligible registered cameras is required.");
        await using var projectLock = AcquireProjectLock(workspace);
        var current = await CurrentAsync(project, token).ConfigureAwait(false);
        if (current.Sparse is not { } source)
            throw new InvalidOperationException("A current Step 1 review with eligible registered cameras is required.");
        RequireSelected(source.DirectoryPath, expectedDirectoryPath);
        var step1 = current.Status.Step1!;
        var coverage = GetPartialCoverage(step1.Receipt);
        if (coverage is not null && !allowPartialRegistration)
            throw new InvalidOperationException("Review the missing camera list and explicitly accept the partial Step 1 revision.");
        var rows = await ReadCameraReviewAsync(project, step1, token).ConfigureAwait(false);
        var registered = rows.Where(row => row.Registered).Select(row => row.ImageName).ToHashSet(StringComparer.Ordinal);
        var requested = retainedImages?.ToArray() ?? rows.Where(row => row.Included).Select(row => row.ImageName).ToArray();
        var selected = requested.ToHashSet(StringComparer.Ordinal);
        if (selected.Count != requested.Length || selected.Count < 3 || !selected.IsSubsetOf(registered))
            throw new InvalidOperationException("Select at least three different registered cameras for dense processing.");
        var excluded = registered.Except(selected).Order(StringComparer.Ordinal).ToArray();
        if (excluded.Length > 0)
            coverage = new(step1.Receipt.CameraCount, rows.Count, coverage?.UnregisteredImages ?? [], excluded);
        await ValidateSparseAsync(project, step1, source, token).ConfigureAwait(false);
        await RequireCurrentAsync(project, source, 2, token, requireAccepted: false).ConfigureAwait(false);
        var previous = current.SparseAcceptance;
        if (previous?.Selection is { } prior && selected.SetEquals(prior.RetainedImages))
            return;
        var selection = new FitSelection(CameraFitLimits(step1.Receipt), selected.Order(StringComparer.Ordinal).ToArray(),
            rows.Where(row => row.Registered && !row.DefaultIncluded).Select(row => row.ImageName).ToArray());
        var history = previous?.PreviousOverrides ?? [];
        if (previous?.Selection is { } priorSelection)
        {
            var overrides = new FitOverrideRevision(previous.AcceptedUtc,
                priorSelection.DefaultExcludedImages.Intersect(priorSelection.RetainedImages).Order(StringComparer.Ordinal).ToArray(),
                registered.Except(priorSelection.RetainedImages).Except(priorSelection.DefaultExcludedImages).Order(StringComparer.Ordinal).ToArray());
            history = [.. history, overrides];
        }
        Accept(source, coverage, selection, history);
    }

    public static OpenSfmStep1Limits CameraFitLimits(OpenSfmStep1Receipt receipt) =>
        receipt.CameraFitLimits ?? receipt.Limits ?? new(0.08, 0.10);

    public static bool CameraFitWithinLimits(double? horizontalMetres, double? upMetres, OpenSfmStep1Limits limits) =>
        CameraFitWarning(horizontalMetres, upMetres, limits) is null;

    public static string? CameraFitWarning(double? horizontalMetres, double? upMetres, OpenSfmStep1Limits limits)
    {
        if (horizontalMetres is not double h || !double.IsFinite(h) || h < 0 ||
            upMetres is not double up || !double.IsFinite(up))
            return "Fit unavailable";
        return (h > limits.HorizontalMetres, Math.Abs(up) > limits.UpMetres) switch
        {
            (true, true) => "Horizontal and vertical",
            (true, false) => "Horizontal",
            (false, true) => "Vertical",
            _ => null
        };
    }

    public static async Task<IReadOnlyList<OpenSfmCameraReviewRow>> ReadCameraReviewAsync(PhotogrammetryProject project,
        OpenSfmStep1Session review, CancellationToken token = default)
    {
        var latest = await OpenSfmStep1Session.LatestAsync(project, token).ConfigureAwait(false);
        if (latest is null || latest.Receipt.State == OpenSfmStep1State.Stale || latest.Receipt.PublicFixture ||
            latest.Receipt.CalibrationReviewSha256 is not string cameraSha || cameraSha != review.Receipt.CalibrationReviewSha256 ||
            latest.Receipt.ReportSha256 != review.Receipt.ReportSha256 ||
            project.RtkIntake is not { } intake)
            throw new InvalidDataException("Open a current Step 1 camera review.");
        RequireSelected(latest.DirectoryPath, review.DirectoryPath);
        await latest.VerifyReviewAsync(token).ConfigureAwait(false);
        string cameraPath = OwnedFile(Path.Combine(latest.DirectoryPath, "engine"), OpenSfmCalibrationReview.ArtifactName);
        byte[] bytes = await File.ReadAllBytesAsync(cameraPath, token).ConfigureAwait(false);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != cameraSha)
            throw new InvalidDataException("The camera residual evidence changed during review.");
        if (JsonSerializer.Deserialize<OpenSfmCalibrationReview.Review>(bytes, Json) is not { Images: { } images })
            throw new InvalidDataException("The camera residual evidence is missing.");
        var admitted = intake.Photos.Where(photo => photo.Included).OrderBy(photo => photo.ImageName, StringComparer.Ordinal).ToArray();
        var registered = images.ToDictionary(row => row.Image, StringComparer.Ordinal);
        var missing = admitted.Where(photo => !registered.ContainsKey(photo.ImageName)).Select(photo => photo.ImageName).ToArray();
        if (registered.Count != latest.Receipt.CameraCount ||
            (latest.Receipt.ExpectedCameraCount != 0 && admitted.Length != latest.Receipt.ExpectedCameraCount) ||
            registered.Count + missing.Length != admitted.Length || !SameNames(missing, latest.Receipt.UnregisteredImages ?? []))
            throw new InvalidDataException("The per-camera review differs from the admitted and registered camera rosters.");
        var source = await SourceAsync(latest.DirectoryPath, OpenSfmStep1Session.ReceiptName,
            "engine/" + SparseReceiptName, token).ConfigureAwait(false);
        var accepted = source is null ? null : ReadAcceptance(source, GetPartialCoverage(latest.Receipt), registered.Count,
            admitted.Select(photo => photo.ImageName).ToHashSet(StringComparer.Ordinal));
        var selection = accepted?.Selection?.RetainedImages.ToHashSet(StringComparer.Ordinal);
        var limits = CameraFitLimits(latest.Receipt);
        return admitted.Select(photo =>
        {
            if (!registered.TryGetValue(photo.ImageName, out var camera))
                return new OpenSfmCameraReviewRow(photo.ImageName, false, null, null, null, null);
            bool recommended = CameraFitWithinLimits(camera.HorizontalMetres, camera.UpMetres, limits);
            return new OpenSfmCameraReviewRow(photo.ImageName, true, camera.HorizontalMetres, camera.UpMetres,
                double.Hypot(camera.PriorSigmaEnuMetres.X, camera.PriorSigmaEnuMetres.Y), camera.PriorSigmaEnuMetres.Z,
                recommended, selection?.Contains(photo.ImageName) ?? (accepted is not null || recommended));
        }).ToArray();
    }

    public static async Task AcceptStep2Async(PhotogrammetryProject project, string expectedDirectoryPath,
        CancellationToken token = default)
    {
        var current = await CurrentAsync(project, token).ConfigureAwait(false);
        if (!current.Status.CanAcceptStep2 || current.Dense is not { } source)
            throw new InvalidOperationException("A current Step 2 review is required before accepting its inputs for rasters.");
        RequireSelected(source.DirectoryPath, expectedDirectoryPath);
        await current.Status.Step2!.VerifyReviewAsync(token).ConfigureAwait(false);
        await RequireCurrentAsync(project, source, 3, token, requireAccepted: false).ConfigureAwait(false);
        Accept(source);
    }

    public static Task<OpenSfmSurfaceRun> RunStep2Async(PhotogrammetryProject project, OpenSfmInitialRuntime runtime,
        OpenSfmDenseSettings settings, IProgress<string>? progress = null, CancellationToken token = default,
        string? expectedDirectoryPath = null, IProgress<PhotogrammetrySurfaceProgress>? surfaceProgress = null,
        Action<PhotogrammetryProcessingEvidence>? processingEvidence = null) =>
        RunAsync(project, runtime, 2, settings.Resources, expectedDirectoryPath, progress, token, surfaceProgress, processingEvidence,
            async (saved, engine, input, output, telemetry, lineage) =>
        {
            if (saved.OutputReference is { } reference)
            {
                if (settings.OutputHorizontalCrs is not null || settings.OutputReference is { } selected && selected != reference)
                    throw new InvalidOperationException("The current project has a locked delivery reference. Use its saved grid, units and height model.");
                settings = settings with { OutputReference = reference };
            }
            var sparse = lineage.Sparse!;
            var review = lineage.Status.Step1!.Receipt;
            var checkpointLineage = new OpenSfmDenseWorker.DepthCheckpointLineage(saved.Id, review.ProjectSha256!,
                Path.GetFileName(sparse.DirectoryPath), sparse.ReviewSha256, sparse.SelectionSha256);
            var previous = lineage.Status.Step2;
            var result = await OpenSfmDenseWorker.RunAsync(engine, input, output, settings, progress, token, telemetry,
                checkpointLineage, previous, lineage.VerifiedPhotos, lineage.SparseAcceptance?.Selection?.RetainedImages).ConfigureAwait(false);
            string unit = HorizontalUnit(result.HorizontalMetresPerUnit);
            string summary = FormattableString.Invariant($"{result.PointCount:N0} dense points · {result.HorizontalCrs} ({unit}) · {result.HeightReference}");
            if (!result.MergeCloudTiles)
                summary += FormattableString.Invariant($" · {result.Products.Keys.Count(path => path.EndsWith(".las", StringComparison.OrdinalIgnoreCase)):N0} LAS tiles");
            if (result.ResumedDepthRevision is string revision)
                summary += $" · Reused verified cleaned depths from {revision}";
            if (result.MeanPointsPerBoundingSquareMetre is double density && result.OccupiedFractionOfBoundingGrid is double occupancy)
            {
                double perGridArea = density * result.HorizontalMetresPerUnit * result.HorizontalMetresPerUnit;
                summary += FormattableString.Invariant($" · {perGridArea:0.##} points/{unit}² of bounding area · {occupancy:P1} bounding-grid occupancy");
            }
            double? area = result.MeanPointsPerBoundingSquareMetre is > 0
                ? result.PointCount / result.MeanPointsPerBoundingSquareMetre : null;
            return new Result(result.RunDirectory, result.ReceiptPath, result.Products, summary,
                area, "Dense point-cloud bounds", result.ResumedDepthRevision is not null);
        });

    public static Task<OpenSfmSurfaceRun> RunStep3Async(PhotogrammetryProject project, OpenSfmInitialRuntime runtime,
        OpenSfmProductSettings settings, IProgress<string>? progress = null, CancellationToken token = default,
        string? expectedDirectoryPath = null, IProgress<PhotogrammetrySurfaceProgress>? surfaceProgress = null,
        Action<PhotogrammetryProcessingEvidence>? processingEvidence = null) =>
        RunAsync(project, runtime, 3, settings.Resources, expectedDirectoryPath, progress, token, surfaceProgress, processingEvidence,
            async (saved, engine, input, output, telemetry, lineage) =>
        {
            settings.Validate();
            var gsd = settings.GsdMultiplier.HasValue
                ? await ReadGsdEvidenceAsync(saved, lineage, token).ConfigureAwait(false) : null;
            var result = await OpenSfmProductWorker.RunAsync(engine, input, output, settings, progress, token, telemetry, gsd)
                .ConfigureAwait(false);
            string unit = HorizontalUnit(result.HorizontalMetresPerUnit);
            double spacing = result.PixelSizeMetres / result.HorizontalMetresPerUnit;
            string rasterShape = result.RasterTileCount > 0
                ? FormattableString.Invariant($"{result.RasterTileCount:N0} DSM and orthomosaic tile pairs")
                : FormattableString.Invariant($"{result.Width:N0} × {result.Height:N0} pixels");
            string summary = FormattableString.Invariant($"{rasterShape} · {spacing:0.####} {unit}/px · {result.HorizontalCrs} · {result.HeightReference} · {result.ValidDsmCells:N0} valid DSM cells · {result.ValidOrthomosaicCells:N0} valid ortho pixels");
            if (result.RasterTileCount > 0)
                summary += " · Counts include tile overlap";
            if (result.RequestedPixelSizeMetres is double requested)
            {
                double target = requested / result.HorizontalMetresPerUnit;
                string targetMode = settings.GsdMultiplier is double multiplier
                    ? FormattableString.Invariant($"{multiplier:G}× GSD target") : "Custom target";
                summary += FormattableString.Invariant($" · {targetMode} {target:0.####} {unit}/px");
                if (result.NativeResolutionLimited)
                    summary += " · Limited to native raster detail";
            }
            double? area = result.RasterTileCount > 0 ? null : result.ValidOrthomosaicCells * result.PixelSizeMetres * result.PixelSizeMetres;
            return new Result(result.RunDirectory, result.ReceiptPath, result.Products, summary, area, "Valid orthomosaic cells");
        });

    private static async Task<OpenSfmRasterGsdEvidence?> ReadGsdEvidenceAsync(PhotogrammetryProject project,
        Current lineage, CancellationToken token)
    {
        if (lineage.Sparse is not { } source || lineage.Status.Step1 is not { } step1 ||
            step1.Receipt.EngineReceiptSha256 is not string receiptHash)
            return null;
        if (source.EngineSha256 != receiptHash)
            throw new InvalidDataException("The Step 1 engine receipt changed after review.");
        string workerPath = OwnedFile(source.DirectoryPath, "engine/" + SparseReceiptName);
        await using var seal = File.OpenRead(workerPath);
        if (seal.Length is <= 0 or > MaximumReceiptBytes ||
            Convert.ToHexStringLower(await SHA256.HashDataAsync(seal, token).ConfigureAwait(false)) != receiptHash)
            throw new InvalidDataException("The Step 1 engine receipt changed after review.");
        seal.Position = 0;
        var worker = await JsonSerializer.DeserializeAsync<SparseReceipt>(seal, Json, token).ConfigureAwait(false);
        if (worker is not { State: "review", Mode: "rtk", Artifacts: not null } || worker.ProjectId != project.Id ||
            worker.CoordinateCrs != project.RtkIntake?.Criteria.CoordinateCrs)
            throw new InvalidDataException("The Step 1 engine receipt does not identify the current RTK project.");
        if (!worker.Artifacts.TryGetValue(SparseStatsName, out string? statisticsHash))
            return null;
        string statsPath = OwnedFile(source.DirectoryPath, "engine/" + SparseStatsName);
        await using var input = File.OpenRead(statsPath);
        if (input.Length is <= 0 or > MaximumReceiptBytes ||
            Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token).ConfigureAwait(false)) != statisticsHash)
            throw new InvalidDataException("The Step 1 statistics changed after review or exceed the supported size.");
        input.Position = 0;
        using var statistics = await JsonDocument.ParseAsync(input, new JsonDocumentOptions { AllowDuplicateProperties = false }, token)
            .ConfigureAwait(false);
        if (statistics.RootElement.ValueKind != JsonValueKind.Object ||
            !statistics.RootElement.TryGetProperty("reconstruction_statistics", out var reconstruction) ||
            reconstruction.ValueKind != JsonValueKind.Object || !reconstruction.TryGetProperty("gsd", out var value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double gsd) || !double.IsFinite(gsd) || gsd <= 0)
            return null;
        return new(gsd, Path.GetFileName(source.DirectoryPath), statisticsHash, receiptHash);
    }

    private static string HorizontalUnit(double metresPerUnit) => metresPerUnit switch
    {
        1 => "m",
        0.3048 => "ft",
        _ when Math.Abs(metresPerUnit - 1200d / 3937d) <= 1e-12 => "ftUS",
        _ => throw new InvalidDataException("The surface output does not declare a supported horizontal unit.")
    };

    private static async Task<OpenSfmSurfaceRun> RunAsync(PhotogrammetryProject project, OpenSfmInitialRuntime runtime, int stage,
        OpenSfmResourceLimits? resources, string? expectedDirectoryPath, IProgress<string>? progress, CancellationToken token,
        IProgress<PhotogrammetrySurfaceProgress>? surfaceProgress,
        Action<PhotogrammetryProcessingEvidence>? processingEvidence,
        Func<PhotogrammetryProject, OpenSfmInitialRuntime, string, string, PhotogrammetrySurfaceTelemetry?, Current, Task<Result>> work)
    {
        ArgumentNullException.ThrowIfNull(project);
        var telemetry = surfaceProgress is null ? null : new PhotogrammetrySurfaceTelemetry(stage, surfaceProgress);
        telemetry?.Begin(0, stage == 2 ? "Verifying the accepted Step 1 revision" : "Verifying the accepted Step 2 revision");
        string projectPath = Path.GetFullPath(project.Path);
        string projectSha = await HashAsync(projectPath, token).ConfigureAwait(false);
        var persisted = await PhotogrammetryProject.OpenAsync(projectPath, token).ConfigureAwait(false);
        if (persisted.Id != project.Id || persisted.RtkIntake is null || await HashAsync(projectPath, token).ConfigureAwait(false) != projectSha)
            throw new InvalidDataException("Reopen the current committed RTK project before surface processing.");
        string managed = ManagedDirectory(persisted);
        Directory.CreateDirectory(managed);
        await using var projectLock = AcquireProjectLock(managed);
        var current = await CurrentAsync(persisted, token).ConfigureAwait(false);
        var source = stage == 2 ? current.Sparse : current.Dense;
        if (source is null || (stage == 2 ? !current.Status.CanRunStep2 : !current.Status.CanRunStep3))
            throw new InvalidOperationException(current.Status.BlockReason ?? "The current upstream review must be accepted first.");
        if (expectedDirectoryPath is not null)
            RequireSelected(source.DirectoryPath, expectedDirectoryPath);

        string parent = StageDirectory(persisted, stage);
        string root = Path.Combine(parent, $"step{stage}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await using var runLock = new FileStream(Path.Combine(root, RunLockName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        string receiptPath = Path.Combine(root, ReceiptName);
        var receipt = new OpenSfmSurfaceReceipt(1, stage, persisted.Id, projectSha, Path.GetFileName(source.DirectoryPath),
            source.ReviewSha256, source.EngineSha256, DateTimeOffset.UtcNow, null, OpenSfmSurfaceState.Running, null, null,
            Coverage: stage == 2 ? current.SparseAcceptance?.Coverage : current.Status.Step2!.Receipt.Coverage,
            UpstreamSelectionSha256: source.SelectionSha256);
        WriteJson(receiptPath, receipt);
        var leases = new List<FileStream>();
        try
        {
            string engineInput = Path.Combine(source.DirectoryPath, "engine");
            if (stage == 2)
            {
                progress?.Report("Verifying accepted sparse geometry and original photographs.");
                var photos = await ValidateSparseAsync(persisted, current.Status.Step1!, source, token, leases).ConfigureAwait(false);
                current = current with { VerifiedPhotos = photos };
            }
            else
            {
                progress?.Report("Verifying the accepted dense review and its output identities.");
                await current.Status.Step2!.VerifyReviewAsync(token).ConfigureAwait(false);
            }
            string engineOutput = Path.Combine(root, "engine");
            var worker = RuntimeForRevision(runtime, current.Status.Step1!.Receipt.CanonicalOrderingTrial);
            var result = await work(persisted, worker, engineInput, engineOutput, telemetry, current).ConfigureAwait(false);
            telemetry?.Begin(stage == 2 ? 12 : 6, "Verifying the output and saving the review");
            token.ThrowIfCancellationRequested();
            if (await HashAsync(projectPath, token).ConfigureAwait(false) != projectSha)
                throw new InvalidDataException("The project changed while the surface products were processing.");
            await RequireCurrentAsync(persisted, source, stage, token, requireAccepted: true).ConfigureAwait(false);
            var artifacts = await CaptureArtifactsAsync(root, engineOutput, result, token).ConfigureAwait(false);
            receipt = receipt with { State = OpenSfmSurfaceState.Review, FinishedUtc = DateTimeOffset.UtcNow,
                Summary = result.Summary, Artifacts = artifacts,
                EngineReceiptRelativePath = Path.GetRelativePath(root, result.ReceiptPath).Replace('\\', '/') };
            try
            {
                artifacts.Add(OpenSfmProcessingPdf.FileName, await OpenSfmProcessingPdf.CreateAsync(worker, result.ReceiptPath,
                    root, stage, receipt.StartedUtc, receipt.FinishedUtc.Value, resources, token).ConfigureAwait(false));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or ArgumentException or
                                          TimeoutException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                receipt = receipt with { Issue = $"Studio processing PDF unavailable. {error.Message}" };
            }
            string report = Path.Combine(root, ReportName);
            await File.WriteAllTextAsync(report, BuildReport(receipt), token).ConfigureAwait(false);
            receipt = receipt with { ReportSha256 = await HashAsync(report, token).ConfigureAwait(false) };
            WriteJson(receiptPath, receipt);
            telemetry?.Complete();
            NotifyProcessing(PhotogrammetryProcessingOutcome.Completed, result);
            return new(root, receipt);
        }
        catch (Exception error)
        {
            bool cancelled = error is OperationCanceledException && token.IsCancellationRequested;
            receipt = receipt with
            {
                State = cancelled ? OpenSfmSurfaceState.Cancelled : OpenSfmSurfaceState.Failed,
                FinishedUtc = DateTimeOffset.UtcNow, Issue = error.Message, ReportSha256 = null
            };
            WriteJson(receiptPath, receipt);
            NotifyProcessing(cancelled ? PhotogrammetryProcessingOutcome.Cancelled : PhotogrammetryProcessingOutcome.Failed);
            throw;
        }
        finally
        {
            foreach (var lease in leases)
                await lease.DisposeAsync().ConfigureAwait(false);
        }

        void NotifyProcessing(PhotogrammetryProcessingOutcome outcome, Result? result = null)
        {
            if (processingEvidence is not null)
                PhotogrammetryProcessingEvidence.Notify(processingEvidence, persisted.Id, root, stage, outcome,
                    receipt.StartedUtc, receipt.FinishedUtc, receipt.Coverage?.RetainedCameras ?? current.Status.Step1?.Receipt.CameraCount,
                    resources?.MaximumCpuThreads, result?.AreaSquareMeters, result?.AreaBasis, result?.ReusedDepth ?? false);
        }
    }

    private static async Task<Current> CurrentAsync(PhotogrammetryProject project, CancellationToken token, bool readRasters = true)
    {
        ArgumentNullException.ThrowIfNull(project);
        var step1 = await OpenSfmStep1Session.LatestAsync(project, token).ConfigureAwait(false);
        string projectSha = await HashAsync(project.Path, token).ConfigureAwait(false);
        int expectedCount = project.RtkIntake?.Photos.Count(photo => photo.Included) ?? 0;
        var sparse = step1 is { } resolved && EligibleStep1(resolved.Receipt, expectedCount) &&
            resolved.Receipt.ProjectSha256 == projectSha
                ? await SourceAsync(resolved.DirectoryPath, OpenSfmStep1Session.ReceiptName, "engine/" + SparseReceiptName, token).ConfigureAwait(false)
                : null;
        var coverage = step1 is null ? null : GetPartialCoverage(step1.Receipt);
        var sparseAcceptance = sparse is null ? null : ReadAcceptance(sparse, coverage, step1!.Receipt.CameraCount,
            project.RtkIntake!.Photos.Where(photo => photo.Included).Select(photo => photo.ImageName).ToHashSet(StringComparer.Ordinal));
        bool sparseAccepted = sparseAcceptance is not null;
        if (sparse is not null && sparseAcceptance?.Coverage?.ExcludedRegisteredImages is { Length: > 0 } excluded)
            sparse = sparse with { SelectionSha256 = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(excluded))) };
        var step2 = await LatestRunAsync(project, 2, projectSha, sparseAccepted ? sparse : null, token).ConfigureAwait(false);
        var dense = step2 is { Receipt.State: OpenSfmSurfaceState.Review, Receipt.Artifacts: { } artifacts,
                Receipt.EngineReceiptRelativePath: string denseProof } && artifacts.ContainsKey(denseProof)
                ? await SourceAsync(step2.DirectoryPath, ReceiptName, denseProof, token).ConfigureAwait(false) : null;
        bool denseAccepted = dense is not null && ReadAcceptance(dense) is not null;
        var step3 = readRasters
            ? await LatestRunAsync(project, 3, projectSha, denseAccepted ? dense : null, token).ConfigureAwait(false)
            : null;
        string? reason = sparse is null ? "Step 2 requires an eligible current Step 1 review. Check camera registration and any supplied checkpoints."
            : !sparseAccepted ? coverage is not null ? "Review the missing cameras and accept the partial Step 1 revision." :
                "Accept the current Step 1 revision for dense review."
            : dense is null ? "Complete a current Step 2 review before creating rasters."
            : !denseAccepted ? "Accept the current Step 2 revision for raster review." : null;
        return new(new(step1, step2, step3, sparse is not null && !sparseAccepted, sparseAccepted,
            dense is not null && !denseAccepted, denseAccepted, reason), sparse, dense, SparseAcceptance: sparseAcceptance);
    }

    internal static bool EligibleStep1(OpenSfmStep1Receipt receipt, int expectedCount) =>
        !receipt.PublicFixture && receipt.ReportSha256 is not null && receipt.CalibrationReviewSha256 is not null &&
        (receipt.ExpectedCameraCount == expectedCount && PartialRegistrationIsEligible(receipt) ||
         receipt.State is OpenSfmStep1State.AwaitingCheckpoints or OpenSfmStep1State.CheckpointsPassed or OpenSfmStep1State.CheckpointsFailed &&
         expectedCount >= 3 && receipt.CameraCount == expectedCount && (receipt.ExpectedCameraCount == 0 || receipt.ExpectedCameraCount == expectedCount) &&
         receipt.UnregisteredImages is null or { Length: 0 });

    public static bool PartialRegistrationIsEligible(OpenSfmStep1Receipt receipt)
    {
        if (receipt.PublicFixture || receipt is not { State: OpenSfmStep1State.IncompleteRegistration, CameraCount: >= 3,
            UnregisteredImages: { Length: > 0 } missing, EngineReceiptSha256: not null, ReportSha256: not null,
            CalibrationReviewSha256: not null } || receipt.ExpectedCameraCount <= receipt.CameraCount ||
            receipt.ExpectedCameraCount - receipt.CameraCount != missing.Length ||
            missing.Any(string.IsNullOrWhiteSpace) || missing.Distinct(StringComparer.OrdinalIgnoreCase).Count() != missing.Length)
            return false;
        bool hasCheckpoints = receipt.WithheldInputsSupplied || receipt.CheckpointCount != 0 || receipt.CheckpointSha256 is not null ||
            receipt.CheckpointOutputSha256 is not null || receipt.CheckpointConversion is not null || receipt.CheckpointResults is { Length: > 0 };
        return !hasCheckpoints || receipt is { CheckpointCount: > 0, CheckpointSha256: not null, CheckpointOutputSha256: not null,
            Limits: { } thresholds, CheckpointResults: { } rows } &&
            double.IsFinite(thresholds.HorizontalMetres) && thresholds.HorizontalMetres > 0 &&
            double.IsFinite(thresholds.UpMetres) && thresholds.UpMetres > 0 && rows.Length == receipt.CheckpointCount &&
            rows.All(row => row is not null && !string.IsNullOrWhiteSpace(row.Id) && OpenSfmStep1Session.Within(row, thresholds)) &&
            rows.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() == rows.Length;
    }

    private static OpenSfmSurfaceCoverage? GetPartialCoverage(OpenSfmStep1Receipt receipt) =>
        receipt is { State: OpenSfmStep1State.IncompleteRegistration, UnregisteredImages: { Length: > 0 } names }
            ? new(receipt.CameraCount, receipt.ExpectedCameraCount, names) : null;

    private static bool SameNames(string[] left, string[] right) =>
        left.Length == right.Length && left.Order(StringComparer.Ordinal).SequenceEqual(right.Order(StringComparer.Ordinal));

    private static async Task<OpenSfmSurfaceRun?> LatestRunAsync(PhotogrammetryProject project, int stage,
        string projectSha, Source? source, CancellationToken token)
    {
        string parent = StageDirectory(project, stage);
        if (!Directory.Exists(parent))
            return null;
        foreach (string directory in Directory.EnumerateDirectories(parent, $"step{stage}-*").OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            string path = Path.Combine(directory, ReceiptName);
            if (!File.Exists(path))
                continue;
            var receipt = ReadJson<OpenSfmSurfaceReceipt>(path);
            if (receipt.ProjectId != project.Id || receipt.Stage != stage || receipt.SchemaVersion != 1)
                continue;
            if (source is null || receipt.ProjectSha256 != projectSha || receipt.UpstreamRevision != Path.GetFileName(source.DirectoryPath) ||
                receipt.UpstreamReviewSha256 != source.ReviewSha256 || receipt.UpstreamEngineSha256 != source.EngineSha256 ||
                receipt.UpstreamSelectionSha256 != source.SelectionSha256)
                receipt = receipt with { State = OpenSfmSurfaceState.Stale, Issue = "The project or accepted upstream revision changed." };
            else if (receipt.State == OpenSfmSurfaceState.Running && !HasActiveRun(directory))
                receipt = receipt with { State = OpenSfmSurfaceState.Interrupted, Issue = "Processing stopped before a complete review was written." };
            return new(directory, receipt) { HasDenseCheckpointCandidate = HasDenseCheckpointManifest(directory, receipt) };
        }
        return null;
    }

    private static bool HasDenseCheckpointManifest(string directory, OpenSfmSurfaceReceipt receipt)
    {
        if (receipt is not { Stage: 2, State: OpenSfmSurfaceState.Failed or OpenSfmSurfaceState.Cancelled or
                OpenSfmSurfaceState.Interrupted })
            return false;
        try
        {
            return (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0 &&
                File.Exists(OwnedFile(directory, "engine/" + OpenSfmDenseWorker.DepthProofPath));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool HasActiveRun(string directory)
    {
        string path = Path.Combine(directory, RunLockName);
        try { using var file = File.OpenRead(path); return false; }
        catch (FileNotFoundException) { return false; }
        catch (IOException) { return true; }
    }

    private static async Task<IReadOnlyDictionary<string, OpenSfmDenseWorker.SourcePhoto>> ValidateSparseAsync(
        PhotogrammetryProject project, OpenSfmStep1Session session, Source source,
        CancellationToken token, List<FileStream>? leases = null)
    {
        await session.VerifyReviewAsync(token).ConfigureAwait(false);
        string engine = Path.Combine(session.DirectoryPath, "engine");
        string workerPath = Path.Combine(engine, SparseReceiptName);
        await VerifyAndLeaseAsync(workerPath, source.EngineSha256, leases, token).ConfigureAwait(false);
        if (session.Receipt.EngineReceiptSha256 is string expected && source.EngineSha256 != expected)
            throw new InvalidDataException("The Step 1 engine receipt changed after review.");
        var worker = ReadJson<SparseReceipt>(workerPath);
        if (worker.State != "review" || worker.Mode != "rtk" || worker.ProjectId != project.Id || worker.Inputs is null || worker.Artifacts is null ||
            worker.CoordinateCrs != project.RtkIntake?.Criteria.CoordinateCrs)
            throw new InvalidDataException("The sparse engine receipt does not match the RTK project and its reference.");
        foreach (string name in new[] { "image_list.txt", "config.yaml", "exif_overrides.json" })
            if (!worker.Inputs.ContainsKey(name))
                throw new InvalidDataException($"The sparse engine receipt omits input {name}.");
        foreach (string name in new[] { "camera_models.json", "reference_lla.json", "tracks.csv", "reconstruction.json", "stats/report.pdf", OpenSfmCalibrationReview.ArtifactName })
            if (!worker.Artifacts.ContainsKey(name))
                throw new InvalidDataException($"The sparse engine receipt omits artifact {name}.");
        if (worker.Artifacts[OpenSfmCalibrationReview.ArtifactName] != session.Receipt.CalibrationReviewSha256)
            throw new InvalidDataException("The engine and Step 1 review disagree on camera calibration evidence.");
        if (GetPartialCoverage(session.Receipt) is { } coverage &&
            (worker.Result is not { } result || result.CameraCount != coverage.RegisteredCameras ||
             result.UnregisteredImages is not { } missing || !SameNames(missing, coverage.UnregisteredImages)))
            throw new InvalidDataException("The engine and Step 1 review disagree on the missing camera roster.");
        foreach (var (relative, hash) in worker.Inputs.Concat(worker.Artifacts))
            await VerifyAndLeaseAsync(OwnedFile(engine, relative), hash, leases, token).ConfigureAwait(false);
        if (session.Receipt.CheckpointOutputSha256 is string checkpointHash)
        {
            string path = Path.Combine(session.DirectoryPath, "checkpoint-results.json");
            if (await HashAsync(path, token).ConfigureAwait(false) != checkpointHash ||
                ReadJson<CheckpointBinding>(path).ReconstructionSha256 != worker.Artifacts["reconstruction.json"])
                throw new InvalidDataException("The accepted Step 1 checkpoint review no longer matches its reconstruction.");
        }
        var audit = await project.AuditRtkSourcesAsync(token).ConfigureAwait(false);
        var paths = await File.ReadAllLinesAsync(Path.Combine(engine, "image_list.txt"), token).ConfigureAwait(false);
        if (worker.Files is not { } inputs || inputs.Length != audit.Count ||
            inputs.Any(photo => photo is null || string.IsNullOrWhiteSpace(photo.Name) || string.IsNullOrWhiteSpace(photo.Path) ||
                !Path.IsPathFullyQualified(photo.Path) || Path.GetFileName(photo.Path) != photo.Name ||
                photo.Sha256 is not { Length: 64 } || !photo.Sha256.All(Uri.IsHexDigit)) ||
            !paths.SequenceEqual(inputs.Select(photo => photo.Path), StringComparer.OrdinalIgnoreCase) ||
            inputs.Select(photo => photo.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != inputs.Length ||
            audit.Any(row => row.Issue is not null || row.VerifiedPath is null || row.Photo.Sha256 is null))
            throw new InvalidDataException("The original photos no longer match the accepted Step 1 roster.");

        var verified = audit.ToDictionary(row => row.Photo.ImageName,
            row => new OpenSfmDenseWorker.SourcePhoto(row.Photo.ImageName, row.VerifiedPath!, row.Photo.Sha256!), StringComparer.Ordinal);
        var matches = OpenSfmDenseWorker.BindVerifiedPhotoPaths(inputs, verified);
        if (leases is not null)
            foreach (var photo in matches)
                await VerifyAndLeaseAsync(photo.Path, photo.Sha256, leases, token).ConfigureAwait(false);
        return verified;
    }

    private static async Task VerifyAndLeaseAsync(string path, string expected, List<FileStream>? leases, CancellationToken token)
    {
        if (leases is null)
        {
            if (await HashAsync(path, token).ConfigureAwait(false) != expected)
                throw new InvalidDataException($"A frozen sparse input changed. {Path.GetFileName(path)}");
            return;
        }
        var stream = File.OpenRead(path);
        leases.Add(stream);
        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)) != expected)
            throw new InvalidDataException($"A frozen sparse input changed. {Path.GetFileName(path)}");
    }

    private static async Task<Dictionary<string, string>> CaptureArtifactsAsync(string root, string engine, Result result, CancellationToken token)
    {
        RequireSelected(result.RunDirectory, engine);
        string workerRelative = Path.GetRelativePath(root, result.ReceiptPath).Replace('\\', '/');
        if (result.Products.Count == 0 || !workerRelative.StartsWith("engine/", StringComparison.Ordinal))
            throw new InvalidDataException("The worker returned no published artifacts or processing receipt.");
        var artifacts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [workerRelative] = await HashAsync(OwnedFile(root, workerRelative), token).ConfigureAwait(false)
        };
        foreach (var (name, expected) in result.Products)
        {
            string path = OwnedFile(engine, name);
            var hash = await HashAsync(path, token).ConfigureAwait(false);
            if (hash != expected || !artifacts.TryAdd(Path.GetRelativePath(root, path).Replace('\\', '/'), hash))
                throw new InvalidDataException($"The worker output differs from the product receipt. {name}");
        }
        return artifacts;
    }

    private static async Task<Source?> SourceAsync(string path, string receipt, string engineReceipt, CancellationToken token)
    {
        string review = OwnedFile(path, receipt);
        string engine = OwnedFile(path, engineReceipt);
        if (!File.Exists(review) || !File.Exists(engine))
            return null;
        return new(path, await HashAsync(review, token).ConfigureAwait(false), await HashAsync(engine, token).ConfigureAwait(false));
    }

    private static Acceptance? ReadAcceptance(Source source, OpenSfmSurfaceCoverage? coverage = null, int registeredCameras = 0,
        IReadOnlySet<string>? admittedNames = null)
    {
        string path = OwnedFile(source.DirectoryPath, AcceptanceName);
        if (!File.Exists(path))
            return null;
        var acceptance = ReadJson<Acceptance>(path);
        if (!acceptance.EvaluationOnly || acceptance.ReviewSha256 != source.ReviewSha256 || acceptance.EngineSha256 != source.EngineSha256)
            return null;
        if (coverage is not null && (acceptance.Coverage is not { UnregisteredImages: { } names } recorded ||
            recorded.RegisteredCameras != coverage.RegisteredCameras || recorded.AdmittedCameras != coverage.AdmittedCameras ||
            !SameNames(names, coverage.UnregisteredImages)))
            return null;
        if (admittedNames is null || acceptance.Selection is null)
            return acceptance.Coverage?.ExcludedRegisteredImages is { Length: > 0 } ? null : acceptance;

        var selection = acceptance.Selection;
        var expected = admittedNames.Except(coverage?.UnregisteredImages ?? []).ToHashSet(StringComparer.Ordinal);
        var used = selection.RetainedImages?.ToHashSet(StringComparer.Ordinal);
        string[] excluded = acceptance.Coverage?.ExcludedRegisteredImages ?? [];
        if (used is null || used.Count < 3 || used.Count != selection.RetainedImages!.Length ||
            registeredCameras != expected.Count || !used.IsSubsetOf(expected) ||
            !used.SetEquals(expected.Except(excluded)) ||
            !excluded.SequenceEqual(excluded.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), StringComparer.Ordinal) ||
            excluded.Any(name => !expected.Contains(name)) ||
            selection.DefaultExcludedImages is not { } defaults ||
            defaults.Any(name => !expected.Contains(name)) || defaults.Distinct(StringComparer.Ordinal).Count() != defaults.Length ||
            acceptance.Coverage is { } selectedCoverage &&
                (selectedCoverage.RegisteredCameras != registeredCameras || selectedCoverage.AdmittedCameras != admittedNames.Count ||
                 selectedCoverage.UnregisteredImages is not { } missing || !SameNames(missing, coverage?.UnregisteredImages ?? [])) ||
            selection.Limits is not { } limits || !double.IsFinite(limits.HorizontalMetres) || limits.HorizontalMetres <= 0 ||
            !double.IsFinite(limits.UpMetres) || limits.UpMetres <= 0)
            return null;
        return acceptance;
    }

    private static void Accept(Source source, OpenSfmSurfaceCoverage? coverage = null, FitSelection? selection = null,
        FitOverrideRevision[]? history = null) =>
        WriteJson(OwnedFile(source.DirectoryPath, AcceptanceName),
            new Acceptance(source.ReviewSha256, source.EngineSha256, DateTimeOffset.UtcNow, true, coverage, selection, history));

    private static async Task RequireCurrentAsync(PhotogrammetryProject project, Source expected, int stage,
        CancellationToken token, bool requireAccepted)
    {
        var state = await CurrentAsync(project, token).ConfigureAwait(false);
        var current = stage == 2 ? state.Sparse : state.Dense;
        bool accepted = stage == 2 ? state.Status.Step1Accepted : state.Status.Step2Accepted;
        if (current != expected || requireAccepted && !accepted)
            throw new InvalidDataException("The displayed upstream review is no longer current. Reopen the project to review the new revision.");
    }

    private static void RequireSelected(string current, string expected)
    {
        if (!string.Equals(Path.GetFullPath(current), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The selected review has changed. Reopen the current revision.");
    }

    private static OpenSfmInitialRuntime RuntimeForRevision(OpenSfmInitialRuntime runtime, bool canonicalTrial)
    {
        if ((runtime.CanonicalTrialPackageDirectory is not null) == canonicalTrial)
            return runtime;
        string build = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(runtime.PythonExecutable)))!;
        return OpenSfmInitialRuntime.FromBuildDirectory(build, canonicalTrial);
    }

    private static FileStream AcquireProjectLock(string managed)
    {
        try { return new(Path.Combine(managed, "surface-processing.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException("The surface processing workspace is already in use or cannot be opened.", ex); }
    }

    private static string ManagedDirectory(PhotogrammetryProject project) =>
        Path.Combine(Path.GetDirectoryName(project.Path)!, project.Name);

    private static string StageDirectory(PhotogrammetryProject project, int stage) =>
        Path.Combine(ManagedDirectory(project), stage == 2 ? "02_Dense" : "03_DSM_Ortho");

    internal static string OwnedFile(string directory, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':') ||
            relative.Split('/', '\\').Any(segment => segment is ".." or "." or ""))
            throw new InvalidDataException("A surface artifact path must stay inside its revision workspace.");
        string path = Path.GetFullPath(relative, directory);
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A surface artifact resolves outside its revision workspace.");
        for (string? current = path; current is not null && !current.Equals(directory, StringComparison.OrdinalIgnoreCase);
             current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Surface artifact references cannot use filesystem links.");
        return path;
    }

    private static T ReadJson<T>(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is 0 or > MaximumReceiptBytes)
            throw new InvalidDataException("A processing receipt is empty or exceeds its supported size.");
        return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new InvalidDataException("A processing receipt is missing.");
    }

    internal static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
    }

    private static void WriteJson(string path, object value)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(value, Json));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    // Earlier reports linked directly to engine surfaces. Keep their sealed bytes and receipt hashes intact.
    // Rebuild a separate, non-authoritative display from the verified evidence only for those revisions.
    internal static async Task<string> ReviewForDisplayAsync(OpenSfmSurfaceRun run, string verifiedReport, CancellationToken token)
    {
        string original = await File.ReadAllTextAsync(verifiedReport, token).ConfigureAwait(false);
        if (!original.Contains("<li><a href=", StringComparison.OrdinalIgnoreCase))
            return verifiedReport;

        byte[] preview = Encoding.UTF8.GetBytes(BuildReport(run.Receipt));
        string sha = Convert.ToHexStringLower(SHA256.HashData(preview));
        string output = OwnedFile(run.DirectoryPath, $"review-only-{sha}.html");
        if (!File.Exists(output))
        {
            string staging = Path.Combine(run.DirectoryPath, $".review-{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllBytesAsync(staging, preview, token).ConfigureAwait(false);
                try { File.Move(staging, output); }
                catch (IOException) when (File.Exists(output)) { /* Another reader produced this preview. Verify below. */ }
            }
            finally { File.Delete(staging); }
        }
        if (await HashAsync(output, token).ConfigureAwait(false) != sha)
            throw new InvalidDataException("The review-only surface preview changed. Keep the original report and verify the revision.");
        return output;
    }

    private static string BuildReport(OpenSfmSurfaceReceipt receipt)
    {
        string title = receipt.Stage == 2 ? "Step 2 dense point cloud" : "Step 3 surface model and orthomosaic";
        var text = new StringBuilder("<!doctype html><html lang='en'><meta charset='utf-8'>")
            .Append("<style>body{font:16px system-ui,sans-serif;max-width:58rem;margin:2rem auto;padding:0 1rem}li{margin:.4rem 0}</style>")
            .Append($"<title>WYLAS {title}</title><h1>{title}</h1><p>Evaluation only · Independent survey qualification pending.</p>")
            .Append($"<p>{WebUtility.HtmlEncode(receipt.Summary)}</p><p>Accepted upstream revision · {WebUtility.HtmlEncode(receipt.UpstreamRevision)}</p>");
        if (receipt.Coverage is { } coverage)
        {
            text.Append($"<h2>Accepted photo coverage</h2><p>{coverage.RegisteredCameras:N0} of {coverage.AdmittedCameras:N0} admitted photos registered. {coverage.RetainedCameras:N0} registered photos entered surface processing.</p>");
            AddOmissions("Unregistered photos", coverage.UnregisteredImages);
            AddOmissions("Registered photos excluded during camera review", coverage.ExcludedRegisteredImages ?? []);

            void AddOmissions(string heading, string[] images)
            {
                if (images.Length == 0)
                    return;
                text.Append($"<h3>{heading}</h3><ul>");
                foreach (string image in images)
                    text.Append($"<li>{WebUtility.HtmlEncode(image)}</li>");
                text.Append("</ul>");
            }
        }
        text.Append("<h2>Surface quality and delivery</h2>")
            .Append("<p>Fuzzy edges or a thick band of points can hide height errors. Check cross sections across pavement, ")
            .Append("curbs and other distinct edges. A site shift moves the whole model together. It cannot sharpen blurry imagery ")
            .Append("or remove scatter. Check independent surveyed points before relying on elevations.</p>")
            .Append("<p>These are internal processing files. Apply a current GCP shift or site registration, then open ")
            .Append("Deliverables to use the shifted products.</p><ul>");
        foreach (string product in receipt.Artifacts!.Keys.Order(StringComparer.Ordinal))
            text.Append($"<li>{WebUtility.HtmlEncode(Path.GetFileName(product))}</li>");
        text.Append("</ul>");
        if (receipt.Issue is { } issue)
            text.Append($"<p>{WebUtility.HtmlEncode(issue)}</p>");
        return text.Append($"<p><a href='{ReceiptName}'>Revision and product hashes</a></p></html>").ToString();
    }

    private sealed record SparseReceipt(string Mode, string State, Guid? ProjectId, string? CoordinateCrs,
        Dictionary<string, string>? Inputs, Dictionary<string, string>? Artifacts, SparseRegistration? Result = null,
        OpenSfmDenseWorker.SourcePhoto[]? Files = null);
    private sealed record SparseRegistration(int CameraCount, string[]? UnregisteredImages);
    private sealed record CheckpointBinding(string ReconstructionSha256);
    private sealed record FitSelection(OpenSfmStep1Limits Limits, string[] RetainedImages, string[] DefaultExcludedImages);
    private sealed record FitOverrideRevision(DateTimeOffset AcceptedUtc, string[] ReenabledImages, string[] ManuallyExcludedImages);
    private sealed record Acceptance(string ReviewSha256, string EngineSha256, DateTimeOffset AcceptedUtc, bool EvaluationOnly,
        OpenSfmSurfaceCoverage? Coverage = null, FitSelection? Selection = null, FitOverrideRevision[]? PreviousOverrides = null);
    private sealed record Source(string DirectoryPath, string ReviewSha256, string EngineSha256, string? SelectionSha256 = null);
    private sealed record Current(OpenSfmSurfaceStatus Status, Source? Sparse, Source? Dense,
        IReadOnlyDictionary<string, OpenSfmDenseWorker.SourcePhoto>? VerifiedPhotos = null, Acceptance? SparseAcceptance = null);
    private sealed record Result(string RunDirectory, string ReceiptPath, IReadOnlyDictionary<string, string> Products, string Summary,
        double? AreaSquareMeters, string AreaBasis, bool ReusedDepth = false);
}
