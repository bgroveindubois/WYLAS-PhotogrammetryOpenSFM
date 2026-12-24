using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

/// <summary>Choose native spacing, a custom delivery spacing in metres, or a multiple of Step 1 GSD.</summary>
public sealed record OpenSfmProductSettings(double? PixelSizeMetres = null, OpenSfmResourceLimits? Resources = null,
    double? GsdMultiplier = null, bool MergeRasterTiles = true)
{
    public static OpenSfmProductSettings ProjectDefault { get; } = new(GsdMultiplier: 1);

    internal void Validate()
    {
        if (PixelSizeMetres is double spacing && (!double.IsFinite(spacing) || spacing <= 0))
            throw new ArgumentOutOfRangeException(nameof(PixelSizeMetres), "Enter a positive finite pixel size in metres.");
        if (GsdMultiplier is double multiplier && (!double.IsFinite(multiplier) || multiplier <= 0))
            throw new ArgumentOutOfRangeException(nameof(GsdMultiplier), "Enter a positive finite ground sampling distance multiplier.");
        if (PixelSizeMetres.HasValue && GsdMultiplier.HasValue)
            throw new ArgumentException("Choose either a GSD multiplier or a custom delivery pixel size.");
        Resources?.Validate();
    }

    internal double? ResolvePixelSize(OpenSfmRasterGsdEvidence? input)
    {
        if (GsdMultiplier is not double multiplier)
            return PixelSizeMetres;
        if (input is null)
            throw new InvalidDataException("The accepted Step 1 revision has no verified ground sampling distance. Choose native spacing or a custom pixel size in Define Step 3.");
        double spacing = input.GsdMetres * multiplier;
        if (!double.IsFinite(spacing) || spacing <= 0)
            throw new InvalidDataException("The GSD multiplier did not produce a positive finite raster pixel size.");
        return spacing;
    }
}

internal sealed record OpenSfmRasterGsdEvidence(double GsdMetres, string Step1Revision,
    string StatsSha256, string Step1EngineReceiptSha256);

public sealed record OpenSfmProductResult(string RunDirectory, string ReceiptPath, string? DsmPath, string? OrthomosaicPath,
    string HorizontalCrs, string HeightReference, int Width, int Height, double PixelSizeMetres,
    long ValidDsmCells, long ValidOrthomosaicCells, IReadOnlyDictionary<string, string> Products,
    double HorizontalMetresPerUnit = 1, LinearUnit HeightUnit = LinearUnit.Meter,
    ProjectGeoid Geoid = ProjectGeoid.NoneEllipsoidal, string? GeoidGridSha256 = null,
    double? NativePixelSizeMetres = null, double? RequestedPixelSizeMetres = null, bool NativeResolutionLimited = false,
    int RasterTileCount = 0);

/// <summary>Renders real surface-based rasters from a verified dense run in a separate revision.</summary>
public static class OpenSfmProductWorker
{
    public const string ReceiptFileName = "dsm-ortho-run.json";
    public const string DsmTileDirectory = "products/dsm-tiles";
    public const string OrthoTileDirectory = "products/ortho-tiles";
    private const string ValidationResource = "Wylas.Gnss.Core.Photogrammetry.OpenSfmProductValidation.py";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        WriteIndented = true
    };

    internal static async Task<OpenSfmProductResult> RunAsync(OpenSfmInitialRuntime runtime, string denseEngineDirectory,
        string runDirectory, OpenSfmProductSettings settings, IProgress<string>? progress = null,
        CancellationToken token = default, PhotogrammetrySurfaceTelemetry? telemetry = null, OpenSfmRasterGsdEvidence? gsd = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        double? requestedPixelSize = settings.ResolvePixelSize(gsd);
        bool allowNativeIfFiner = settings.GsdMultiplier.HasValue;
        string source = Path.GetFullPath(denseEngineDirectory);
        string run = Path.GetFullPath(runDirectory);
        if (Contains(source, run) || Contains(run, source))
            throw new ArgumentException("Choose a new raster revision outside the dense revision.", nameof(runDirectory));
        if (Directory.Exists(run) || File.Exists(run))
            throw new IOException($"Choose a fresh raster revision directory. {run}");

        await OpenSfmInitialWorker.WorkerSlot.WaitAsync(token).ConfigureAwait(false);
        try
        {
            progress?.Report("Verifying reusable dense artifacts");
            telemetry?.Begin(1, "Verifying reusable dense artifacts");
            runtime = await OpenSfmInitialWorker.VerifyRuntimeAsync(runtime, token).ConfigureAwait(false);
            string wheelSha = runtime.CanonicalTrialPackageDirectory is null
                ? OpenSfmInitialWorker.WheelSha256 : OpenSfmInitialWorker.CanonicalTrialWheelSha256;
            await using var sourceSeal = File.OpenRead(Path.Combine(source, OpenSfmDenseWorker.ReceiptName));
            string denseSha = Convert.ToHexStringLower(await SHA256.HashDataAsync(sourceSeal, token).ConfigureAwait(false));
            sourceSeal.Position = 0;
            using var sealedRecord = await JsonDocument.ParseAsync(sourceSeal, cancellationToken: token).ConfigureAwait(false);
            if (!sealedRecord.RootElement.TryGetProperty("runtimeWheelSha256", out var sourceWheel) ||
                sourceWheel.GetString() != wheelSha)
                throw new InvalidDataException("The raster runtime must match the verified dense revision.");
            var dense = await OpenSfmDenseWorker.VerifyAsync(source, token).ConfigureAwait(false);
            await using var grid = await OpenSfmDenseWorker.ResolveGridAsync(dense.Geoid, dense.GeographicCrs,
                dense.CoordinateEpoch, token).ConfigureAwait(false);
            if (grid?.Sha256 != dense.GeoidGridSha256)
                throw new InvalidDataException("The raster run must use the GEOID18 grid recorded for the accepted dense outputs.");
            string[] heightArguments = OpenSfmDenseWorker.HeightArguments(dense.HeightUnit, grid);

            Directory.CreateDirectory(run);
            using var marker = new FileStream(Path.Combine(run, "active-run.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            string logs = Directory.CreateDirectory(Path.Combine(run, "engine-logs")).FullName;
            string receipt = Path.Combine(run, ReceiptFileName);
            DateTimeOffset started = DateTimeOffset.UtcNow;
            var stages = new List<OpenSfmInitialWorker.StageRun>();
            var copied = new Dictionary<string, string>(StringComparer.Ordinal);
            string? effectiveConfigSha = null;
            async Task SaveReceiptAsync(string state, OpenSfmProductResult? output, string? error, RasterAudit? raster)
            {
                var record = new
                {
                    SchemaVersion = 1, state, StartedUtc = started, FinishedUtc = state == "running" ? (DateTimeOffset?)null : DateTimeOffset.UtcNow,
                    SourceDenseReceipt = dense.ReceiptPath, SourceDenseReceiptSha256 = denseSha,
                    OpenSfmInitialWorker.SourceCommit, RuntimeWheelSha256 = wheelSha,
                    dense.GeographicCrs, dense.HorizontalCrs, dense.HorizontalMetresPerUnit, dense.HeightReference, dense.HeightUnit,
                    dense.CoordinateEpoch, dense.Geoid, dense.GeoidGridSha256,
                    GeoidOffsetMetres = grid is null ? 0d : (double?)null, settings, stages, StagedInputs = copied,
                    EffectiveConfigSha256 = effectiveConfigSha, Step1GsdEvidence = gsd,
                    RequestedPixelSizeMetres = requestedPixelSize,
                    raster, output, error
                };
                string pending = receipt + ".tmp";
                await using (var file = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
                    await JsonSerializer.SerializeAsync(file, record, Json).ConfigureAwait(false);
                File.Move(pending, receipt, overwrite: true);
            }

            try
            {
                await SaveReceiptAsync("running", null, null, null).ConfigureAwait(false);
                progress?.Report("Staging retained undistorted views and clean depth maps");
                telemetry?.Begin(2, "Staging cleaned depths and undistorted images");
                var required = dense.Artifacts.Where(artifact => !dense.Products.ContainsKey(artifact.Key) &&
                    RequiredForRaster(artifact.Key.Replace('\\', '/'))).OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
                foreach (var artifact in required)
                {
                    token.ThrowIfCancellationRequested();
                    string relative = artifact.Key.Replace('\\', '/');
                    string from = SafePath(source, relative);
                    string to = SafePath(run, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    await using var input = File.OpenRead(from);
                    await using (var target = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        await input.CopyToAsync(target, token).ConfigureAwait(false);
                    string actual = await HashAsync(to, token).ConfigureAwait(false);
                    if (actual != artifact.Value)
                        throw new InvalidDataException($"A retained dense input changed while staging. {relative}");
                    copied.Add(relative, actual);
                    if (copied.Count % 8 == 0 || copied.Count == required.Length)
                        telemetry?.Items(copied.Count, required.Length, "verified artifacts");
                }
                if (!copied.ContainsKey("config.yaml"))
                    throw new InvalidDataException("The dense receipt has no verified engine configuration.");
                await WriteRasterConfigAsync(Path.Combine(run, "config.yaml"), settings.Resources, token).ConfigureAwait(false);
                effectiveConfigSha = await HashAsync(Path.Combine(run, "config.yaml"), token).ConfigureAwait(false);

                progress?.Report("Fusing the verified depths and baking the orthomosaic");
                telemetry?.Begin(3, "Fusing depths and rendering DSM and orthomosaic tiles");
                string[] fusionArguments = ["-s", "-B", "-c", OpenSfmInitialWorker.Launcher, runtime.CanonicalTrialPackageDirectory ?? "",
                    runtime.EntryPoint, "fuse_depthmaps", run];
                if (telemetry is not null)
                {
                    string wrapper = await OpenSfmOrthoPreview.PrepareFusionAsync(run, token).ConfigureAwait(false);
                    fusionArguments = [.. fusionArguments[..5], wrapper, runtime.EntryPoint, "fuse_depthmaps", run, dense.GeographicCrs];
                }
                stages.Add(await OpenSfmInitialWorker.RunProcessAsync(runtime, run, "raster-fusion",
                    fusionArguments, token, settings.Resources, telemetry is null ? null : ObserveFusion).ConfigureAwait(false));
                if (settings.MergeRasterTiles)
                {
                    progress?.Report("Merging DSM and orthomosaic in the resolved project reference");
                    telemetry?.Begin(4, "Merging DSM and orthomosaic tiles in the project reference");
                    stages.Add(await OpenSfmDenseWorker.RunToolAsync(runtime, run, "raster-merge",
                        ["raster-merge", dense.GeographicCrs, dense.HorizontalCrs], token, settings.Resources,
                        telemetry is null ? null : ObservePreview).ConfigureAwait(false));
                    progress?.Report("Verifying surface, coverage, and raster georeferencing");
                    telemetry?.Begin(5, "Verifying surface, raster coverage, and georeferencing");
                }
                else
                {
                    await OpenSfmDenseWorker.PrepareDenseToolAsync(run, token).ConfigureAwait(false);
                    progress?.Report("Projecting and validating individual DSM and orthomosaic tiles");
                    telemetry?.Begin(4, "Projecting and validating separate raster tiles");
                }
                string validator = Path.Combine(logs, "validate-rasters.py");
                using (var resource = typeof(OpenSfmProductWorker).Assembly.GetManifestResourceStream(ValidationResource) ??
                    throw new InvalidOperationException("The raster validator resource is missing."))
                await using (var destination = new FileStream(validator, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await resource.CopyToAsync(destination, token).ConfigureAwait(false);
                string productFolder = Path.Combine(run, "products");
                List<string> arguments = settings.MergeRasterTiles ? ["-I", "-B"] :
                    ["-s", "-B", "-c", OpenSfmInitialWorker.Launcher, runtime.CanonicalTrialPackageDirectory ?? ""];
                arguments.AddRange([validator, Path.Combine(run, "undistorted", "depthmaps"),
                    productFolder, dense.HorizontalCrs, "--geographic-crs", dense.GeographicCrs]);
                if (!settings.MergeRasterTiles)
                    arguments.Add("--tiles");
                arguments.AddRange(heightArguments);
                if (requestedPixelSize is double pixelSize)
                    arguments.AddRange(["--pixel-size", pixelSize.ToString("G17", CultureInfo.InvariantCulture)]);
                if (allowNativeIfFiner)
                    arguments.Add("--allow-native-if-finer");
                string? epoch = dense.CoordinateEpoch?.ToString(CultureInfo.InvariantCulture);
                if (epoch is not null)
                    arguments.AddRange(["--coordinate-epoch", epoch]);
                stages.Add(await OpenSfmInitialWorker.RunProcessAsync(runtime, run, settings.MergeRasterTiles ? "validate-rasters" : "export-raster-tiles",
                    arguments.ToArray(), token, settings.Resources,
                    !settings.MergeRasterTiles && telemetry is not null ? ObserveRasterTile : null).ConfigureAwait(false));
                if (!settings.MergeRasterTiles)
                    telemetry?.Begin(5, "Checking and sealing verified raster tiles");
                string auditPath = Path.Combine(productFolder, "raster-validation.json");
                RasterAudit raster = await ReadAuditAsync(auditPath, dense, epoch, heightArguments[1], requestedPixelSize,
                    allowNativeIfFiner, settings.MergeRasterTiles, token)
                    .ConfigureAwait(false);
                var products = new Dictionary<string, string>(StringComparer.Ordinal);
                const string mergedDsm = "products/dsm.tif";
                const string mergedOrtho = "products/ortho.tif";
                string[] outputPaths = settings.MergeRasterTiles ? [mergedDsm, mergedOrtho] : TileProducts(run, raster.RasterTileCount);
                foreach (string relative in outputPaths.Append("products/raster-validation.json"))
                    products.Add(relative, await HashAsync(SafePath(run, relative), token).ConfigureAwait(false));
                var result = new OpenSfmProductResult(run, receipt, settings.MergeRasterTiles ? SafePath(run, mergedDsm) : null,
                    settings.MergeRasterTiles ? SafePath(run, mergedOrtho) : null, raster.HorizontalCrs, raster.HeightReference, raster.Width,
                    raster.Height, raster.PixelSizeMetres, raster.ValidDsmCells, raster.ValidOrthomosaicCells, products,
                    dense.HorizontalMetresPerUnit, dense.HeightUnit, dense.Geoid, dense.GeoidGridSha256,
                    raster.NativePixelSizeMetres, raster.RequestedPixelSizeMetres, raster.NativeResolutionLimited, raster.RasterTileCount);
                token.ThrowIfCancellationRequested();
                await SaveReceiptAsync("complete", result, null, raster).ConfigureAwait(false);
                return result;

                void ObserveFusion(string line)
                {
                    telemetry?.ObserveFusion(line);
                    ObservePreview(line);
                }

                void ObservePreview(string line)
                {
                    if (OpenSfmOrthoPreview.ReadTile(run, line) is { } tile)
                        telemetry?.Preview(tile);
                }

                void ObserveRasterTile(string line)
                {
                    var match = Regex.Match(line, @"\AWYLAS_RASTER_TILE ([0-9]+)/([0-9]+) ", RegexOptions.CultureInvariant);
                    if (match.Success &&
                        int.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out int completed) &&
                        int.TryParse(match.Groups[2].Value, CultureInfo.InvariantCulture, out int total) &&
                        completed > 0 && completed <= total)
                        telemetry?.Items(completed, total, "tile pairs");
                }
            }
            catch (Exception error)
            {
                await SaveReceiptAsync(token.IsCancellationRequested ? "cancelled" : "failed", null, error.Message, null)
                    .ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            OpenSfmInitialWorker.WorkerSlot.Release();
        }
    }

    private static string[] TileProducts(string run, int expectedPairs)
    {
        string[] Names(string relative) => Directory.EnumerateFiles(SafePath(run, relative), "*.tif")
            .Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToArray();
        string[] dsm = Names(DsmTileDirectory);
        if (dsm.Length != expectedPairs || !dsm.SequenceEqual(Names(OrthoTileDirectory), StringComparer.Ordinal) ||
            dsm.Any(name => !Regex.IsMatch(name, @"\Atile-[0-9]{4,}\.tif\z", RegexOptions.CultureInvariant)))
            throw new InvalidDataException("The sealed DSM and orthomosaic tile sets do not match the raster verifier.");
        return dsm.SelectMany(name => new[] { $"{DsmTileDirectory}/{name}", $"{OrthoTileDirectory}/{name}" }).ToArray();
    }

    private static bool RequiredForRaster(string relative)
    {
        if (relative is "config.yaml" or "reference_lla.json" or "reconstruction.json" or "image_list.txt" or "camera_models.json")
            return true;
        if (!relative.StartsWith("undistorted/", StringComparison.Ordinal) ||
            relative.StartsWith("undistorted/point_cloud/", StringComparison.Ordinal))
            return false;
        var name = Path.GetFileName(relative);
        return name is not ("dsm.tif" or "ortho.tif" or "fused.ply" or "fused.las" or "fused.laz" or "mesh.ply") &&
            !name.EndsWith(".raw.npz", StringComparison.Ordinal) &&
            !name.StartsWith("fused_batch_", StringComparison.Ordinal) &&
            !name.StartsWith("mesh_batch_", StringComparison.Ordinal) &&
            !name.StartsWith("dsm_ortho_batch_", StringComparison.Ordinal);
    }

    private static async Task WriteRasterConfigAsync(string path, OpenSfmResourceLimits? resources, CancellationToken token)
    {
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["dsm_enabled"] = "true",
            ["dsm_save_cluster_tiles"] = "false",
            ["dense_crop_to_sfm_hull"] = "false",
            ["ortho_bake_dsm_occlusion"] = "true",
            ["dense_pointcloud_export_las"] = "false",
            ["dense_pointcloud_export_laz"] = "false",
            ["depthmap_fusion_mesh_enabled"] = "false"
        };
        if (resources is not null)
            overrides["processes"] = resources.CpuWorkers.ToString(CultureInfo.InvariantCulture);
        if (resources?.GpuOrthoCachePercent is { } cachePercent)
            overrides["depthmap_fusion_svo_bake_reuse_vram_fraction"] =
                (cachePercent / 100.0).ToString("G17", CultureInfo.InvariantCulture);
        var existing = await File.ReadAllLinesAsync(path, token).ConfigureAwait(false);
        var kept = existing.Where(line =>
        {
            var match = Regex.Match(line, @"^([a-z_0-9]+):");
            return !match.Success || !overrides.ContainsKey(match.Groups[1].Value);
        });
        await File.WriteAllLinesAsync(path, kept.Concat(overrides.Select(pair => $"{pair.Key}: {pair.Value}")), token)
            .ConfigureAwait(false);
    }

    private static async Task<RasterAudit> ReadAuditAsync(string path, OpenSfmDenseResult dense, string? epoch, string heightUnit,
        double? requestedPixelSize, bool allowNativeIfFiner, bool merged, CancellationToken token)
    {
        await using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > 64 * 1024)
            throw new InvalidDataException("The raster verifier produced an invalid receipt.");
        var audit = await JsonSerializer.DeserializeAsync<RasterAudit>(input, Json, token).ConfigureAwait(false);
        if (audit is null || audit.HorizontalCrs != dense.HorizontalCrs || audit.GeographicCrs != dense.GeographicCrs ||
            audit.CoordinateEpoch != epoch || audit.HeightReference != dense.HeightReference || audit.HeightUnit != heightUnit ||
            audit.GeoidGridSha256 != dense.GeoidGridSha256 || audit.HorizontalMetresPerUnit != dense.HorizontalMetresPerUnit ||
            audit.GeoidOffsetMetres != (dense.Geoid == ProjectGeoid.NoneEllipsoidal ? 0d : (double?)null) ||
            audit.Width < 1 || audit.Height < 1 || (merged ? audit.RasterTileCount != 0 : audit.RasterTileCount <= 0 || audit.TilePixelCount <= 0) ||
            !MatchesRasterResolution(audit.PixelSizeMetres, audit.NativePixelSizeMetres,
                audit.RequestedPixelSizeMetres, audit.NativeResolutionLimited, requestedPixelSize, allowNativeIfFiner) ||
            audit.ValidDsmCells < 1 || audit.ValidOrthomosaicCells < 1 ||
            !double.IsFinite(audit.MinDeliveredHeight) || !double.IsFinite(audit.MaxDeliveredHeight) ||
            audit.MaxDeliveredHeight < audit.MinDeliveredHeight ||
            audit.SharedValidCells < 1 || audit.SharedValidCells > Math.Min(audit.ValidDsmCells, audit.ValidOrthomosaicCells) ||
            Math.Max(audit.ValidDsmCells, audit.ValidOrthomosaicCells) > (merged ? (long)audit.Width * audit.Height : audit.TilePixelCount))
            throw new InvalidDataException("The raster verifier did not confirm aligned data coverage and coordinate reference.");
        return audit;
    }

    internal static bool MatchesRasterResolution(double actual, double native, double? recordedTarget,
        bool limited, double? requested, bool allowNativeIfFiner)
    {
        if (!double.IsFinite(actual) || actual <= 0 || !double.IsFinite(native) || native <= 0 || recordedTarget != requested)
            return false;
        double target = requested ?? native;
        bool limitsTarget = target < native * (1 - 1e-9);
        if (limited != limitsTarget || limitsTarget && !allowNativeIfFiner)
            return false;
        double expected = Math.Max(target, native);
        return Math.Abs(actual - expected) <= Math.Max(actual, expected) * 1e-9;
    }

    private static string SafePath(string parent, string relative)
    {
        string path = Path.GetFullPath(relative, parent);
        if (Path.IsPathRooted(relative) || !Contains(parent, path) || parent.Equals(path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Invalid relative artifact path. {relative}");
        return path;
    }

    private static bool Contains(string parent, string path)
    {
        string relative = Path.GetRelativePath(parent, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
    }

    private sealed record RasterAudit(int Width, int Height, double PixelSizeMetres, double NativePixelSizeMetres,
        double[] Geotransform, string HorizontalCrs, string GeographicCrs, string? CoordinateEpoch, string HeightReference,
        string HeightUnit, double HorizontalMetresPerUnit, string? GeoidGridSha256, double? GeoidOffsetMetres,
        double NoData, long ValidDsmCells, long ValidOrthomosaicCells, long SharedValidCells, double MinDeliveredHeight,
        double MaxDeliveredHeight, string GdalVersion, double? RequestedPixelSizeMetres, bool NativeResolutionLimited,
        int RasterTileCount = 0, long TilePixelCount = 0);
}
