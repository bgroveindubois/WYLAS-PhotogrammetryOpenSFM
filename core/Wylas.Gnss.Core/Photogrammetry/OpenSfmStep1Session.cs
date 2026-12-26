using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

public enum OpenSfmStep1State
{
    Running, AwaitingCheckpoints, CheckpointsPassed, CheckpointsFailed, Stale, Cancelled, Failed, IncompleteRegistration
}

/// <summary>Completed processing stages. Stage durations vary, so this count does not estimate elapsed time.</summary>
public sealed record OpenSfmStep1Progress(string Stage, int CompletedStages, int TotalStages);

public sealed record OpenSfmStep1Limits(double HorizontalUsSurveyFeet, double UpUsSurveyFeet)
{
    public double HorizontalMetres => HorizontalUsSurveyFeet * (1200d / 3937d);
    public double UpMetres => UpUsSurveyFeet * (1200d / 3937d);

    internal void Validate()
    {
        if (!double.IsFinite(HorizontalUsSurveyFeet) || !double.IsFinite(UpUsSurveyFeet) ||
            HorizontalUsSurveyFeet <= 0 || UpUsSurveyFeet <= 0 ||
            HorizontalUsSurveyFeet > 1000 || UpUsSurveyFeet > 1000)
            throw new ArgumentException("Enter positive Step 1 limits equivalent to at most 1,000 US survey feet.");
    }
}

public sealed record OpenSfmCheckpointResult(string Id, string Status, string? Reason,
    double? ResidualEastMetres, double? ResidualNorthMetres, double? ResidualUpMetres, double? HorizontalErrorMetres);

public sealed record OpenSfmCheckpointConversionEvidence(string PnezdSha256, string? ObservationsSha256, string ConversionSha256);

public sealed record OpenSfmStep1Receipt(Guid? ProjectId, string? ProjectSha256, bool PublicFixture,
    DateTimeOffset StartedUtc, DateTimeOffset? FinishedUtc, OpenSfmStep1State State, string? Issue,
    OpenSfmStep1Limits? Limits = null, string? CheckpointSha256 = null, int CheckpointCount = 0,
    int CameraCount = 0, int SparsePointCount = 0, double? MeanReprojectionErrorPixels = null,
    OpenSfmCheckpointResult[]? CheckpointResults = null, string? CheckpointOutputSha256 = null,
    string? ReportSha256 = null, OpenSfmCalibrationSummary? Calibration = null, string? CalibrationReviewSha256 = null,
    OpenSfmCameraProfile CameraProfile = OpenSfmCameraProfile.AdjustedPerspective,
    OpenSfmTiePointProfile TiePointProfile = OpenSfmTiePointProfile.GeometricPairVerification,
    bool CanonicalOrderingTrial = false, string? CoordinateCrs = null, decimal? CoordinateEpoch = null,
    string? GeographicCameraCsvSha256 = null, int ExpectedCameraCount = 0, string[]? UnregisteredImages = null,
    string? PositionSourceDescription = null, string? EngineReceiptSha256 = null,
    OpenSfmCheckpointConversionEvidence? CheckpointConversion = null,
    string? GridCameraCsvSha256 = null, string? GridCameraReferenceSha256 = null,
    OpenSfmResourceLimits? Resources = null, OpenSfmTerrainVisionReceipt? TerrainVision = null,
    string? ProcessingPdfSha256 = null, string? ProcessingPdfIssue = null, bool WithheldInputsSupplied = false,
    OpenSfmStep1Limits? CameraFitLimits = null, bool ExactCameraPositionTrial = false,
    int FittingGcpCount = 0, string? FittingGcpSha256 = null, string? FittingMarksSha256 = null, string? FittingSourceRevision = null,
    OpenSfmFeatureResolution? FeatureResolution = null, string? CameraGroupsSha256 = null,
    bool? FixedCameraIntrinsics = null, string? FlightLensStatus = null);

public sealed partial record OpenSfmStep1Session(string DirectoryPath, OpenSfmStep1Receipt Receipt)
{
    public const string ReceiptName = "step1-review.json";
    public const string ReviewName = "step1-review.html";
    private const string WithheldName = "withheld-checkpoints.json";
    private const int MaximumReviewBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public bool HasTerrainVisionExport => Receipt is
        {
            PublicFixture: false,
            State: OpenSfmStep1State.AwaitingCheckpoints or OpenSfmStep1State.CheckpointsPassed or OpenSfmStep1State.CheckpointsFailed,
            TerrainVision: { RelativeDirectory: not null, Issue: null, Artifacts.Count: > 0 },
            ReportSha256: not null,
            UnregisteredImages: null or { Length: 0 }
        } && Receipt.CameraCount >= 3 && Receipt.CameraCount == Receipt.ExpectedCameraCount;

    public static Task<OpenSfmStep1Session> RunAsync(PhotogrammetryProject project, OpenSfmInitialRuntime runtime,
        string? checkpoints, OpenSfmStep1Limits limits, IProgress<string>? progress = null,
        CancellationToken token = default, OpenSfmCameraProfile cameraProfile = OpenSfmCameraProfile.AdjustedPerspective,
        OpenSfmTiePointProfile tiePointProfile = OpenSfmTiePointProfile.GeometricPairVerification,
        OpenSfmPnezdCheckpoints? pnezdCheckpoints = null, OpenSfmResourceLimits? resources = null,
        IProgress<OpenSfmStep1Progress>? stageProgress = null, IProgress<OpenSfmStep1WorkProgress>? workProgress = null,
        bool exactCameraPositionTrial = false, PhotogrammetryGcpRematchInput? fittingControl = null,
        Action<PhotogrammetryProcessingEvidence>? processingEvidence = null, OpenSfmFeatureResolution? featureResolution = null,
        OpenSfmCameraGroupPlan? cameraGroups = null) => Task.Run(async () =>
        {
            OpenSfmInitialWorker.ReportStep1(stageProgress, "Verifying the saved project and source reference", 0, exactCameraPositionTrial);
            string projectSha = await HashAsync(project.Path, token).ConfigureAwait(false);
            var persisted = await PhotogrammetryProject.OpenAsync(project.Path, token).ConfigureAwait(false);
            if (persisted.Id != project.Id || persisted.RtkIntake is null)
                throw new InvalidDataException("Reopen the saved RTK project before running Step 1.");
            if (await HashAsync(project.Path, token).ConfigureAwait(false) != projectSha)
                throw new InvalidDataException("The project changed while it was being read.");
            if (fittingControl is not null)
            {
                if (exactCameraPositionTrial || fittingControl.Control.ProjectId != project.Id ||
                    await LatestAsync(persisted, token).ConfigureAwait(false) is not { } previous ||
                    Path.GetFileName(previous.DirectoryPath) != fittingControl.PreparationRevision)
                    throw new InvalidOperationException("Start a weighted RTK rematch from the current verified GCP preview.");
                fittingControl.Control.RequireCurrent(token);
            }
            string parent = SessionParent(persisted);
            return await ExecuteAsync(parent, persisted.Id, projectSha, checkpoints, limits, false, runtime,
                (output, ct) => OpenSfmInitialWorker.RunAsync(persisted, runtime, output, progress, ct, cameraProfile, tiePointProfile, resources,
                    stageProgress, workProgress, exactCameraPositionTrial, fittingControl, featureResolution, cameraGroups),
                persisted, progress, token, cameraProfile, tiePointProfile, persisted.RtkIntake.Criteria, pnezdCheckpoints, resources,
                stageProgress, exactCameraPositionTrial, fittingControl, processingEvidence, featureResolution)
                .ConfigureAwait(false);
        }, token);

    public static Task<OpenSfmStep1Session> RunPublicFixtureAsync(string outputParent, string fixtureDirectory,
        OpenSfmInitialRuntime runtime, string checkpoints, OpenSfmStep1Limits limits,
        IProgress<string>? progress = null, CancellationToken token = default,
        IProgress<OpenSfmStep1Progress>? stageProgress = null, IProgress<OpenSfmStep1WorkProgress>? workProgress = null,
        OpenSfmFeatureResolution? featureResolution = null) => Task.Run(() =>
        ExecuteAsync(Path.GetFullPath(outputParent), null, null, checkpoints, limits, true, runtime,
            (output, ct) => OpenSfmInitialWorker.RunFixtureAsync(fixtureDirectory, runtime, output,
                progress: progress, token: ct, stageProgress: stageProgress, workProgress: workProgress, featureResolution: featureResolution),
            null, progress, token, stageProgress: stageProgress, featureResolution: featureResolution), token);

    public static async Task<OpenSfmStep1Session?> LatestAsync(PhotogrammetryProject project,
        CancellationToken token = default)
    {
        string root = SessionParent(project);
        if (!Directory.Exists(root))
            return null;
        var folders = Directory.EnumerateDirectories(root, "step1-*")
            .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal);
        OpenSfmStep1Session? failedRematch = null;
        foreach (string folder in folders)
        {
            token.ThrowIfCancellationRequested();
            string path = Path.Combine(folder, ReceiptName);
            if (!File.Exists(path))
                continue;
            var receipt = JsonSerializer.Deserialize<OpenSfmStep1Receipt>(ReadBounded(path), Json)
                ?? throw new InvalidDataException("The Step 1 review receipt is missing.");
            if (receipt.ProjectId != project.Id || receipt.PublicFixture)
                continue;
            if (receipt.ProjectSha256 != await HashAsync(project.Path, token).ConfigureAwait(false))
                receipt = receipt with { State = OpenSfmStep1State.Stale, Issue = "The saved project differs from this run." };
            if (receipt.FittingGcpCount > 0 && receipt.State is OpenSfmStep1State.Failed or OpenSfmStep1State.Cancelled)
            {
                failedRematch ??= new(folder, receipt);
                continue;
            }
            return new(folder, receipt);
        }
        return failedRematch;
    }

    public async Task<string> VerifyReviewAsync(CancellationToken token = default)
    {
        string file = Path.Combine(DirectoryPath, ReviewName);
        if (Receipt.State is OpenSfmStep1State.Stale or OpenSfmStep1State.Running ||
            Receipt.ReportSha256 is null || await HashAsync(file, token).ConfigureAwait(false) != Receipt.ReportSha256)
            throw new InvalidDataException("Run Step 1 again to generate a current verified review.");
        if (Receipt.CalibrationReviewSha256 is string expected && expected != await HashAsync(
                Path.Combine(DirectoryPath, "engine", OpenSfmCalibrationReview.ArtifactName), token).ConfigureAwait(false))
            throw new InvalidDataException("The saved calibration review evidence changed after processing.");
        if (Receipt.GeographicCameraCsvSha256 is string csvSha && csvSha != await HashAsync(
                Path.Combine(DirectoryPath, "engine", OpenSfmCalibrationReview.GeographicCameraCsvArtifactName), token).ConfigureAwait(false))
            throw new InvalidDataException("The saved geographic camera report changed after processing.");
        if (Receipt.GridCameraCsvSha256 is string gridSha && (Receipt.GridCameraReferenceSha256 is not string gridRefSha ||
                gridSha != await HashAsync(Path.Combine(DirectoryPath, "engine", OpenSfmCalibrationReview.GridCameraCsvArtifactName), token).ConfigureAwait(false) ||
                gridRefSha != await HashAsync(Path.Combine(DirectoryPath, "engine", OpenSfmCalibrationReview.GridCameraReferenceArtifactName), token).ConfigureAwait(false)))
            throw new InvalidDataException("The saved project-grid camera report changed after processing.");
        if (Receipt.EngineReceiptSha256 is string engineSha && engineSha != await HashAsync(
                Path.Combine(DirectoryPath, "engine", "initial-run.json"), token).ConfigureAwait(false))
            throw new InvalidDataException("The saved sparse engine receipt changed after processing.");
        if (Receipt.CameraGroupsSha256 is string groupsSha && groupsSha != await HashAsync(
                Path.Combine(DirectoryPath, "engine", OpenSfmInitialWorker.CameraGroupsArtifactName), token).ConfigureAwait(false))
            throw new InvalidDataException("The saved camera group evidence changed after processing.");
        if (Receipt.FittingGcpCount > 0 && (Receipt.FittingGcpSha256 is not { } fitHash || fitHash != await HashAsync(
                Path.Combine(DirectoryPath, "engine", "ground_control_points.json"), token).ConfigureAwait(false)))
            throw new InvalidDataException("The saved fitting GCP input changed after processing.");
        if (Receipt.ProcessingPdfSha256 is string processingPdfSha && processingPdfSha != await HashAsync(
                Path.Combine(DirectoryPath, OpenSfmProcessingPdf.FileName), token).ConfigureAwait(false))
            throw new InvalidDataException("The saved Studio processing PDF changed after processing.");
        if (Receipt.CheckpointConversion is not null)
            await VerifyCheckpointConversionAsync(token).ConfigureAwait(false);
        return file;
    }

    /// <summary>Opens a verified Step 1 review and supplies a separate project-unit view for older reports.</summary>
    public async Task<string> RenderProjectReviewAsync(PhotogrammetryProject project, CancellationToken token = default)
    {
        string archived = await VerifyReviewAsync(token).ConfigureAwait(false);
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
        if (Receipt.ProjectId != project.Id || await HashAsync(project.Path, token).ConfigureAwait(false) != Receipt.ProjectSha256)
            throw new InvalidDataException("Open the current Step 1 review to display its project units.");
        string managed = SessionParent(project);
        if (!string.Equals(Path.GetDirectoryName(DirectoryPath), managed, StringComparison.OrdinalIgnoreCase) ||
            File.GetAttributes(managed).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(DirectoryPath).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("The Step 1 project view must be written inside its managed run folder.");

        var output = project.OutputReference;
        LinearUnit horizontalUnit = LinearUnit.Meter;
        string? horizontalReference = null;
        if (Receipt.GridCameraReferenceSha256 is { } expected)
        {
            string reference = OpenSfmSurfaceSession.OwnedFile(DirectoryPath, $"engine/{OpenSfmCalibrationReview.GridCameraReferenceArtifactName}");
            byte[] grid = ReadBounded(reference);
            if (Digest(grid) != expected)
                throw new InvalidDataException("The saved project-grid camera reference changed after processing.");
            using var document = JsonDocument.Parse(grid);
            string? name = document.RootElement.GetProperty("name").GetString();
            horizontalReference = $"{name} ({document.RootElement.GetProperty("horizontalCrs").GetString()})";
            horizontalUnit = document.RootElement.GetProperty("horizontalUnit").GetString() switch
            {
                "m" => LinearUnit.Meter,
                "ft" => LinearUnit.InternationalFoot,
                "ftUS" => LinearUnit.UsSurveyFoot,
                _ => throw new InvalidDataException("The saved project-grid camera report has unsupported units.")
            };
        }
        else if (output?.HorizontalEpsg is int epsg)
        {
            var (projectGrid, _) = await ProjectCoordinateTools.DefinePhotogrammetryProjectGridAsync(epsg, token).ConfigureAwait(false);
            horizontalUnit = projectGrid.NativeUnit;
            horizontalReference = $"EPSG:{epsg}";
        }

        byte[] bytes = Encoding.UTF8.GetBytes(MakeReport(Receipt, horizontalUnit, output?.HeightUnit ?? LinearUnit.Meter,
            project.RtkIntake?.Criteria, horizontalReference, ProjectHeightReference(output)));
        string sha = Digest(bytes);
        if (sha == Receipt.ReportSha256)
            return archived;

        string path = OpenSfmSurfaceSession.OwnedFile(DirectoryPath, $"step1-project-review-{sha[..16]}.html");
        if (!File.Exists(path))
        {
            string temporary = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await file.WriteAsync(bytes, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                try { File.Move(temporary, path); }
                catch (IOException) when (File.Exists(path)) { }
            }
            finally { File.Delete(temporary); }
        }
        if (await HashAsync(path, token).ConfigureAwait(false) != sha)
            throw new InvalidDataException("The saved project-unit view differs from the verified Step 1 result.");
        return path;

        static string Digest(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));
    }

    public async Task<string> VerifyTerrainVisionExportAsync(PhotogrammetryProject project, CancellationToken token = default)
    {
        if (!HasTerrainVisionExport || Receipt.TerrainVision is not { } terrainVision || Receipt.ProjectId != project.Id ||
            project.RtkIntake?.Photos.Count(photo => photo.Included) != Receipt.CameraCount ||
            await HashAsync(project.Path, token).ConfigureAwait(false) != Receipt.ProjectSha256)
            throw new InvalidDataException("Open a current Step 1 run with verified Terrain Vision camera files.");
        await VerifyReviewAsync(token).ConfigureAwait(false);
        return await OpenSfmTerrainVisionExport.VerifyAsync(project, DirectoryPath, terrainVision, token).ConfigureAwait(false);
    }

    private async Task VerifyCheckpointConversionAsync(CancellationToken token)
    {
        var evidence = Receipt.CheckpointConversion!;
        if (await HashAsync(Path.Combine(DirectoryPath, OpenSfmProjectedCheckpointIntake.SourceFileName), token).ConfigureAwait(false) != evidence.PnezdSha256 ||
            await HashAsync(Path.Combine(DirectoryPath, OpenSfmProjectedCheckpointIntake.EvidenceFileName), token).ConfigureAwait(false) != evidence.ConversionSha256 ||
            await HashAsync(Path.Combine(DirectoryPath, WithheldName), token).ConfigureAwait(false) != Receipt.CheckpointSha256 ||
            evidence.ObservationsSha256 is string observed &&
            await HashAsync(Path.Combine(DirectoryPath, OpenSfmProjectedCheckpointIntake.MarksFileName), token).ConfigureAwait(false) != observed)
            throw new InvalidDataException("The saved GEOID18 checkpoint source or conversion evidence changed after processing.");
    }

    private static async Task<OpenSfmStep1Session> ExecuteAsync(string parent, Guid? id, string? projectSha,
        string? checkpoints, OpenSfmStep1Limits limits, bool fixture, OpenSfmInitialRuntime runtime,
        Func<string, CancellationToken, Task<OpenSfmInitialResult>> run, PhotogrammetryProject? project,
        IProgress<string>? progress, CancellationToken token,
        OpenSfmCameraProfile cameraProfile = OpenSfmCameraProfile.AdjustedPerspective,
        OpenSfmTiePointProfile tiePointProfile = OpenSfmTiePointProfile.GeometricPairVerification,
        RtkIntakeCriteria? criteria = null, OpenSfmPnezdCheckpoints? pnezdCheckpoints = null, OpenSfmResourceLimits? resources = null,
        IProgress<OpenSfmStep1Progress>? stageProgress = null, bool exactCameraPositionTrial = false,
        PhotogrammetryGcpRematchInput? fittingControl = null, Action<PhotogrammetryProcessingEvidence>? processingEvidence = null,
        OpenSfmFeatureResolution? featureResolution = null)
    {
        limits.Validate();
        if (featureResolution is { } resolution && !Enum.IsDefined(resolution))
            throw new InvalidDataException("Choose a supported feature image resolution.");
        string root = Path.Combine(parent, $"step1-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string receiptPath = Path.Combine(root, ReceiptName);
        string coordinateCrs = criteria?.CoordinateCrs ?? RtkIntakeCriteria.Wgs84Crs;
        var receipt = new OpenSfmStep1Receipt(id, projectSha, fixture, DateTimeOffset.UtcNow, null,
            OpenSfmStep1State.Running, null, CameraProfile: cameraProfile, TiePointProfile: tiePointProfile,
            CanonicalOrderingTrial: runtime.CanonicalTrialPackageDirectory is not null,
            CoordinateCrs: coordinateCrs, CoordinateEpoch: criteria?.CoordinateEpoch,
            PositionSourceDescription: criteria?.PositionSourceDescription, Resources: resources,
            WithheldInputsSupplied: checkpoints is not null || pnezdCheckpoints is not null,
            CameraFitLimits: fixture ? null : limits, ExactCameraPositionTrial: exactCameraPositionTrial,
            FittingGcpCount: fittingControl?.Count ?? 0, FittingGcpSha256: fittingControl?.Sha256,
            FittingMarksSha256: fittingControl?.MarksSha256, FittingSourceRevision: fittingControl?.PreparationRevision,
            FeatureResolution: featureResolution);
        WriteReceipt(receiptPath, receipt);
        try
        {
            string? frozen = null;
            string[] checkpointIds = [];
            if (checkpoints is not null && pnezdCheckpoints is not null)
                throw new InvalidDataException("Choose one withheld checkpoint source for this Step 1 run.");
            if (checkpoints is not null || pnezdCheckpoints is not null)
            {
                progress?.Report("Freezing withheld checkpoint positions and observations…");
                OpenSfmInitialWorker.ReportStep1(stageProgress, "Preparing withheld checkpoint inputs", 0, exactCameraPositionTrial);
                byte[] bytes;
                if (pnezdCheckpoints is { } settings)
                {
                    if (criteria is null)
                        throw new InvalidDataException("Projected checkpoints require a committed RTK project with a declared reference.");
                    progress?.Report("Converting NAVD88 checkpoint heights to ellipsoid metres with GEOID18…");
                    OpenSfmInitialWorker.ReportStep1(stageProgress, "Converting withheld checkpoint heights with GEOID18", 0, exactCameraPositionTrial);
                    var prepared = await OpenSfmProjectedCheckpointIntake.PrepareAsync(settings, criteria,
                        ReadBounded(settings.PnezdPath), settings.ObservationsPath is string marks ? ReadBounded(marks) : null, token)
                        .ConfigureAwait(false);
                    bytes = prepared.Normalized;
                    if (bytes.Length > MaximumReviewBytes)
                        throw new InvalidDataException("The normalized withheld checkpoint file exceeds 8 MiB.");
                    File.WriteAllBytes(Path.Combine(root, OpenSfmProjectedCheckpointIntake.SourceFileName), prepared.PointSource);
                    File.WriteAllBytes(Path.Combine(root, OpenSfmProjectedCheckpointIntake.EvidenceFileName), prepared.Evidence);
                    if (prepared.MarkSource is { } markFile)
                        File.WriteAllBytes(Path.Combine(root, OpenSfmProjectedCheckpointIntake.MarksFileName), markFile);
                    receipt = receipt with
                    {
                        CheckpointConversion = new(OpenSfmProjectedCheckpointIntake.Digest(prepared.PointSource),
                            prepared.MarkSource is { } frozenMarks ? OpenSfmProjectedCheckpointIntake.Digest(frozenMarks) : null,
                            OpenSfmProjectedCheckpointIntake.Digest(prepared.Evidence))
                    };
                }
                else
                {
                    bytes = ReadBounded(checkpoints!);
                }
                checkpointIds = ValidateCheckpointInput(bytes, coordinateCrs);
                fittingControl?.ValidateWithheld(bytes);
                frozen = Path.Combine(root, WithheldName);
                File.WriteAllBytes(frozen, bytes);
                receipt = receipt with
                {
                    CheckpointSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                    Limits = limits,
                    CheckpointCount = checkpointIds.Length
                };
                WriteReceipt(receiptPath, receipt);
            }

            // The engine is given its own dataset directory. The withheld input is a sibling.
            var reconstruction = await run(Path.Combine(root, "engine"), token).ConfigureAwait(false);
            if (fittingControl is not null && await HashAsync(Path.Combine(root, "engine", "ground_control_points.json"), token).ConfigureAwait(false)
                != fittingControl.Sha256)
                throw new InvalidDataException("Fitting GCP bytes changed during rematch.");
            int totalStages = OpenSfmInitialWorker.Step1TotalStages(exactCameraPositionTrial);
            int completed = totalStages - 1;
            OpenSfmInitialWorker.ReportStep1(stageProgress, "Checking the engine receipt and building the review", completed, exactCameraPositionTrial);
            var unregistered = reconstruction.UnregisteredImages ?? [];
            receipt = receipt with
            {
                CameraCount = reconstruction.CameraCount, SparsePointCount = reconstruction.SparsePointCount,
                MeanReprojectionErrorPixels = reconstruction.MeanReprojectionErrorPixels,
                Calibration = reconstruction.Calibration, CalibrationReviewSha256 = reconstruction.CalibrationReviewSha256,
                GeographicCameraCsvSha256 = reconstruction.GeographicCameraCsvSha256,
                GridCameraCsvSha256 = reconstruction.GridCameraCsvSha256, GridCameraReferenceSha256 = reconstruction.GridCameraReferenceSha256,
                ExpectedCameraCount = reconstruction.CameraCount + unregistered.Length, UnregisteredImages = unregistered,
                CameraGroupsSha256 = reconstruction.CameraGroupsSha256, FixedCameraIntrinsics = reconstruction.FixedCameraIntrinsics, FlightLensStatus = reconstruction.FlightLensStatus,
                EngineReceiptSha256 = await HashAsync(reconstruction.ReceiptPath, token).ConfigureAwait(false)
            };
            var state = OpenSfmStep1State.AwaitingCheckpoints;
            if (frozen is not null)
            {
                progress?.Report("Scoring withheld checkpoints against the finished reconstruction…");
                OpenSfmInitialWorker.ReportStep1(stageProgress, "Scoring independent withheld checkpoints", completed, exactCameraPositionTrial);
                string scorePath = Path.Combine(root, "checkpoint-results.json");
                if (await HashAsync(frozen, token).ConfigureAwait(false) != receipt.CheckpointSha256)
                    throw new InvalidDataException("The frozen checkpoint input changed during reconstruction.");
                string reconstructedSha = await HashAsync(reconstruction.ReconstructionPath, token).ConfigureAwait(false);
                await OpenSfmInitialWorker.ScoreCheckpointsAsync(runtime, reconstruction.RunDirectory, frozen, scorePath, token, resources)
                    .ConfigureAwait(false);
                var rows = ReadScore(scorePath, checkpointIds, receipt.CheckpointSha256!, reconstructedSha, coordinateCrs);
                if (await HashAsync(reconstruction.ReconstructionPath, token).ConfigureAwait(false) != reconstructedSha)
                    throw new InvalidDataException("The reconstruction changed during checkpoint scoring.");
                state = rows.All(row => Within(row, limits))
                    ? OpenSfmStep1State.CheckpointsPassed : OpenSfmStep1State.CheckpointsFailed;
                receipt = receipt with
                {
                    CheckpointResults = rows,
                    CheckpointOutputSha256 = await HashAsync(scorePath, token).ConfigureAwait(false)
                };
            }
            if (receipt.CheckpointConversion is not null)
                await new OpenSfmStep1Session(root, receipt).VerifyCheckpointConversionAsync(token).ConfigureAwait(false);
            if (project is not null && await HashAsync(project.Path, token).ConfigureAwait(false) != projectSha)
                throw new InvalidDataException("The saved project changed during Step 1. Start a fresh run.");

            token.ThrowIfCancellationRequested();
            if (!fixture && project?.RtkIntake is { } intake && unregistered.Length == 0 &&
                reconstruction.CameraCount >= 3 && reconstruction.CameraCount == intake.Photos.Count(photo => photo.Included))
            {
                progress?.Report("Writing and verifying the Terrain Vision camera files…");
                OpenSfmInitialWorker.ReportStep1(stageProgress, "Writing and verifying Terrain Vision camera files", completed, exactCameraPositionTrial);
                var export = await OpenSfmTerrainVisionExport.CreateAsync(project, root, reconstruction, token).ConfigureAwait(false);
                receipt = receipt with { TerrainVision = export };
                if (await HashAsync(project.Path, token).ConfigureAwait(false) != projectSha)
                    throw new InvalidDataException("The saved project changed while writing Terrain Vision files. Start a fresh run.");
            }
            var finishedUtc = DateTimeOffset.UtcNow;
            receipt = receipt with
            {
                State = unregistered.Length == 0 ? state : OpenSfmStep1State.IncompleteRegistration,
                Issue = unregistered.Length == 0 ? null : "Some admitted images did not register. The calibrated cameras remain available for review.",
                FinishedUtc = finishedUtc
            };
            try
            {
                progress?.Report("Writing the Step 1 processing PDF…");
                OpenSfmInitialWorker.ReportStep1(stageProgress, "Writing the processing PDF", completed, exactCameraPositionTrial);
                string? hash = await OpenSfmProcessingPdf.CreateAsync(runtime, reconstruction.ReceiptPath, root, 1, receipt.StartedUtc,
                    finishedUtc, resources, token).ConfigureAwait(false);
                receipt = receipt with
                {
                    ProcessingPdfSha256 = hash,
                    ProcessingPdfIssue = hash is null ? "The Studio processing PDF could not be generated." : null
                };
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
                                          ArgumentException or JsonException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                receipt = receipt with { ProcessingPdfIssue = error.Message };
            }
            OpenSfmInitialWorker.ReportStep1(stageProgress, "Publishing the Step 1 review and receipt", completed, exactCameraPositionTrial);
            string report = Path.Combine(root, ReviewName);
            var output = project?.OutputReference;
            File.WriteAllText(report, MakeReport(receipt, reconstruction.GridHorizontalUnit ?? LinearUnit.Meter,
                output?.HeightUnit ?? LinearUnit.Meter, criteria,
                output?.HorizontalEpsg is int epsg ? $"EPSG:{epsg}" : null, ProjectHeightReference(output)));
            receipt = receipt with { ReportSha256 = await HashAsync(report, token).ConfigureAwait(false) };
            WriteReceipt(receiptPath, receipt);
            OpenSfmInitialWorker.ReportStep1(stageProgress, "Step 1 review saved", totalStages, exactCameraPositionTrial);
            NotifyProcessing(receipt.State is OpenSfmStep1State.IncompleteRegistration or OpenSfmStep1State.CheckpointsFailed
                ? PhotogrammetryProcessingOutcome.ReviewRequired : PhotogrammetryProcessingOutcome.Completed,
                processingEvidence is null ? null : ReadProcessingArea(reconstruction.StatisticsPath));
            return new(root, receipt);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            receipt = receipt with
            {
                State = OpenSfmStep1State.Cancelled, FinishedUtc = DateTimeOffset.UtcNow, Issue = "Cancelled."
            };
            WriteReceipt(receiptPath, receipt);
            NotifyProcessing(PhotogrammetryProcessingOutcome.Cancelled);
            throw;
        }
        catch (Exception error)
        {
            receipt = receipt with
            {
                State = OpenSfmStep1State.Failed, FinishedUtc = DateTimeOffset.UtcNow, Issue = error.Message
            };
            WriteReceipt(receiptPath, receipt);
            NotifyProcessing(PhotogrammetryProcessingOutcome.Failed);
            throw;
        }

        void NotifyProcessing(PhotogrammetryProcessingOutcome outcome, double? area = null)
        {
            if (id is Guid projectId && !fixture && processingEvidence is not null)
                PhotogrammetryProcessingEvidence.Notify(processingEvidence, projectId, root, 1, outcome,
                    receipt.StartedUtc, receipt.FinishedUtc, receipt.ExpectedCameraCount > 0 ? receipt.ExpectedCameraCount
                        : project?.RtkIntake?.Photos.Count(photo => photo.Included),
                    resources?.MaximumCpuThreads, area, "Sparse camera bounds");
        }
    }

    private static double? ReadProcessingArea(string path)
    {
        try
        {
            using var stats = JsonDocument.Parse(ReadBounded(path));
            return stats.RootElement.ValueKind == JsonValueKind.Object &&
                stats.RootElement.TryGetProperty("processing_statistics", out var processing) && processing.ValueKind == JsonValueKind.Object &&
                processing.TryGetProperty("area", out var area) && area.ValueKind == JsonValueKind.Number &&
                area.TryGetDouble(out double squareMeters) ? squareMeters : null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static string[] ValidateCheckpointInput(byte[] bytes, string coordinateCrs = RtkIntakeCriteria.Wgs84Crs)
    {
        var document = JsonSerializer.Deserialize<CheckpointInput>(bytes, Json);
        if (coordinateCrs is not (RtkIntakeCriteria.Wgs84Crs or RtkIntakeCriteria.Nad83Crs) ||
            document is not { Points.Count: > 0 and <= 10_000 } || document.Crs != coordinateCrs)
            throw new InvalidDataException($"The withheld checkpoint file must declare {coordinateCrs} and contain at least one checkpoint.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var point in document.Points)
        {
            if (point is null || string.IsNullOrWhiteSpace(point.Id) || !ids.Add(point.Id) || point.Role != "checkpoint" ||
                point.Position is not { Latitude: double latitude, Longitude: double longitude, Altitude: double altitude } ||
                !double.IsFinite(latitude) || Math.Abs(latitude) > 90 ||
                !double.IsFinite(longitude) || Math.Abs(longitude) > 180 || !double.IsFinite(altitude))
                throw new InvalidDataException("Each withheld point needs a unique ID, checkpoint role and finite geographic coordinates with ellipsoid height.");
            var shots = new HashSet<string>(StringComparer.Ordinal);
            foreach (var mark in point.Observations ?? [])
            {
                if (mark is null || string.IsNullOrWhiteSpace(mark.ShotId) || !shots.Add(mark.ShotId) ||
                    mark.ShotId.IndexOfAny(['/', '\\']) >= 0 ||
                    mark.Projection is not [double x, double y] || !double.IsFinite(x) || !double.IsFinite(y) ||
                    Math.Abs(x) > 0.5 || Math.Abs(y) > 0.5)
                    throw new InvalidDataException("Checkpoint marks require unique image names and two normalized original-image coordinates within ±0.5.");
            }
        }
        return ids.Order(StringComparer.Ordinal).ToArray();
    }

    private static OpenSfmCheckpointResult[] ReadScore(string path, string[] ids, string checkpointSha,
        string reconstructionSha, string coordinateCrs)
    {
        var report = JsonSerializer.Deserialize<CheckpointOutput>(ReadBounded(path), Json);
        if (report is not { SchemaVersion: 1, ResidualUnits: "metres",
                ExpectedCount: > 0, Checkpoints: not null, FittingControlSha256: null } ||
            report.CoordinateReferenceSystem != coordinateCrs ||
            report.CheckpointInputSha256 != checkpointSha || report.ReconstructionSha256 != reconstructionSha ||
            report.ExpectedCount != ids.Length || report.Checkpoints.Length != ids.Length ||
            !report.Checkpoints.Select(row => row.Id).Order(StringComparer.Ordinal).SequenceEqual(ids) ||
            report.ScoredCount != report.Checkpoints.Count(Scored) ||
            report.UnscoredCount != report.ExpectedCount - report.ScoredCount ||
            report.Checkpoints.Any(row => !Scored(row) && (row.Status != "unscored" ||
                row.HorizontalErrorMetres is not null || row.ResidualUpMetres is not null)))
            throw new InvalidDataException("The withheld score must account for every declared checkpoint.");
        return report.Checkpoints;
    }

    private static bool Scored(OpenSfmCheckpointResult row) =>
        row.Status == "scored" && row.HorizontalErrorMetres is double h && double.IsFinite(h) && h >= 0 &&
        row.ResidualEastMetres is double e && double.IsFinite(e) &&
        row.ResidualNorthMetres is double n && double.IsFinite(n) &&
        row.ResidualUpMetres is double u && double.IsFinite(u);

    internal static bool Within(OpenSfmCheckpointResult row, OpenSfmStep1Limits limits) =>
        Scored(row) && row.HorizontalErrorMetres is double h && h <= limits.HorizontalMetres &&
        row.ResidualUpMetres is double up && Math.Abs(up) <= limits.UpMetres;

    private static string? ProjectHeightReference(PhotogrammetryOutputReference? output) => output?.Geoid switch
    {
        ProjectGeoid.Geoid18Navd88 => ProjectCoordinateTools.Geoid18ConusVerticalReference,
        null => null,
        _ => "Ellipsoid height"
    };

    internal static string MakeReport(OpenSfmStep1Receipt receipt, LinearUnit horizontalUnit, LinearUnit heightUnit,
        RtkIntakeCriteria? criteria = null, string? projectHorizontalReference = null, string? projectHeightReference = null)
    {
        static string Text(string? value) => WebUtility.HtmlEncode(value ?? "");
        static string Number(double? value) => value?.ToString("0.0000", CultureInfo.InvariantCulture) ?? "—";
        static string Unit(LinearUnit unit) => unit switch
        {
            LinearUnit.Meter => "m",
            LinearUnit.InternationalFoot => "ft",
            LinearUnit.UsSurveyFoot => "ftUS",
            _ => throw new ArgumentOutOfRangeException(nameof(unit))
        };
        string xyUnit = Unit(horizontalUnit);
        string zUnit = Unit(heightUnit);
        double xyScale = (double)CoordinateUnits.Convert(1m, horizontalUnit, LinearUnit.Meter);
        double zScale = (double)CoordinateUnits.Convert(1m, heightUnit, LinearUnit.Meter);
        string XY(double? metres) => Number(metres / xyScale);
        string Z(double? metres) => Number(metres / zScale);
        var lines = new StringBuilder(
            "<!doctype html><html lang='en'><meta charset='utf-8'><title>WYLAS Step 1 review</title>" +
            "<style>body{font:16px system-ui,sans-serif;max-width:68rem;margin:2rem auto;padding:0 1rem}" +
            "table{border-collapse:collapse}th,td{padding:.45rem;border-bottom:1px solid #ccd4da;text-align:left}</style>" +
            "<h1>Step 1 sparse reconstruction review</h1>");
        lines.Append($"<p>{(receipt.PublicFixture ? "Public test fixture" : "RTK photo intake")} · {Text(receipt.State.ToString())}</p>");
        if (projectHorizontalReference is not null)
            lines.Append($"<p>Project horizontal grid · {Text(projectHorizontalReference)} · XY {xyUnit}</p>");
        if (projectHeightReference is not null)
            lines.Append($"<p>Project height reference · {Text(projectHeightReference)} · Z {zUnit}</p>");
        if (receipt.CanonicalOrderingTrial)
            lines.Append("<p>Canonical solver ordering trial. Tested repeatability applies to the documented benchmark inputs.</p>");
        if (receipt.ExactCameraPositionTrial && receipt.CameraCount > 0)
            lines.Append("<p>Camera geolocation locked. The final bundle held original RTK East, North and Up while refining camera orientation and sparse points. Use the withheld checkpoint results to measure ground accuracy. <a href='engine/exact-camera-position-lock.json'>Lock verification</a></p>");
        if (receipt.FittingGcpCount > 0)
            lines.Append($"<p>Weighted RTK rematch supplied {receipt.FittingGcpCount} surveyed GCPs to the bundle. Independently withheld checkpoints are scored separately. <a href='engine/ground_control_points.json'>Fitting control evidence</a></p>");
        if (receipt.CoordinateCrs is { } crs && !receipt.PublicFixture)
        {
            string reference = crs == RtkIntakeCriteria.Nad83Crs ? RtkIntakeCriteria.Nad83CoordinateDescription :
                RtkIntakeCriteria.Wgs84CoordinateDescription;
            string epoch = receipt.CoordinateEpoch?.ToString(CultureInfo.InvariantCulture) ?? "unverified";
            if (criteria is not null)
                lines.Append($"<p>Declared source image reference · {Text(criteria.CoordinateDescription)}.</p>");
            lines.Append($"<p>Normalized solver input and geographic camera output · {Text(reference)} · coordinate epoch {Text(epoch)}.</p>");
            if (receipt.PositionSourceDescription is { } positions)
                lines.Append($"<p>{Text(positions)}. The camera fit uses per-axis DJI XMP RTK uncertainty.</p>");
        }
        if (criteria is not null)
            lines.Append($"<p>RTK photo admission limits · horizontal σ {XY(criteria.MaximumHorizontalSigmaMetres)} {xyUnit} · vertical σ {Z(criteria.MaximumVerticalSigmaMetres)} {zUnit}.</p>");
        lines.Append($"<p>{receipt.CameraCount}/{Math.Max(receipt.CameraCount, receipt.ExpectedCameraCount)} reconstructed cameras, {receipt.SparsePointCount} sparse points. Mean image residual {Number(receipt.MeanReprojectionErrorPixels)} px.</p>");
        if (receipt.CameraGroupsSha256 is not null)
            lines.Append("<p><a href='engine/camera-groups.json'>Flight camera groups and calibration revisions</a></p>");
        if (receipt.CameraProfile == OpenSfmCameraProfile.AutoRtkFlightBrown && receipt.CameraCount > 0)
        {
            lines.Append("<p><a href='engine/flight-brown.json'>Flight lens data and fitted tie residuals</a></p>");
            lines.Append($"<p>{Text(receipt.FlightLensStatus)}</p>");
        }
        if (receipt.UnregisteredImages is { Length: > 0 } missing)
        {
            lines.Append($"<details><summary>{missing.Length} unregistered images</summary><ul>");
            foreach (string name in missing)
                lines.Append($"<li>{Text(name)}</li>");
            lines.Append("</ul></details>");
        }
        string tiePointMethod = receipt.TiePointProfile switch
        {
            OpenSfmTiePointProfile.TighterPairVerificationTrial => "Tighter pair geometry (trial)",
            OpenSfmTiePointProfile.ThreeVerifiedViewsTrial => "Three verified views to seed a track (trial)",
            OpenSfmTiePointProfile.RtkNeighbourPairs => "Up to 12 nearest RTK image neighbours with geometric pair verification",
            OpenSfmTiePointProfile.RtkNeighbourPairs24Features8000 => "Up to 24 nearest RTK image neighbours with geometric pair verification and an 8,000-keypoint detection target per photo",
            _ => "Geometric pair verification"
        };
        lines.Append($"<p>Tie points · {tiePointMethod}</p>");
        if (receipt.ProcessingPdfSha256 is not null)
            lines.Append($"<p><a href='{OpenSfmProcessingPdf.FileName}'>Studio processing PDF with elapsed time and workstation specifications</a></p>");
        else if (receipt.ProcessingPdfIssue is { } pdfIssue)
            lines.Append($"<p>Studio processing PDF unavailable. {Text(pdfIssue)}</p>");
        if (receipt.Calibration is { } calibration)
        {
            lines.Append("<h2>Camera calibration and RTK prior fit</h2>");
            if (receipt.CameraProfile == OpenSfmCameraProfile.DjiFactoryBrownFixedTrial)
                lines.Append("<p>Fixed DJI Brown lens calibration trial. This profile requires independent qualification.</p>");
            if (receipt.CameraProfile == OpenSfmCameraProfile.DjiFactoryBrownAdjustedTrial)
                lines.Append("<p>Adjust DJI Brown lens calibration trial. This profile requires independent qualification.</p>");
            lines.Append($"<p>{calibration.CameraModelCount} camera models for {calibration.CameraCount} images. Maximum absolute focal change {Number(calibration.MaximumFocalChangePercent)}%.</p>");
            lines.Append($"<p>Adjusted camera minus input RTK prior. Horizontal RMS {XY(calibration.HorizontalRmsMetres)} {xyUnit}. Up RMS {Z(calibration.UpRmsMetres)} {zUnit}. Mean signed East {XY(calibration.MeanEastMetres)} {xyUnit}, North {XY(calibration.MeanNorthMetres)} {xyUnit}, Up {Z(calibration.MeanUpMetres)} {zUnit}.</p>");
            lines.Append($"<p>These residuals measure internal agreement with the image priors. Survey accuracy is scored with withheld ground checkpoints. <a href='engine/{OpenSfmCalibrationReview.ArtifactName}'>Per-image and camera-model evidence</a></p>");
            if (receipt.GeographicCameraCsvSha256 is not null)
                lines.Append($"<p><a href='engine/{OpenSfmCalibrationReview.GeographicCameraCsvArtifactName}'>Calibrated camera centres, poses and intrinsics CSV</a></p>");
            if (receipt.GridCameraCsvSha256 is not null)
                lines.Append($"<p><a href='engine/{OpenSfmCalibrationReview.GridCameraCsvArtifactName}'>Project-grid camera centres CSV</a> · <a href='engine/{OpenSfmCalibrationReview.GridCameraReferenceArtifactName}'>Export reference and units</a></p>");
        }
        if (receipt.TerrainVision is { RelativeDirectory: string exportPath, Issue: null, Artifacts: { } artifacts })
        {
            static string LinkPath(string path) => string.Join('/', path.Split('/', '\\').Select(Uri.EscapeDataString));
            string link = "../../" + LinkPath(exportPath);
            lines.Append("<h2>Terrain Vision camera files</h2>");
            lines.Append($"<p>Choose the <a href='{Text(link)}/'>export folder</a> and the corresponding original photographs in Terrain Vision. Camera elevations in this bundle are ellipsoid heights in the projected grid’s units.</p>");
            lines.Append("<ul>");
            foreach (string artifact in artifacts.Keys.Order(StringComparer.Ordinal))
                lines.Append($"<li><a href='{Text(link)}/{Text(LinkPath(artifact))}'>{Text(Path.GetFileName(artifact))}</a></li>");
            lines.Append("</ul>");
        }
        else if (receipt.TerrainVision?.Issue is { } exportIssue)
        {
            lines.Append($"<h2>Terrain Vision camera files</h2><p>{Text(exportIssue)}</p>");
        }
        if (receipt.CheckpointResults is { } rows && receipt.Limits is { } limits)
        {
            lines.Append("<h2>Withheld checkpoints</h2>");
            if (receipt.CheckpointConversion is not null)
                lines.Append($"<p>Withheld NAVD88 PNEZD heights were converted to ellipsoid metres with the pinned GEOID18 grid. <a href='{OpenSfmProjectedCheckpointIntake.EvidenceFileName}'>Source reference and conversion evidence</a></p>");
            lines.Append($"<p>Horizontal limit {XY(limits.HorizontalMetres)} {xyUnit}. Absolute Up limit {Z(limits.UpMetres)} {zUnit}.</p>");
            if (receipt.PublicFixture)
                lines.Append("<p>The public fixture's control provenance is unspecified. These residuals test the workflow.</p>");
            lines.Append($"<table><thead><tr><th>Point</th><th>East ({xyUnit})</th><th>North ({xyUnit})</th><th>Up ({zUnit})</th><th>Horizontal ({xyUnit})</th><th>Result</th></tr></thead><tbody>");
            foreach (var row in rows)
            {
                string outcome = Within(row, limits) ? "Within limits" :
                    row.HorizontalErrorMetres is null ? row.Reason ?? row.Status : "Outside limits";
                lines.Append($"<tr><td>{Text(row.Id)}</td><td>{XY(row.ResidualEastMetres)}</td><td>{XY(row.ResidualNorthMetres)}</td><td>{Z(row.ResidualUpMetres)}</td><td>{XY(row.HorizontalErrorMetres)}</td><td>{Text(outcome)}</td></tr>");
            }
            lines.Append("</tbody></table><p><a href='checkpoint-results.json'>Checkpoint evidence JSON</a></p>");
        }
        return lines.Append("</html>").ToString();
    }

    private static string SessionParent(PhotogrammetryProject project) =>
        Path.Combine(Path.GetDirectoryName(project.Path)!, project.Name, "01_Initial");

    private static byte[] ReadBounded(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is 0 or > MaximumReviewBytes)
            throw new InvalidDataException("The Step 1 checkpoint or review document must be nonempty and at most 8 MiB.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
    }

    private static void WriteReceipt(string path, OpenSfmStep1Receipt receipt)
    {
        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(receipt, Json));
        File.Move(temporary, path, overwrite: true);
    }

    private sealed record CheckpointInput(string Crs, List<CheckpointPoint> Points);
    private sealed record CheckpointPoint(string Id, string Role, CheckpointPosition Position, CheckpointMark[]? Observations);
    private sealed record CheckpointPosition(double? Latitude, double? Longitude, double? Altitude);
    private sealed record CheckpointMark([property: JsonPropertyName("shot_id")] string ShotId, double[] Projection);
    private sealed record CheckpointOutput(int SchemaVersion, string CoordinateReferenceSystem, string ResidualUnits,
        int ExpectedCount, int ScoredCount, int UnscoredCount, string CheckpointInputSha256, string? FittingControlSha256,
        string ReconstructionSha256, OpenSfmCheckpointResult[] Checkpoints);
}
