using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wylas.Gnss.Core.Photogrammetry;

/// <summary>Verified settings and measured pixel sizes for the current dense revision.</summary>
public sealed record OpenSfmRasterPlanning(string? DenseRevision, int? EffectiveDenseImageSize,
    double? NativePixelSizeMetres, double? DeliveredPixelSizeMetres, string? RasterRevision,
    double? LastHistoricalNativePixelSizeMetres = null, int? LastHistoricalDenseImageSize = null)
{
    public string? LastHistoricalRasterRevision { get; init; }
}

public static partial class OpenSfmSurfaceSession
{
    private const string DensePlanningReceiptPath = "engine/" + OpenSfmDenseWorker.ReceiptName;
    private const string RasterPlanningReceiptPath = "engine/" + OpenSfmProductWorker.ReceiptFileName;

    /// <summary>Reads only receipt evidence. A later failed raster run does not erase measured spacing for the same dense input.</summary>
    public static async Task<OpenSfmRasterPlanning> ReadRasterPlanningAsync(PhotogrammetryProject project, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var current = await CurrentAsync(project, token, readRasters: false).ConfigureAwait(false);
        return await ReadRasterPlanningAsync(project, current, requireSameSparseLineage: false, token).ConfigureAwait(false);
    }

    private static async Task<OpenSfmRasterPlanning> ReadRasterPlanningAsync(PhotogrammetryProject project, Current current,
        bool requireSameSparseLineage, CancellationToken token)
    {
        string projectFolder = Path.GetDirectoryName(project.Path)!;
        string denseParent = OwnedFile(projectFolder, $"{project.Name}/02_Dense");
        string rasterParent = OwnedFile(projectFolder, $"{project.Name}/03_DSM_Ortho");
        string projectHash = await HashAsync(project.Path, token).ConfigureAwait(false);
        string? denseRevision = null;
        int? size = null;
        if (current.Dense is { } source && current.Status.Step2 is { } dense && dense.Receipt.ProjectSha256 == projectHash)
        {
            string revision = Path.GetFileName(dense.DirectoryPath);
            string owned = OwnedFile(denseParent, revision);
            var worker = await ReadDensePlanningReceiptAsync(owned, dense.Receipt, source.EngineSha256, token).ConfigureAwait(false);
            if (worker is { State: "review" })
            {
                denseRevision = revision;
                size = MeasuredImageSize(worker);
            }
        }

        var planning = new OpenSfmRasterPlanning(denseRevision, size, null, null, null);
        if (!Directory.Exists(rasterParent))
            return planning;

        foreach (string directory in Directory.EnumerateDirectories(rasterParent, "step3-*").OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            string revision = Path.GetFileName(directory);
            try
            {
                string surfacePath = OwnedFile(rasterParent, $"{revision}/{ReceiptName}");
                if (!File.Exists(surfacePath))
                    continue;
                var review = ReadJson<OpenSfmSurfaceReceipt>(surfacePath);
                if (review is not { SchemaVersion: 1, Stage: 3, State: OpenSfmSurfaceState.Review, ReportSha256: not null,
                    EngineReceiptRelativePath: RasterPlanningReceiptPath, Artifacts: { } products } ||
                    review.ProjectId != project.Id || review.ProjectSha256 != projectHash ||
                    !products.TryGetValue(RasterPlanningReceiptPath, out string? rasterHash))
                    continue;

                bool matchesCurrent = denseRevision == review.UpstreamRevision && current.Dense is { } selected &&
                    selected.ReviewSha256 == review.UpstreamReviewSha256 && selected.EngineSha256 == review.UpstreamEngineSha256;
                if (!matchesCurrent && (review.UpstreamRevision == denseRevision || planning.LastHistoricalNativePixelSizeMetres is not null))
                    continue;

                string workerPath = OwnedFile(rasterParent, $"{revision}/{RasterPlanningReceiptPath}");
                var raster = await ReadPlanningReceiptAsync<RasterPlanningReceipt>(workerPath, rasterHash, token).ConfigureAwait(false);
                if (raster is not { SchemaVersion: 1, State: "complete", Output: { } output } ||
                    raster.SourceDenseReceiptSha256 != review.UpstreamEngineSha256)
                    continue;

                // Older worker outputs recorded the native spacing only in the raster audit section.
                double? native = output.NativePixelSizeMetres ?? raster.Raster?.NativePixelSizeMetres;
                if (native is not double spacing || !double.IsFinite(spacing) || spacing <= 0 ||
                    output.PixelSizeMetres is not double delivered || !double.IsFinite(delivered) || delivered < spacing * (1 - 1e-9) ||
                    raster.Raster?.NativePixelSizeMetres is double audited && Math.Abs(audited - spacing) > spacing * 1e-9)
                    continue;

                if (matchesCurrent && (!requireSameSparseLineage || size is not null))
                    return planning with { NativePixelSizeMetres = spacing, DeliveredPixelSizeMetres = delivered, RasterRevision = revision };

                var historical = await ReadHistoricalDensePlanningAsync(denseParent, review,
                    requireSameSparseLineage ? current.Sparse : null, token).ConfigureAwait(false);
                if (historical is { State: "review" } &&
                    (!requireSameSparseLineage || MeasuredImageSize(historical) is not null))
                {
                    planning = planning with { LastHistoricalNativePixelSizeMetres = spacing,
                        LastHistoricalDenseImageSize = MeasuredImageSize(historical), LastHistoricalRasterRevision = revision };
                    if (denseRevision is null)
                        return planning;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                // Unreadable historical evidence cannot establish a spacing for this input.
            }
        }
        return planning;
    }

    private static int? MeasuredImageSize(DensePlanningReceipt worker) => worker.EffectiveMaximumImageSize is > 0
        ? worker.EffectiveMaximumImageSize : null;

    private static async Task<IReadOnlyList<OpenSfmDepthTimingObservation>> ReadDepthTimingsAsync(PhotogrammetryProject project,
        Current current, string[] registered, string[] omitted, CancellationToken token)
    {
        if (current.Sparse is not { } source || current.Status.Step1 is not { } step1 ||
            step1.Receipt.EngineReceiptSha256 != source.EngineSha256)
            return [];

        string parent = OwnedFile(Path.GetDirectoryName(project.Path)!, $"{project.Name}/02_Dense");
        if (!Directory.Exists(parent))
            return [];

        var observations = new Dictionary<(int Size, OpenSfmDenseResolution? Resolution), OpenSfmDepthTimingObservation>();
        foreach (string directory in Directory.EnumerateDirectories(parent, "step2-*").OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            string revision = Path.GetFileName(directory);
            try
            {
                string path = OwnedFile(parent, $"{revision}/{ReceiptName}");
                var receipt = ReadJson<OpenSfmSurfaceReceipt>(path);
                if (receipt is not { SchemaVersion: 1, Stage: 2, State: OpenSfmSurfaceState.Review, ReportSha256: not null,
                    Artifacts: { } artifacts } || receipt.ProjectId != project.Id || receipt.ProjectSha256 != step1.Receipt.ProjectSha256 ||
                    !MatchesSparseLineage(receipt, source) || !artifacts.TryGetValue(DensePlanningReceiptPath, out string? hash))
                    continue;

                var worker = await ReadDensePlanningReceiptAsync(directory, receipt, hash, token).ConfigureAwait(false);
                if (worker is not { Schema: 1, State: "review", PhotoRoster: { RegisteredImages: { } kept, OmittedImages: { } excluded } roster } ||
                    worker.SparseEngineReceiptSha256 != source.EngineSha256 || MeasuredImageSize(worker) is not int imageSize ||
                    roster.AdmittedCount != registered.Length + omitted.Length ||
                    !SameNames(registered, kept) || !SameNames(omitted, excluded))
                    continue;
                var key = (Size: imageSize, Resolution: worker.Settings?.SourceResolution);
                if (observations.ContainsKey(key))
                    continue;

                var depth = worker.Stages?.Where(item => item is { Stage: "compute_depthmaps" }).ToArray();
                if (depth is [{ ExitCode: 0, ElapsedSeconds: double seconds }] &&
                    seconds > 0 && seconds < TimeSpan.MaxValue.TotalSeconds)
                {
                    var elapsed = TimeSpan.FromSeconds(seconds);
                    if (elapsed > TimeSpan.Zero)
                        observations.Add(key, new(imageSize, elapsed, revision, key.Resolution));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                // A missing or unreadable run does not erase matching evidence from older runs.
            }
        }
        return observations.Values.OrderByDescending(observation => observation.DenseRevision, StringComparer.Ordinal).ToArray();
    }

    private static async Task<DensePlanningReceipt?> ReadHistoricalDensePlanningAsync(string parent, OpenSfmSurfaceReceipt raster,
        Source? requiredSparse, CancellationToken token)
    {
        string revision = raster.UpstreamRevision;
        if (string.IsNullOrWhiteSpace(revision) || !revision.StartsWith("step2-", StringComparison.Ordinal) || Path.GetFileName(revision) != revision)
            return null;
        string folder = OwnedFile(parent, revision);
        string path = OwnedFile(folder, ReceiptName);
        var receipt = await ReadPlanningReceiptAsync<OpenSfmSurfaceReceipt>(path, raster.UpstreamReviewSha256, token).ConfigureAwait(false);
        if (receipt is not { SchemaVersion: 1, Stage: 2, State: OpenSfmSurfaceState.Review, ReportSha256: not null } ||
            receipt.ProjectId != raster.ProjectId || receipt.ProjectSha256 != raster.ProjectSha256)
            return null;
        if (requiredSparse is { } source && !MatchesSparseLineage(receipt, source))
            return null;
        return await ReadDensePlanningReceiptAsync(folder, receipt, raster.UpstreamEngineSha256, token).ConfigureAwait(false);
    }

    private static bool MatchesSparseLineage(OpenSfmSurfaceReceipt receipt, Source source) =>
        receipt.UpstreamRevision == Path.GetFileName(source.DirectoryPath) && receipt.UpstreamReviewSha256 == source.ReviewSha256 &&
        receipt.UpstreamEngineSha256 == source.EngineSha256 && receipt.UpstreamSelectionSha256 == source.SelectionSha256;

    private static Task<DensePlanningReceipt?> ReadDensePlanningReceiptAsync(string directory, OpenSfmSurfaceReceipt receipt,
        string expectedHash, CancellationToken token)
    {
        if (receipt.EngineReceiptRelativePath != DensePlanningReceiptPath || receipt.Artifacts is not { } artifacts ||
            !artifacts.TryGetValue(DensePlanningReceiptPath, out string? denseHash) || denseHash != expectedHash)
            return Task.FromResult<DensePlanningReceipt?>(null);
        return ReadPlanningReceiptAsync<DensePlanningReceipt>(OwnedFile(directory, DensePlanningReceiptPath), expectedHash, token);
    }

    private static async Task<T?> ReadPlanningReceiptAsync<T>(string path, string expectedHash, CancellationToken token) where T : class
    {
        await using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > MaximumReceiptBytes ||
            Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)) != expectedHash)
            return null;
        file.Position = 0;
        return await JsonSerializer.DeserializeAsync<T>(file, Json, token).ConfigureAwait(false);
    }

    private sealed record DensePlanningReceipt(string? State, int? EffectiveMaximumImageSize, int Schema,
        string? SparseEngineReceiptSha256, OpenSfmDenseWorker.DensePhotoRoster? PhotoRoster, DenseTimingStage[]? Stages,
        DensePlanningSettings? Settings);
    private sealed record DensePlanningSettings(
        [property: JsonConverter(typeof(DensePlanningResolutionConverter))] OpenSfmDenseResolution? SourceResolution);

    private sealed class DensePlanningResolutionConverter : JsonConverter<OpenSfmDenseResolution?>
    {
        public DensePlanningResolutionConverter() { }

        public override OpenSfmDenseResolution? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
                return null;
            // Dense worker receipts store enum numbers. Other surface receipts retain their string-only enum contract.
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int code) &&
                Enum.IsDefined((OpenSfmDenseResolution)code))
                return (OpenSfmDenseResolution)code;
            if (reader.TokenType == JsonTokenType.String && reader.GetString() is string name &&
                Enum.TryParse(name, ignoreCase: true, out OpenSfmDenseResolution named) &&
                string.Equals(name, named.ToString(), StringComparison.OrdinalIgnoreCase) && Enum.IsDefined(named))
                return named;
            throw new JsonException("The dense worker receipt contains an unsupported source resolution.");
        }

        public override void Write(Utf8JsonWriter writer, OpenSfmDenseResolution? value, JsonSerializerOptions options)
        {
            if (value is { } resolution)
                writer.WriteNumberValue((int)resolution);
            else
                writer.WriteNullValue();
        }
    }

    private sealed record DenseTimingStage(string? Stage, double? ElapsedSeconds, int? ExitCode);
    private sealed record RasterPlanningReceipt(int SchemaVersion, string? State, string? SourceDenseReceiptSha256,
        RasterSpacing? Raster, RasterSpacing? Output);
    private sealed record RasterSpacing(double? NativePixelSizeMetres, double? PixelSizeMetres);
}
