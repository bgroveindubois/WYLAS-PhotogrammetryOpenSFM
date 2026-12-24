using System.Text.Json;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed record OpenSfmDenseDetailPreset(string Name, int MaximumImageSize);

public enum OpenSfmDenseDetailBasis { Unavailable, PhotoGsd, MeasuredRasterProjection, MeasuredRaster }

/// <summary>Planning values for a proposed Step 2 image cap. Spacing is in metres per pixel.</summary>
public sealed record OpenSfmDenseDetailEstimate(int RequestedImageSize, int EffectiveImageSize,
    double? EstimatedNativeSpacingMetres, double? RelativePixelWork, double? RetainedPixelFraction, OpenSfmDenseDetailBasis Basis,
    int? MinimumEffectiveImageSize = null);

/// <summary>Recorded time of the depth-map command for one completed Step 2 revision.</summary>
public sealed record OpenSfmDepthTimingObservation(int EffectiveImageSize, TimeSpan Elapsed, string DenseRevision,
    OpenSfmDenseResolution? SourceResolution = null);

/// <summary>Original JPEG dimensions and current project evidence used to compare dense image settings.</summary>
public sealed class OpenSfmDenseDetailPlanning
{
    public const int DefaultImageSize = 2800;
    private const int FastImageSize = 1600;
    private readonly (int Width, int Height, int LongEdge)[] photos;

    public static IReadOnlyList<OpenSfmDenseDetailPreset> Presets { get; } = Array.AsReadOnly<OpenSfmDenseDetailPreset>(
        [new("Fast", FastImageSize), new("Balanced", 2000), new("Moderate", 2400), new("Detailed", DefaultImageSize), new("High", 3200)]);

    public int PhotoCount => photos.Length;
    public bool UsesRegisteredPhotos { get; }
    public int? MinimumPhotoLongEdge { get; }
    public int? MaximumPhotoLongEdge { get; }
    public double? PhotoGsdMetres { get; }
    public int? ReferenceImageSize { get; }
    public double? ReferenceNativeSpacingMetres { get; }
    public string? ReferenceRasterRevision { get; }
    public IReadOnlyList<OpenSfmDepthTimingObservation> DepthTimings { get; }
    public TimeSpan? ReferenceDepthTime => DepthTimings.FirstOrDefault()?.Elapsed;
    public int? ReferenceDepthImageSize => DepthTimings.FirstOrDefault()?.EffectiveImageSize;
    public string? ReferenceDepthRevision => DepthTimings.FirstOrDefault()?.DenseRevision;
    public string? EvidenceIssue { get; }

    internal OpenSfmDenseDetailPlanning(IEnumerable<(int Width, int Height)> dimensions, bool usesRegisteredPhotos,
        double? photoGsdMetres, int? referenceImageSize = null, double? referenceNativeSpacingMetres = null,
        string? referenceRasterRevision = null, string? evidenceIssue = null,
        IReadOnlyList<OpenSfmDepthTimingObservation>? depthTimings = null)
    {
        photos = dimensions.Where(photo => photo.Width > 0 && photo.Height > 0)
            .Select(photo => (photo.Width, photo.Height, Math.Max(photo.Width, photo.Height)))
            .OrderBy(photo => photo.Item3).ToArray();
        UsesRegisteredPhotos = usesRegisteredPhotos;
        MinimumPhotoLongEdge = photos.Length == 0 ? null : photos[0].LongEdge;
        MaximumPhotoLongEdge = photos.Length == 0 ? null : photos[^1].LongEdge;
        PhotoGsdMetres = PositiveFinite(photoGsdMetres);
        if (referenceImageSize is > 0 && PositiveFinite(referenceNativeSpacingMetres) is double spacing)
        {
            ReferenceImageSize = referenceImageSize;
            ReferenceNativeSpacingMetres = spacing;
            ReferenceRasterRevision = referenceRasterRevision;
        }
        DepthTimings = usesRegisteredPhotos && depthTimings is { Count: > 0 }
            ? Array.AsReadOnly(depthTimings.ToArray()) : [];
        EvidenceIssue = evidenceIssue;
    }

    /// <summary>Compares a proposed cap to Fast under the same workstation image limit.</summary>
    public OpenSfmDenseDetailEstimate Evaluate(int requestedImageSize, int? maximumGpuDimension = null)
    {
        int effective = EffectiveImageSize(requestedImageSize, maximumGpuDimension);
        if (photos.Length == 0)
            return new(requestedImageSize, effective, null, null, null, OpenSfmDenseDetailBasis.Unavailable);

        int fastEffective = Math.Min(FastImageSize, maximumGpuDimension ?? FastImageSize);
        double proposedPixels = ProjectedPixelCount(effective);
        double relativeWork = proposedPixels / ProjectedPixelCount(fastEffective);
        double retained = proposedPixels / ProjectedPixelCount(int.MaxValue);
        double scale = MedianLinearScale(effective);
        double? spacing = null;
        OpenSfmDenseDetailBasis basis = OpenSfmDenseDetailBasis.Unavailable;
        if (ReferenceImageSize is int referenceSize && ReferenceNativeSpacingMetres is double referenceSpacing)
        {
            bool equivalent = effective == referenceSize || MaximumPhotoLongEdge <= Math.Min(effective, referenceSize);
            spacing = equivalent ? referenceSpacing : PositiveFinite(referenceSpacing * (MedianLinearScale(referenceSize) / scale));
            basis = equivalent ? OpenSfmDenseDetailBasis.MeasuredRaster : OpenSfmDenseDetailBasis.MeasuredRasterProjection;
        }
        else if (PhotoGsdMetres is double gsd)
        {
            spacing = PositiveFinite(gsd / scale);
            basis = OpenSfmDenseDetailBasis.PhotoGsd;
        }
        return new(requestedImageSize, effective, spacing, relativeWork, retained,
            spacing is null ? OpenSfmDenseDetailBasis.Unavailable : basis);
    }

    /// <summary>Compares per-photo source scaling to the Fast preset under the same workstation image limit.</summary>
    public OpenSfmDenseDetailEstimate? EvaluateRelative(OpenSfmDenseResolution resolution, int? maximumGpuDimension = null)
    {
        if (photos.Length == 0)
            return null;
        int Cap(OpenSfmDenseResolution preset, int longEdge) => OpenSfmDenseSettings.SourceRelativeImageSize(preset, longEdge, maximumGpuDimension);
        var scales = photos.Select(photo => LinearScale(Cap(resolution, photo.LongEdge), photo.LongEdge)).ToArray();
        double proposedPixels = photos.Zip(scales, (photo, scale) => (double)photo.Width * photo.Height * scale * scale).Sum();
        double fastPixels = photos.Sum(photo =>
        {
            double scale = LinearScale(Cap(OpenSfmDenseResolution.Fast, photo.LongEdge), photo.LongEdge);
            return (double)photo.Width * photo.Height * scale * scale;
        });
        Array.Sort(scales);
        double medianScale = (scales[(scales.Length - 1) / 2] + scales[scales.Length / 2]) / 2;
        double? spacing = PositiveFinite(PhotoGsdMetres / medianScale);
        int longest = photos[^1].LongEdge;
        return new(OpenSfmDenseSettings.SourceRelativeImageSize(resolution, longest), Cap(resolution, longest), spacing,
            proposedPixels / fastPixels, proposedPixels / ProjectedPixelCount(int.MaxValue),
            spacing is null ? OpenSfmDenseDetailBasis.Unavailable : OpenSfmDenseDetailBasis.PhotoGsd,
            Cap(resolution, photos[0].LongEdge));
    }

    /// <summary>Returns the last measured depth-map time for the same registered photos and effective cap, when recorded.</summary>
    public TimeSpan? ObservedDepthTime(int requestedImageSize, int? maximumGpuDimension = null)
    {
        int effective = EffectiveImageSize(requestedImageSize, maximumGpuDimension);
        return FindDepthTime(effective, null);
    }

    public TimeSpan? ObservedSourceDepthTime(OpenSfmDenseResolution resolution, int effectiveImageSize) =>
        FindDepthTime(effectiveImageSize, resolution);

    private TimeSpan? FindDepthTime(int effectiveImageSize, OpenSfmDenseResolution? sourceResolution) =>
        DepthTimings.FirstOrDefault(observation => observation.EffectiveImageSize == effectiveImageSize &&
            observation.SourceResolution == sourceResolution)?.Elapsed;

    // Images are sorted by long edge, so their scaled-to-original linear ratios are in descending order.
    private double MedianLinearScale(int cap) =>
        (LinearScale(cap, photos[(photos.Length - 1) / 2].LongEdge) + LinearScale(cap, photos[photos.Length / 2].LongEdge)) / 2;

    private double ProjectedPixelCount(int cap) => photos.Sum(photo =>
    {
        double scale = LinearScale(cap, photo.LongEdge);
        return (double)photo.Width * photo.Height * scale * scale;
    });

    private static double LinearScale(int cap, int longEdge) => Math.Min(1, (double)cap / longEdge);

    private static double? PositiveFinite(double? value) => value is double number && double.IsFinite(number) && number > 0 ? number : null;

    private static int EffectiveImageSize(int requestedImageSize, int? maximumGpuDimension)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestedImageSize);
        if (maximumGpuDimension is int cap)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cap, nameof(maximumGpuDimension));
        return Math.Min(requestedImageSize, maximumGpuDimension ?? requestedImageSize);
    }
}

public static partial class OpenSfmSurfaceSession
{
    /// <summary>Loads photo dimensions, fingerprinted Step 1 GSD and completed raster and depth evidence from the same Step 1 ancestry.</summary>
    public static async Task<OpenSfmDenseDetailPlanning> ReadDenseDetailPlanningAsync(PhotogrammetryProject project,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
        var current = await CurrentAsync(project, token, readRasters: false).ConfigureAwait(false);
        var admitted = project.RtkIntake?.Photos.Where(photo => photo.Included).ToArray() ?? [];
        var omitted = new HashSet<string>(current.Status.Step1?.Receipt.UnregisteredImages ?? [], StringComparer.Ordinal);
        bool useRegistered = current.Sparse is not null && current.Status.Step1 is { } sparse &&
            admitted.Count(photo => !omitted.Contains(photo.ImageName)) == sparse.Receipt.CameraCount;
        if (current.SparseAcceptance?.Coverage?.ExcludedRegisteredImages is { } reviewed)
            omitted.UnionWith(reviewed);
        var selected = admitted.Where(photo => !useRegistered || !omitted.Contains(photo.ImageName)).ToArray();
        var dimensions = selected.Where(photo => photo.Metadata is not null).Select(photo => (photo.Metadata!.Width, photo.Metadata.Height)).ToArray();
        if (dimensions.Any(photo => photo.Width <= 0 || photo.Height <= 0) || dimensions.Length != selected.Length)
            return new(dimensions, useRegistered, null, evidenceIssue: "Some source photos have no valid JPEG dimensions.");

        double? photoGsd = null;
        OpenSfmRasterPlanning? baseline = null;
        IReadOnlyList<OpenSfmDepthTimingObservation>? timings = null;
        string? issue = null;
        if (useRegistered)
        {
            try { photoGsd = (await ReadGsdEvidenceAsync(project, current, token).ConfigureAwait(false))?.GsdMetres; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                issue = "Studio could not verify the Step 1 photo GSD.";
            }

            try { baseline = await ReadRasterPlanningAsync(project, current, requireSameSparseLineage: true, token).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                issue ??= "Studio could not verify a previous raster for this Step 1 revision.";
            }

            try
            {
                timings = await ReadDepthTimingsAsync(project, current, selected.Select(photo => photo.ImageName).ToArray(),
                    omitted.ToArray(), token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                issue ??= "Studio could not verify a previous depth-map timing for this Step 1 revision.";
            }
        }
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);

        return baseline is { NativePixelSizeMetres: not null, EffectiveDenseImageSize: not null }
            ? new(dimensions, useRegistered, photoGsd, baseline.EffectiveDenseImageSize, baseline.NativePixelSizeMetres,
                baseline.RasterRevision, issue, timings)
            : new(dimensions, useRegistered, photoGsd, baseline?.LastHistoricalDenseImageSize,
                baseline?.LastHistoricalNativePixelSizeMetres, baseline?.LastHistoricalRasterRevision, issue, timings);
    }
}
