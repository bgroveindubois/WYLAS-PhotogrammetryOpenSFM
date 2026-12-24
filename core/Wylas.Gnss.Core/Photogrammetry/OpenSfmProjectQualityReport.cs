using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

/// <summary>Renders the project-facing PDF from a saved sparse revision without running the solver.</summary>
public static class OpenSfmProjectQualityReport
{
    public const string FileName = "studio-quality-report.pdf";
    private const string Template = "Wylas.Gnss.Core.Photogrammetry.OpenSfmProjectQualityPdf.py";
    private const string GridFile = "engine/project-camera-centres.csv";
    private const string GridReferenceFile = "engine/project-camera-reference.json";
    private const string StatsFile = "engine/stats/stats.json";
    private const string FittingControlFile = "ground_control_points.json";
    private const string RecordFile = "quality-report.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        WriteIndented = true
    };

    public static bool CanRender(PhotogrammetryProject project, OpenSfmStep1Session review) =>
        project.OutputReference is not null && review.Receipt is
        {
            PublicFixture: false, ReportSha256: not null, EngineReceiptSha256: not null,
            GridCameraCsvSha256: not null, GridCameraReferenceSha256: not null,
            State: not (OpenSfmStep1State.Stale or OpenSfmStep1State.Running)
        } && review.Receipt.ProjectId == project.Id;

    public static async Task<string> RenderAsync(PhotogrammetryProject project, OpenSfmStep1Session review,
        OpenSfmInitialRuntime runtime, CancellationToken token = default)
    {
        if (!CanRender(project, review))
            throw new InvalidOperationException("Open a current Step 1 review with verified project-grid camera coordinates.");
        await RequireCurrentAsync(project, review, token).ConfigureAwait(false);
        var receipt = review.Receipt;
        await review.VerifyReviewAsync(token).ConfigureAwait(false);
        string run = review.DirectoryPath;
        await using var engineFile = OpenInput(run, "engine/initial-run.json");
        await using var referenceFile = OpenInput(run, GridReferenceFile);
        await using var cameraFile = OpenInput(run, GridFile);
        await using var statsFile = OpenInput(run, StatsFile);
        await ConfirmHashAsync(engineFile, receipt.EngineReceiptSha256!, token).ConfigureAwait(false);
        await ConfirmHashAsync(referenceFile, receipt.GridCameraReferenceSha256!, token).ConfigureAwait(false);
        await ConfirmHashAsync(cameraFile, receipt.GridCameraCsvSha256!, token).ConfigureAwait(false);
        using var engine = await JsonDocument.ParseAsync(engineFile, cancellationToken: token).ConfigureAwait(false);
        var engineReceipt = engine.RootElement;
        if (engineReceipt.GetProperty("mode").GetString() != "rtk" || engineReceipt.GetProperty("state").GetString() != "review" ||
            engineReceipt.GetProperty("projectId").GetGuid() != project.Id)
            throw new InvalidDataException("The engine evidence is not a corresponding RTK review.");
        string statsSha = engineReceipt.GetProperty("artifacts").GetProperty("stats/stats.json").GetString()!;
        await ConfirmHashAsync(statsFile, statsSha, token).ConfigureAwait(false);
        await VerifyFittingControlAsync(run, receipt, engineReceipt, token).ConfigureAwait(false);
        bool nativeGroundControl;
        using (var stats = await JsonDocument.ParseAsync(statsFile, cancellationToken: token).ConfigureAwait(false))
        {
            var summary = stats.RootElement.GetProperty("reconstruction_statistics");
            nativeGroundControl = summary.GetProperty("has_gcp").GetBoolean();
            if ((nativeGroundControl && receipt.FittingGcpCount == 0) ||
                summary.GetProperty("initial_shots_count").GetInt32() != receipt.ExpectedCameraCount ||
                summary.GetProperty("reconstructed_shots_count").GetInt32() != receipt.CameraCount ||
                summary.GetProperty("reconstructed_points_count").GetInt32() != receipt.SparsePointCount)
                throw new InvalidDataException("The engine statistics differ from the saved camera review.");
        }

        using var reference = await JsonDocument.ParseAsync(referenceFile, cancellationToken: token).ConfigureAwait(false);
        var grid = reference.RootElement;
        string epsg = ReadText(grid, "horizontalCrs");
        var output = project.OutputReference!;
        string grade = output.Geoid == ProjectGeoid.Geoid18Navd88 ? ProjectCoordinateTools.Geoid18ConusVerticalReference : "Ellipsoid height";
        var horizontalUnit = ParseUnit(ReadText(grid, "horizontalUnit"));
        var heightUnit = ParseUnit(ReadText(grid, "heightUnit"));
        if (output.HorizontalEpsg is int selected && epsg != $"EPSG:{selected.ToString(CultureInfo.InvariantCulture)}" ||
            grade != ReadText(grid, "heightReference") || heightUnit != output.HeightUnit ||
            grid.GetProperty("rowCount").GetInt32() != receipt.CameraCount ||
            ReadText(grid, "cameraCsvSha256") != receipt.GridCameraCsvSha256 ||
            ReadText(grid, "sourceGeographicCrs") != project.RtkIntake?.Criteria.CoordinateCrs)
            throw new InvalidDataException("The project-grid camera evidence does not match the saved reference.");

        var fitLimits = OpenSfmSurfaceSession.CameraFitLimits(receipt);
        IReadOnlyList<OpenSfmCameraReviewRow> cameraReview = receipt.CalibrationReviewSha256 is null ? [] :
            await OpenSfmSurfaceSession.ReadCameraReviewAsync(project, review, token).ConfigureAwait(false);
        var fitReview = cameraReview.Where(row => row.Registered && (!row.DefaultIncluded || !row.Included))
            .Select(row => new
            {
                row.ImageName, row.HorizontalResidualMetres, row.UpResidualMetres, row.Included,
                Warning = OpenSfmSurfaceSession.CameraFitWarning(row.HorizontalResidualMetres, row.UpResidualMetres, fitLimits)
            }).ToArray();

        await using var template = typeof(OpenSfmProjectQualityReport).Assembly.GetManifestResourceStream(Template)
            ?? throw new InvalidOperationException("The Studio quality report template is unavailable.");
        using var scriptBuffer = new MemoryStream();
        await template.CopyToAsync(scriptBuffer, token).ConfigureAwait(false);
        byte[] script = scriptBuffer.ToArray();
        var input = new
        {
            ProjectName = project.Name,
            HorizontalReference = $"{ReadText(grid, "name")} ({epsg})",
            HeightReference = grade,
            HorizontalUnit = UnitLabel(horizontalUnit),
            HeightUnit = UnitLabel(heightUnit),
            HorizontalMetresPerUnit = CoordinateUnits.Convert(1, horizontalUnit, LinearUnit.Meter),
            HeightMetresPerUnit = CoordinateUnits.Convert(1, heightUnit, LinearUnit.Meter),
            ImageReference = project.RtkIntake!.Criteria.CoordinateDescription,
            SolverImageReference = project.RtkIntake.Criteria.CanonicalCoordinateDescription,
            PhotoAdmissionLimits = new
            {
                project.RtkIntake.Criteria.MaximumHorizontalSigmaMetres, project.RtkIntake.Criteria.MaximumVerticalSigmaMetres
            },
            receipt.CoordinateEpoch,
            State = receipt.State.ToString(),
            receipt.CameraCount, receipt.ExpectedCameraCount, receipt.SparsePointCount, receipt.MeanReprojectionErrorPixels,
            UnregisteredImages = receipt.UnregisteredImages ?? [],
            receipt.Calibration,
            CameraFitLimits = cameraReview.Count > 0 ? new { fitLimits.HorizontalMetres, fitLimits.UpMetres } : null,
            CameraFitReview = fitReview,
            CameraPositionsLocked = receipt.ExactCameraPositionTrial,
            CheckpointResults = receipt.CheckpointResults ?? [],
            CheckpointLimits = receipt.Limits is { } limits ? new { limits.HorizontalMetres, limits.UpMetres } : null,
            FittedGcpCount = receipt.FittingGcpCount,
            FittingControl = receipt.FittingGcpCount > 0 ? new
            {
                receipt.FittingSourceRevision, receipt.FittingGcpSha256, receipt.FittingMarksSha256, NativeGroundControl = nativeGroundControl
            } : null,
            WithheldCheckpointCount = receipt.CheckpointCount,
            receipt.StartedUtc, receipt.FinishedUtc,
            WallSeconds = receipt.FinishedUtc is { } end ? (end - receipt.StartedUtc).TotalSeconds : (double?)null,
            StageTimes = engineReceipt.GetProperty("stages").EnumerateArray().Select(stage => new
            {
                Label = ReadText(stage, "stage").Replace('_', ' '),
                Seconds = stage.GetProperty("elapsedSeconds").GetDouble()
            }).ToArray(),
            Evidence = new { receipt.ProjectSha256, receipt.ReportSha256, receipt.EngineReceiptSha256, receipt.GridCameraCsvSha256,
                receipt.GridCameraReferenceSha256, StatsSha256 = statsSha, TemplateSha256 = Digest(script) }
        };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(input, Json);
        string sourceSha = Digest(bytes);
        string root = Path.Combine(run, "studio-quality");
        string resultFolder = Path.Combine(root, sourceSha);

        await OpenSfmInitialWorker.WorkerSlot.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(resultFolder))
                return await VerifyCachedAsync(resultFolder, sourceSha, token).ConfigureAwait(false);
            var verified = await OpenSfmInitialWorker.VerifyRuntimeAsync(runtime, token).ConfigureAwait(false);
            string stage = Path.Combine(root, $"render-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(stage, "engine-logs"));
            string inputPath = Path.Combine(stage, "quality-input.json");
            string scriptPath = Path.Combine(stage, "quality-report.py");
            string pending = Path.Combine(stage, FileName);
            await File.WriteAllBytesAsync(inputPath, bytes, token).ConfigureAwait(false);
            await File.WriteAllBytesAsync(scriptPath, script, token).ConfigureAwait(false);
            await OpenSfmInitialWorker.RunProcessAsync(verified, stage, "studio-project-quality-report",
                ["-I", "-B", scriptPath, inputPath, Path.Combine(run, StatsFile), Path.Combine(run, GridFile), pending],
                token).ConfigureAwait(false);
            string pdfSha;
            await using (var file = File.OpenRead(pending))
            {
                byte[] header = new byte[5];
                await file.ReadExactlyAsync(header, token).ConfigureAwait(false);
                if (!header.AsSpan().SequenceEqual("%PDF-"u8))
                    throw new InvalidDataException("Studio did not write a valid quality PDF.");
                file.Position = 0;
                pdfSha = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
            }
            await File.WriteAllBytesAsync(Path.Combine(stage, RecordFile),
                JsonSerializer.SerializeToUtf8Bytes(new ProducedReport(sourceSha, pdfSha), Json), token).ConfigureAwait(false);
            await RequireCurrentAsync(project, review, token).ConfigureAwait(false);
            try { Directory.Move(stage, resultFolder); }
            catch (IOException) when (Directory.Exists(resultFolder)) { }
            return await VerifyCachedAsync(resultFolder, sourceSha, token).ConfigureAwait(false);
        }
        finally { OpenSfmInitialWorker.WorkerSlot.Release(); }
    }

    private static async Task VerifyFittingControlAsync(string run, OpenSfmStep1Receipt receipt, JsonElement engine,
        CancellationToken token)
    {
        string? engineHash = engine.TryGetProperty("inputs", out var inputs) &&
            inputs.TryGetProperty(FittingControlFile, out var control) && control.ValueKind == JsonValueKind.String
            ? control.GetString() : null;
        if (receipt.FittingGcpCount == 0 && receipt.FittingGcpSha256 is null && receipt.FittingMarksSha256 is null &&
            receipt.FittingSourceRevision is null && engineHash is null)
            return;
        if (receipt.FittingGcpCount < 3 || receipt.FittingGcpSha256 is not { Length: 64 } expected ||
            engineHash != expected || receipt.FittingMarksSha256 is not { Length: 64 } ||
            string.IsNullOrWhiteSpace(receipt.FittingSourceRevision))
            throw new InvalidDataException("The engine and Step 1 review disagree about the fitting ground-control evidence.");

        await using var fitting = OpenInput(run, $"engine/{FittingControlFile}");
        if (fitting.Length is 0 or > 1024 * 1024)
            throw new InvalidDataException("The fitting ground-control evidence has an invalid size.");
        await ConfirmHashAsync(fitting, expected, token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(fitting, cancellationToken: token).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("points", out var points) || points.GetArrayLength() != receipt.FittingGcpCount ||
            !document.RootElement.TryGetProperty("provenance", out var provenance) ||
            !provenance.TryGetProperty("Step1Revision", out var source) || source.GetString() != receipt.FittingSourceRevision ||
            !provenance.TryGetProperty("GroundControlSha256", out var marks) || marks.GetString() != receipt.FittingMarksSha256)
            throw new InvalidDataException("The fitting ground-control count or provenance differs from the saved Step 1 review.");
    }

    private static async Task RequireCurrentAsync(PhotogrammetryProject project, OpenSfmStep1Session review, CancellationToken token)
    {
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
        var latest = await OpenSfmStep1Session.LatestAsync(project, token).ConfigureAwait(false);
        if (latest is null || !CanRender(project, latest) || latest.Receipt.ReportSha256 != review.Receipt.ReportSha256 ||
            latest.Receipt.EngineReceiptSha256 != review.Receipt.EngineReceiptSha256 ||
            latest.Receipt.FittingGcpCount != review.Receipt.FittingGcpCount || latest.Receipt.FittingGcpSha256 != review.Receipt.FittingGcpSha256 ||
            latest.Receipt.FittingMarksSha256 != review.Receipt.FittingMarksSha256 || latest.Receipt.FittingSourceRevision != review.Receipt.FittingSourceRevision ||
            !string.Equals(latest.DirectoryPath, review.DirectoryPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Open the current Step 1 results to generate the project quality report.");
    }

    private static async Task<string> VerifyCachedAsync(string folder, string sourceSha, CancellationToken token)
    {
        await using var data = OpenInput(folder, RecordFile);
        var receipt = await JsonSerializer.DeserializeAsync<ProducedReport>(data, Json, token).ConfigureAwait(false);
        string pdf = OpenSfmSurfaceSession.OwnedFile(folder, FileName);
        if (receipt?.SourceSha256 != sourceSha || await OpenSfmSurfaceSession.HashAsync(pdf, token).ConfigureAwait(false) != receipt.PdfSha256)
            throw new InvalidDataException("The saved Studio quality PDF differs from its report receipt.");
        return pdf;
    }

    private static FileStream OpenInput(string folder, string relative) =>
        new(OpenSfmSurfaceSession.OwnedFile(folder, relative), FileMode.Open, FileAccess.Read, FileShare.Read);

    private static async Task ConfirmHashAsync(FileStream file, string expected, CancellationToken token)
    {
        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)) != expected)
            throw new InvalidDataException($"Saved report evidence changed. {Path.GetFileName(file.Name)}");
        file.Position = 0;
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string ReadText(JsonElement row, string name) => row.GetProperty(name).GetString() ??
        throw new InvalidDataException($"The report evidence is missing {name}.");

    private static LinearUnit ParseUnit(string unit) => unit switch
    {
        "m" => LinearUnit.Meter,
        "ft" => LinearUnit.InternationalFoot,
        "ftUS" => LinearUnit.UsSurveyFoot,
        _ => throw new InvalidDataException("The report references an unsupported project unit.")
    };

    private static string UnitLabel(LinearUnit unit) => unit switch
    {
        LinearUnit.Meter => "m",
        LinearUnit.InternationalFoot => "ft",
        LinearUnit.UsSurveyFoot => "ftUS",
        _ => throw new InvalidDataException("The report references an unsupported project unit.")
    };

    private sealed record ProducedReport(string SourceSha256, string PdfSha256);
}
