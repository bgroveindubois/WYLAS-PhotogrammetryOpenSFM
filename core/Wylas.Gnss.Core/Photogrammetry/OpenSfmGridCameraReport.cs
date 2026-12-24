using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Formats.JobXml;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

internal static class OpenSfmGridCameraReport
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    internal static async Task<(string Csv, string Reference, LinearUnit HorizontalUnit)> WriteAsync(string folder,
        OpenSfmCalibrationReview.Review review, PhotogrammetryOutputReference output, CancellationToken token)
    {
        bool nad83 = review.CoordinateReferenceSystem == RtkIntakeCriteria.Nad83Crs;
        int epsg = output.HorizontalEpsg ?? AutomaticEpsg(review.EnuOrigin.Longitude, review.EnuOrigin.Latitude, nad83);
        var cameraPoints = review.Images.Select(row => row.CalibratedGeographic).ToArray();
        var grid = await ProjectCoordinateTools.DefinePhotogrammetryOutputAsync(epsg, review.CoordinateReferenceSystem,
            cameraPoints.Select(point => (point.Longitude, point.Latitude)).ToArray(), token).ConfigureAwait(false);
        var projection = await NcatStatePlane.ProjectAsync(nad83 ? 6318 : 4326, epsg,
            cameraPoints.Select(point => ((decimal)point.Longitude, (decimal)point.Latitude)).ToArray(), token).ConfigureAwait(false);
        bool orthometric = output.Geoid == ProjectGeoid.Geoid18Navd88;
        string heightReference = orthometric ? ProjectCoordinateTools.Geoid18ConusVerticalReference : "Ellipsoid height";
        Geoid18HeightBatch? conversion = null;
        if (orthometric)
        {
            var source = new GlobalCoordinateConvention(new(review.CoordinateReferenceSystem, "NAD83(2011)",
                review.CoordinateEpoch, CoordinateHeightType.Ellipsoidal, null), GeographicAngleFormat.DecimalDegrees, LinearUnit.Meter);
            var values = cameraPoints.Select((point, i) => new Geoid18HeightPoint(review.Images[i].Image,
                point.Longitude, point.Latitude, (decimal)point.EllipsoidMetres)).ToArray();
            conversion = await ProjectCoordinateTools.ConvertGeoid18HeightsAsync(new(source, output.HeightUnit, values), token)
                .ConfigureAwait(false);
        }

        string csv = Path.Combine(folder, OpenSfmCalibrationReview.GridCameraCsvArtifactName);
        await using (var file = new FileStream(csv, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        await using (var writer = new StreamWriter(file))
        {
            await writer.WriteLineAsync("image,easting,northing,height,horizontal_crs,horizontal_unit,height_reference,height_unit,source_ellipsoid_h_m,geoid_undulation_m");
            for (int i = 0; i < cameraPoints.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                decimal h = (decimal)cameraPoints[i].EllipsoidMetres;
                decimal z = conversion?.Points[i].OutputHeight ?? CoordinateUnits.Convert(h, LinearUnit.Meter, output.HeightUnit);
                var (east, north) = projection.Coordinates[i];
                await writer.WriteLineAsync(FormattableString.Invariant($"{JobExchange.Csv(review.Images[i].Image)},{east},{north},{z},EPSG:{epsg},{Unit(grid.NativeUnit)},{heightReference},{Unit(output.HeightUnit)},{h},{conversion?.Points[i].GeoidUndulationMetres ?? 0m}"));
            }
        }
        string csvHash = await OpenSfmSurfaceSession.HashAsync(csv, token).ConfigureAwait(false);
        string reference = Path.Combine(folder, OpenSfmCalibrationReview.GridCameraReferenceArtifactName);
        var receipt = new
        {
            SchemaVersion = 1, SourceGeographicCrs = review.CoordinateReferenceSystem, review.CoordinateEpoch,
            HorizontalCrs = $"EPSG:{epsg}", grid.Name, HorizontalUnit = Unit(grid.NativeUnit),
            HeightUnit = Unit(output.HeightUnit), HeightReference = heightReference, GridScale = true,
            HeightOperation = orthometric ? "H = h − N" : "Ellipsoid height with unit conversion only",
            HorizontalProvider = projection.Evidence?.Provider ?? "GDAL/PROJ",
            Ncat = projection.Evidence,
            GeoidGrid = conversion?.Grid, GeoidGridSha256 = conversion?.GridSha256,
            GeoidPipeline = conversion?.Pipeline, GeoidEngineVersion = conversion?.EngineVersion,
            RowCount = cameraPoints.Length, CameraCsvSha256 = csvHash
        };
        await using (var file = new FileStream(reference, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await JsonSerializer.SerializeAsync(file, receipt, Json, token).ConfigureAwait(false);
        return (csvHash, await OpenSfmSurfaceSession.HashAsync(reference, token).ConfigureAwait(false), grid.NativeUnit);
    }

    internal static int AutomaticEpsg(double longitude, double latitude, bool nad83)
    {
        int zone = Math.Clamp((int)Math.Floor((longitude + 180) / 6) + 1, 1, 60);
        if (!nad83)
            return (latitude >= 0 ? 32600 : 32700) + zone;
        if (latitude < 0 || zone is > 19 and < 59)
            throw new InvalidDataException("Choose a supported NAD83(2011) grid for this location.");
        return zone >= 59 ? 6328 + zone - 59 : 6329 + zone;
    }

    private static string Unit(LinearUnit unit) => unit switch
    {
        LinearUnit.Meter => "m",
        LinearUnit.InternationalFoot => "ft",
        LinearUnit.UsSurveyFoot => "ftUS",
        _ => throw new InvalidDataException("Unsupported height or grid unit.")
    };
}
