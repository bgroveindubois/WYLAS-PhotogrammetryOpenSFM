using System.Security.Cryptography;
using System.Text.Json;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed class PhotogrammetryGcpRematchInput
{
    internal byte[] Payload { get; }
    internal PhotogrammetryGroundControl Control { get; }
    public int Count { get; }
    public string MarksSha256 { get; }
    public string PreparationRevision { get; }
    public string Sha256 => Convert.ToHexStringLower(SHA256.HashData(Payload));

    private PhotogrammetryGcpRematchInput(byte[] payload, PhotogrammetryGroundControl control, int count,
        PhotogrammetryGcpSiteMeasurements measurements)
    {
        Payload = payload;
        Control = control;
        Count = count;
        MarksSha256 = measurements.GroundControlSha256;
        PreparationRevision = measurements.Step1Revision;
    }

    public static async Task<PhotogrammetryGcpRematchInput> PrepareAsync(PhotogrammetryProject project,
        PhotogrammetryGroundControl control, CancellationToken token = default)
    {
        var measured = await PhotogrammetryGcpSiteRegistration.MeasureAsync(project, control, token).ConfigureAwait(false);
        var points = measured.Points.Where(point => point.Measured.HasValue && !point.IsQcCheck).ToArray();
        if (FittingGeometryIssue(points.Select(point => (point.PointId.Name, point.Surveyed.X, point.Surveyed.Y)).ToArray()) is { } issue)
            throw new InvalidDataException(issue);

        var criteria = project.RtkIntake!.Criteria;
        int geographic = criteria.CoordinateReference == RtkPhotoCoordinateReference.Nad83_2011 ? 6318 : 4326;
        var ll = await ProjectCoordinateTools.TransformAsync(measured.Reference.HorizontalEpsg!.Value, geographic,
            points.Select(point => ((decimal)point.Surveyed.X, (decimal)point.Surveyed.Y)).ToArray(), token).ConfigureAwait(false);
        decimal[] elevations = points.Select(point => CoordinateUnits.Convert((decimal)point.Surveyed.Z, measured.HeightUnit, LinearUnit.Meter)).ToArray();
        string? geoidSha = null;
        if (measured.Reference.Geoid == ProjectGeoid.Geoid18Navd88)
        {
            var request = new GlobalCoordinateConvention(new("EPSG:6349", "NAD83(2011)", criteria.CoordinateEpoch,
                CoordinateHeightType.Orthometric, ProjectCoordinateTools.Geoid18ConusVerticalReference), GeographicAngleFormat.DecimalDegrees, measured.HeightUnit);
            var batch = await ProjectCoordinateTools.ConvertGeoid18HeightsAsync(new(request, LinearUnit.Meter,
                points.Select((point, i) => new Geoid18HeightPoint(point.PointId.Name, (double)ll[i].East,
                    (double)ll[i].North, (decimal)point.Surveyed.Z)).ToArray()), token).ConfigureAwait(false);
            elevations = batch.Points.Select(point => point.OutputHeight).ToArray();
            geoidSha = batch.GridSha256;
        }
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            crs = criteria.CoordinateCrs,
            provenance = new { measured.Step1Revision, measured.GroundControlSha256, measured.CalibrationSha256, geoidSha, criteria.CoordinateEpoch },
            points = points.Select((point, i) => new
            {
                id = point.PointId.Name, role = "gcp",
                position = new { latitude = ll[i].North, longitude = ll[i].East, altitude = elevations[i] },
                observations = point.Evidence.Select(mark => new
                {
                    shot_id = mark.ImageName,
                    projection = new[] { (mark.Pixel.X - mark.Width / 2d) / Math.Max(mark.Width, mark.Height),
                        (mark.Pixel.Y - mark.Height / 2d) / Math.Max(mark.Width, mark.Height) }
                })
            })
        });
        control.RequireCurrent(token);
        return new(payload, control, points.Length, measured);
    }

    /// <summary>Checks the declared GCP identities and horizontal distribution before attempting a fit.</summary>
    public static string? FittingGeometryIssue(IReadOnlyList<(string Name, double East, double North)> points)
    {
        if (points.Count < 3 || points.Select(point => point.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != points.Count)
            return "Mark at least three distinct, unflagged GCP IDs in two or more calibrated original photos each.";
        var origin = points[0];
        var baseline = points.Select(point => (East: point.East - origin.East, North: point.North - origin.North))
            .MaxBy(vector => double.Hypot(vector.East, vector.North));
        double length = double.Hypot(baseline.East, baseline.North);
        return length <= 1e-6 || points.All(point => Math.Abs((point.East - origin.East) * baseline.North -
                (point.North - origin.North) * baseline.East) <= 1e-6 * length * length)
            ? "Use fitting GCPs distributed across the block, with a noncollinear survey layout."
            : null;
    }

    internal void ValidateWithheld(byte[] bytes)
    {
        using var fit = JsonDocument.Parse(Payload);
        using var checkpoints = JsonDocument.Parse(bytes);
        static (double Lat, double Lon, double Alt) Position(JsonElement point)
        {
            var position = point.GetProperty("position");
            return (position.GetProperty("latitude").GetDouble(), position.GetProperty("longitude").GetDouble(),
                position.GetProperty("altitude").GetDouble());
        }
        static (string? Photo, double X, double Y) Mark(JsonElement item) => (item.GetProperty("shot_id").GetString(),
            item.GetProperty("projection")[0].GetDouble(), item.GetProperty("projection")[1].GetDouble());
        var controls = fit.RootElement.GetProperty("points").EnumerateArray().ToArray();
        var marks = controls.SelectMany(point => point.GetProperty("observations").EnumerateArray().Select(Mark)).ToLookup(mark => mark.Photo);
        foreach (var check in checkpoints.RootElement.GetProperty("points").EnumerateArray())
        {
            var p = Position(check);
            string? id = check.GetProperty("id").GetString();
            bool shared = controls.Any(control =>
            {
                var c = Position(control);
                return id?.Equals(control.GetProperty("id").GetString(), StringComparison.OrdinalIgnoreCase) == true ||
                    Math.Abs(c.Lat - p.Lat) <= 1e-7 && Math.Abs(c.Lon - p.Lon) <= 1e-7;
            });
            if (!shared && check.TryGetProperty("observations", out var observations))
                shared = observations.EnumerateArray().Select(Mark).Any(mark => marks[mark.Photo].Any(control =>
                    Math.Abs(mark.X - control.X) < 0.00025 && Math.Abs(mark.Y - control.Y) < 0.00025));
            if (shared)
                throw new InvalidDataException($"Withheld point {id} overlaps fitting control. Use independent targets for the rematch check.");
        }
    }
}
