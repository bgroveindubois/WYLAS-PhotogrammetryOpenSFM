using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wylas.Gnss.Core.Photogrammetry;

public enum PhotogrammetrySurfaceViewState { RawDepthSaved, CleanDepthSaved, UsefulDepth, NoUsefulDepth }

public sealed record PhotogrammetrySurfaceView(string ImageName, PhotogrammetrySurfaceViewState State, double? ValidFraction = null);

/// <summary>Native DSM validity for a fusion unit before the later raster post-processing.</summary>
public sealed record PhotogrammetrySurfaceRegion(int UnitId, long ValidCells, long TotalCells);

/// <summary>Completed workflow operations and optional observed in-operation work for the active surface step.</summary>
public sealed record PhotogrammetrySurfaceProgress(int Stage, string Operation, int CompletedOperations, int TotalOperations,
    int? CompletedItems = null, int? TotalItems = null, string? ItemUnit = null,
    IReadOnlyList<PhotogrammetrySurfaceView>? DepthViews = null, PhotogrammetrySurfaceRegion? Region = null,
    PhotogrammetryOrthoPreviewTile? OrthoTile = null, IReadOnlyList<PhotogrammetryDensePreviewPoint>? DenseSamples = null);

internal sealed partial class PhotogrammetrySurfaceTelemetry(int stage, IProgress<PhotogrammetrySurfaceProgress>? target)
{
    private readonly Dictionary<string, string> originalByView = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string[]> rawBatches = [];
    private readonly HashSet<int> rawFinished = [];
    private readonly HashSet<int> cleanFinished = [];
    private readonly HashSet<int> fusedUnits = [];
    private readonly HashSet<string> rawImages = new(StringComparer.Ordinal);
    private readonly HashSet<string> cleanImages = new(StringComparer.Ordinal);
    private HashSet<string> originalImages = new(StringComparer.Ordinal);
    private int? fusionUnits;
    private int current;
    private string operation = "Verifying accepted inputs";
    private int TotalOperations => stage == 2 ? 13 : 7;

    public bool Enabled => target is not null;

    public void Begin(int completed, string description)
    {
        current = completed;
        operation = description;
        Publish();
    }

    public void Complete() => Begin(TotalOperations, stage == 2 ? "Dense review ready" : "Raster review ready");

    public void Items(int completed, int total, string unit) => Publish(completed, total, unit);

    public void Preview(PhotogrammetryOrthoPreviewTile tile)
    {
        if (current == 3)
            Publish(fusedUnits.Count, fusionUnits, "fusion units", ortho: tile);
        else
            Publish(ortho: tile);
    }

    private void Publish(int? done = null, int? total = null, string? unit = null,
        IReadOnlyList<PhotogrammetrySurfaceView>? views = null, PhotogrammetrySurfaceRegion? region = null,
        PhotogrammetryOrthoPreviewTile? ortho = null, IReadOnlyList<PhotogrammetryDensePreviewPoint>? samples = null) =>
        target?.Report(new(stage, operation, current, TotalOperations, done, total, unit, views, region, ortho, samples));

    public void LoadViewMapping(string run, IReadOnlySet<string> registered)
    {
        if (!Enabled)
            return;
        try
        {
            using var source = File.OpenRead(Path.Combine(run, "undistorted", "undistorted_shot_ids.json"));
            using var mapping = JsonDocument.Parse(source, new JsonDocumentOptions { AllowDuplicateProperties = false });
            SetViewMapping(mapping.RootElement, registered);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            originalByView.Clear();
            originalImages.Clear();
        }
    }

    internal void SetViewMapping(JsonElement mapping, IReadOnlySet<string> registered)
    {
        originalByView.Clear();
        var mapped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var original in mapping.EnumerateObject())
        {
            if (!registered.Contains(original.Name) || original.Value.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var view in original.Value.EnumerateArray())
                if (view.ValueKind == JsonValueKind.String && view.GetString() is { Length: > 0 } name &&
                    name.IndexOfAny(['/', '\\', ':']) == -1 && name is not ("." or ".."))
                {
                    if (!originalByView.TryAdd(name, original.Name))
                        throw new InvalidOperationException("The live depth roster contains a repeated view identity.");
                    mapped.Add(original.Name);
                }
        }
        originalImages = mapped;
    }

    public void ObserveDepth(string run, string line)
    {
        string? message = Message(line);
        if (message is null)
            return;
        var start = RawBegin().Match(message);
        if (start.Success && Number(start.Groups[1], out int batch) && Number(start.Groups[2], out int size))
        {
            var names = start.Groups[3].Value.Split(", ", StringSplitOptions.RemoveEmptyEntries);
            if (names.Length == size && names.Distinct(StringComparer.Ordinal).Count() == size && names.All(originalByView.ContainsKey))
                rawBatches.TryAdd(batch, names);
            return;
        }
        var saved = RawSaved().Match(message);
        if (saved.Success && Number(saved.Groups[1], out batch) && Number(saved.Groups[2], out int count) &&
            rawBatches.TryGetValue(batch, out var batchViews) && count <= batchViews.Length && rawFinished.Add(batch))
        {
            var savedViews = count == batchViews.Length ? batchViews : batchViews.Where(view => DepthFileExists(run, view, "raw")).ToArray();
            if (savedViews.Length == count)
                ReportDepth(savedViews, rawImages, PhotogrammetrySurfaceViewState.RawDepthSaved);
            return;
        }
        if (message.StartsWith("[Memory] starting GPU cleaning batches:", StringComparison.Ordinal) && current == 5)
        {
            Begin(6, "Cleaning depth maps");
            return;
        }
        var cleaned = CleanSaved().Match(message);
        if (!cleaned.Success || !Number(cleaned.Groups[1], out batch) || !Number(cleaned.Groups[2], out count) ||
            !cleanFinished.Add(batch))
            return;
        // Clean batch numbers refer to the original cluster. Some batches have only a subset of the raw views.
        if (current == 5)
            Begin(6, "Cleaning depth maps");
        if (rawBatches.TryGetValue(batch, out batchViews))
        {
            var cleanViews = batchViews.Where(view => DepthFileExists(run, view, "clean")).ToArray();
            if (cleanViews.Length == count)
                ReportDepth(cleanViews, cleanImages, PhotogrammetrySurfaceViewState.CleanDepthSaved);
        }
    }

    private void ReportDepth(IEnumerable<string> derivatives, HashSet<string> alreadyShown, PhotogrammetrySurfaceViewState state)
    {
        var fresh = derivatives.Select(view => originalByView[view]).Where(alreadyShown.Add)
            .Select(name => new PhotogrammetrySurfaceView(name, state)).ToArray();
        if (fresh.Length > 0)
            Publish(alreadyShown.Count, originalImages.Count, "camera views", fresh);
    }

    public void ValidatedDepth(JsonElement data)
    {
        if (!Enabled || originalImages.Count == 0)
            return;
        var useful = new Dictionary<string, (long Valid, long Total)>(StringComparer.Ordinal);
        foreach (var view in data.GetProperty("validDepthViews").EnumerateArray())
        {
            if (view.GetProperty("shot").GetString() is not string derivative || !originalByView.TryGetValue(derivative, out string? original))
                continue;
            var previous = useful.GetValueOrDefault(original);
            useful[original] = (previous.Valid + view.GetProperty("validPixels").GetInt64(),
                previous.Total + view.GetProperty("pixels").GetInt64());
        }
        var result = originalImages.Order(StringComparer.Ordinal).Select(name => useful.TryGetValue(name, out var values)
            ? new PhotogrammetrySurfaceView(name, PhotogrammetrySurfaceViewState.UsefulDepth, (double)values.Valid / values.Total)
            : new PhotogrammetrySurfaceView(name, PhotogrammetrySurfaceViewState.NoUsefulDepth)).ToArray();
        Publish(originalImages.Count, originalImages.Count, "camera views checked", result);
    }

    public void ObserveFusion(string line, string? denseRun = null, string? geographicCrs = null)
    {
        string? message = Message(line);
        if (message is null)
            return;
        var total = FusionCount().Match(message);
        if (total.Success && Number(total.Groups[1], out int count) && count > 0)
        {
            fusionUnits = count;
            Items(fusedUnits.Count, count, "fusion units");
            return;
        }
        var completed = FusionDone().Match(message);
        if (completed.Success && Number(completed.Groups[1], out int unit) && fusionUnits is int known && unit < known && fusedUnits.Add(unit))
        {
            var samples = target is not null && denseRun is not null && geographicCrs is not null
                ? OpenSfmLiveDensePreview.ReadCompletedBatch(denseRun, unit, geographicCrs) : null;
            Publish(fusedUnits.Count, known, "fusion units", samples: samples);
            return;
        }
        var raster = RasterCells().Match(message);
        if (raster.Success && Number(raster.Groups[1], out unit) && fusionUnits is int expected && unit < expected &&
            long.TryParse(raster.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long valid) &&
            long.TryParse(raster.Groups[3].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long cells) &&
            cells > 0 && valid <= cells)
            Publish(fusedUnits.Count, expected, "fusion units", region: new(unit, valid, cells));
    }

    private static string? Message(string line)
    {
        int at = line.IndexOf(" INFO: ", StringComparison.Ordinal);
        return at < 0 || line.Length > 65536 ? null : line[(at + 7)..];
    }

    private static bool Number(Group group, out int number) =>
        int.TryParse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private static bool DepthFileExists(string run, string view, string kind)
    {
        try
        {
            return new FileInfo(Path.Combine(run, "undistorted", "depthmaps", $"{view}.{kind}.npz")) is
                { Exists: true, Length: > 0 };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    [GeneratedRegex(@"^Cluster (\d+) raw \((\d+) views\) on device \d+: (.+)$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex RawBegin();

    [GeneratedRegex(@"^Cluster (\d+): raw (\d+) views saved to disk$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex RawSaved();

    [GeneratedRegex(@"^Clean batch (\d+) done \((\d+) views\) on dev \d+, \d+/\d+ total$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex CleanSaved();

    [GeneratedRegex(@"^Fusion: (\d+) chunk\(s\)$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex FusionCount();

    [GeneratedRegex(@"^Fusion unit (\d+) complete$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex FusionDone();

    [GeneratedRegex(@"^Unit (\d+): DSM mesh raster, (\d+)/(\d+) valid cells$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex RasterCells();
}
