using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

/// <summary>Withheld projected grid coordinates with NAVD88 / GEOID18 CONUS elevations.</summary>
public sealed record OpenSfmPnezdCheckpoints(string PnezdPath, string? ObservationsPath, int HorizontalEpsg,
    LinearUnit HorizontalUnit, LinearUnit HeightUnit);

internal static class OpenSfmProjectedCheckpointIntake
{
    internal const string SourceFileName = "checkpoint-source.pnezd";
    internal const string MarksFileName = "checkpoint-source-marks.json";
    internal const string EvidenceFileName = "checkpoint-conversion.json";
    private const string Nad83Geographic2D = "EPSG:6318";
    private const decimal Epoch = 2010.0m;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal sealed record Prepared(byte[] PointSource, byte[]? MarkSource, byte[] Normalized, byte[] Evidence);

    internal static async Task<Prepared> PrepareAsync(OpenSfmPnezdCheckpoints settings, RtkIntakeCriteria criteria,
        byte[] pointSource, byte[]? markSource, CancellationToken token)
    {
        if (criteria.CoordinateReference != RtkPhotoCoordinateReference.Nad83_2011 || criteria.CoordinateEpoch != Epoch)
            throw new InvalidDataException("GEOID18 checkpoints require Step 1 image coordinates declared as NAD83(2011) epoch 2010.0 ellipsoid heights.");
        CoordinateUnits.RequireKnown(settings.HorizontalUnit);
        CoordinateUnits.RequireKnown(settings.HeightUnit);

        using var input = new MemoryStream(pointSource, writable: false);
        var points = GnssProjectImports.ReadPnezdPoints(input, 10_000, token);
        var pointIds = points.Select(point => point.Name).ToHashSet(StringComparer.Ordinal);
        if (pointIds.Count != points.Count)
            throw new InvalidDataException("Withheld PNEZD checkpoint IDs must be unique.");
        var marks = ReadMarks(markSource, pointIds);

        var projected = await ProjectCoordinateTools.DefinePhotogrammetryOutputAsync(settings.HorizontalEpsg,
            RtkIntakeCriteria.Nad83Crs, token).ConfigureAwait(false);
        var native = points.Select(point => (
            CoordinateUnits.Convert(point.East, settings.HorizontalUnit, projected.NativeUnit),
            CoordinateUnits.Convert(point.North, settings.HorizontalUnit, projected.NativeUnit))).ToArray();
        var geographic = await ProjectCoordinateTools.TransformAsync(projected.Epsg, 6318, native, token).ConfigureAwait(false);
        await ProjectCoordinateTools.DefinePhotogrammetryOutputAsync(projected.Epsg, RtkIntakeCriteria.Nad83Crs,
            geographic.Select(point => ((double)point.East, (double)point.North)).ToArray(), token).ConfigureAwait(false);
        var source = new GlobalCoordinateConvention(
            new("EPSG:6349", "NAD83(2011)", Epoch, CoordinateHeightType.Orthometric,
                ProjectCoordinateTools.Geoid18ConusVerticalReference), GeographicAngleFormat.DecimalDegrees, settings.HeightUnit);
        var heights = points.Select((point, index) => new Geoid18HeightPoint(point.Name, (double)geographic[index].East,
            (double)geographic[index].North, point.Height)).ToArray();
        var converted = await ProjectCoordinateTools.ConvertGeoid18HeightsAsync(new(source, LinearUnit.Meter, heights), token)
            .ConfigureAwait(false);
        var normalized = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Crs = converted.Target.Reference.Crs,
            Points = converted.Points.Select(point => new
            {
                point.Id,
                Role = "checkpoint",
                Position = new { point.Latitude, point.Longitude, Altitude = point.OutputHeight },
                Observations = marks.GetValueOrDefault(point.Id) ?? []
            })
        }, Json);
        var evidence = JsonSerializer.SerializeToUtf8Bytes(new
        {
            SourcePnezdSha256 = Digest(pointSource),
            SourceObservationsSha256 = markSource is null ? null : Digest(markSource),
            NormalizedCheckpointsSha256 = Digest(normalized),
            SourceHorizontalCrs = projected,
            SourceHorizontalUnit = settings.HorizontalUnit,
            SourceHeightUnit = settings.HeightUnit,
            GeographicHorizontalCrs = Nad83Geographic2D,
            CoordinateEpoch = Epoch,
            GeographicHeightOperation = converted
        }, Json);
        return new(pointSource, markSource, normalized, evidence);
    }

    internal static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static Dictionary<string, Mark[]> ReadMarks(byte[]? input, HashSet<string> pointIds)
    {
        var lookup = new Dictionary<string, Mark[]>(StringComparer.Ordinal);
        if (input is null)
            return lookup;
        var document = JsonSerializer.Deserialize<MarkFile>(input, Json);
        if (document?.Points is null)
            throw new InvalidDataException("The mark file must contain a points array of checkpoint IDs and observations.");
        foreach (var point in document.Points)
        {
            if (point is not { Id: string id, Role: "checkpoint", Observations: not null } || !pointIds.Contains(id) ||
                !lookup.TryAdd(id, point.Observations))
                throw new InvalidDataException("Each mark entry needs a unique matching PNEZD ID, checkpoint role and observations array.");
        }
        return lookup;
    }

    private sealed record MarkFile(MarkedPoint?[] Points);
    private sealed record MarkedPoint(string Id, string Role, Mark[] Observations);
    private sealed record Mark([property: JsonPropertyName("shot_id")] string ShotId, double[] Projection);
}
