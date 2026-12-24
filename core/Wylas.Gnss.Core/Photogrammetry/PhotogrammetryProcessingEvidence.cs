namespace Wylas.Gnss.Core.Photogrammetry;

public enum PhotogrammetryProcessingOutcome { Completed, ReviewRequired, Failed, Cancelled }

/// <summary>Timing and workload metadata emitted only after a terminal stage receipt is durably written.</summary>
public sealed record PhotogrammetryProcessingEvidence(Guid ProjectId, string RunId, int Stage,
    PhotogrammetryProcessingOutcome Outcome, DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc,
    int? ImageCount, int? WorkerLimit, double? AreaSquareMeters, string? AreaBasis, bool ReusedDepth)
{
    public long ElapsedMilliseconds => (long)(FinishedUtc - StartedUtc).TotalMilliseconds;

    internal static void Notify(Action<PhotogrammetryProcessingEvidence>? observer, Guid id, string directory, int stage,
        PhotogrammetryProcessingOutcome outcome, DateTimeOffset started, DateTimeOffset? finished,
        int? images, int? workers, double? area = null, string? areaBasis = null, bool reusedDepth = false)
    {
        if (observer is null || finished is not { } end || end <= started ||
            !Guid.TryParseExact(Path.GetFileName(directory).Split('-')[^1], "N", out var run))
            return;
        double? validArea = area is > 0 && double.IsFinite(area.Value) ? area : null;
        try
        {
            observer(new(id, run.ToString("N"), stage, outcome, started, end, images is > 0 ? images : null, workers,
                validArea, validArea.HasValue ? areaBasis : null, reusedDepth));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            // An accounting observer must not alter a committed photogrammetry outcome.
        }
    }
}
