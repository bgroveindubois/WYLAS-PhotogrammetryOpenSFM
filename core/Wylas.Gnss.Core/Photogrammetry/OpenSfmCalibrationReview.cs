using System.Globalization;
using System.Text.Json;
using Wylas.Gnss.Core.Drone;
using Wylas.Gnss.Core.Formats.JobXml;
using Wylas.Gnss.Core.Processing;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed record OpenSfmCalibrationSummary(int CameraCount, int CameraModelCount, double HorizontalRmsMetres,
    double UpRmsMetres, double MeanEastMetres, double MeanNorthMetres, double MeanUpMetres,
    double MaximumHorizontalMetres, double MaximumAbsoluteUpMetres, double? MaximumFocalChangePercent);

internal static class OpenSfmCalibrationReview
{
    internal const string ArtifactName = "calibration-review.json";
    internal const string GeographicCameraCsvArtifactName = "calibrated-cameras.csv";
    internal const string GridCameraCsvArtifactName = "project-camera-centres.csv";
    internal const string GridCameraReferenceArtifactName = "project-camera-reference.json";
    private const double MajorAxis = 6378137d;
    private const double Grs80Flattening = 1d / 298.257222101;
    private const double Grs80EccentricitySquared = Grs80Flattening * (2 - Grs80Flattening);
    private const double RadiansPerDegree = Math.PI / 180;
    // Native and managed WGS84 calculations may round independently when subtracting ECEF coordinates.
    private const double PriorReadbackToleranceMetres = 0.0001;

    internal static Review Inspect(JsonElement model, JsonElement reference, JsonElement priors, JsonElement initialCameras,
        RtkPhotoCoordinateReference coordinateReference = RtkPhotoCoordinateReference.Wgs84, decimal? coordinateEpoch = null)
    {
        var origin = new FlightTagCoordinate(Number(reference, "longitude"), Number(reference, "latitude"),
            Number(reference, "altitude"));
        string crs = RtkIntakeCriteria.CrsFor(coordinateReference);
        bool useGrs80 = coordinateReference == RtkPhotoCoordinateReference.Nad83_2011;
        var nativeOriginEcef = origin.ToEcef();
        var selectedOriginEcef = useGrs80 ? ToGrs80Ecef(origin) : nativeOriginEcef;
        var basis = new Grs80LocalBasis(origin.Latitude, origin.Longitude);
        var shots = model.GetProperty("shots");
        var cameraGroups = model.GetProperty("cameras");
        var rows = new List<PoseResidual>();
        var missing = new List<string>();
        double maxNativeReadback = 0;
        double maxSelectedEllipsoidDifference = 0;
        foreach (var item in priors.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            var gps = item.Value.GetProperty("gps");
            var source = new FlightTagCoordinate(Number(gps, "longitude"), Number(gps, "latitude"), Number(gps, "altitude"));
            var native = DirectedTriangleClosure.Compare(nativeOriginEcef, source.ToEcef(), basis);
            if (!shots.TryGetProperty(item.Name, out var shot))
            {
                missing.Add(item.Name);
                continue;
            }

            var expectedNative = new Pix4dPoint3(native.EastMeters, native.NorthMeters, native.UpMeters);
            var reportedPrior = Vector(shot, "gps_position");
            double nativeReadback = (reportedPrior - expectedNative).Length;
            if (nativeReadback > PriorReadbackToleranceMetres)
                throw new InvalidDataException($"The native local GPS position disagrees with the verified ellipsoidal input. {item.Name}");
            maxNativeReadback = Math.Max(maxNativeReadback, nativeReadback);

            var selected = useGrs80 ? DirectedTriangleClosure.Compare(selectedOriginEcef, ToGrs80Ecef(source), basis) : native;
            var prior = new Pix4dPoint3(selected.EastMeters, selected.NorthMeters, selected.UpMeters);
            double selectedDifference = (reportedPrior - prior).Length;
            if (selectedDifference > PriorReadbackToleranceMetres)
                throw new InvalidDataException($"The native local GPS position disagrees with the selected ellipsoid. {item.Name}");
            maxSelectedEllipsoidDifference = Math.Max(maxSelectedEllipsoidDifference, selectedDifference);

            var sigma = Vector(shot, "gps_accuracy");
            if (sigma.X <= 0 || sigma.Y <= 0 || sigma.Z <= 0)
                throw new InvalidDataException($"The native shot lost positive GPS uncertainties. {item.Name}");
            string group = shot.GetProperty("camera").GetString()
                ?? throw new InvalidDataException($"The sparse shot has no camera model. {item.Name}");
            if (!cameraGroups.TryGetProperty(group, out _))
                throw new InvalidDataException($"The sparse shot refers to a missing camera model. {item.Name}");
            var rotation = Vector(shot, "rotation");
            var translation = Vector(shot, "translation");
            var center = CameraCentre(rotation, translation);
            var delta = center - prior;
            var calibrated = ToGeographic(origin, selectedOriginEcef, center, useGrs80);
            rows.Add(new(item.Name, group, prior, center, sigma, delta.X, delta.Y, delta.Z, double.Hypot(delta.X, delta.Y),
                source, calibrated, rotation, translation));
        }
        if (rows.Count == 0 || shots.EnumerateObject().Count() != rows.Count)
            throw new InvalidDataException("Expected at least one calibrated camera, with each calibrated image in the verified prior roster.");

        var groups = new List<CameraModel>();
        foreach (var group in rows.GroupBy(row => row.CameraModel).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var before = initialCameras.GetProperty(group.Key);
            var after = cameraGroups.GetProperty(group.Key);
            string? projection = before.GetProperty("projection_type").GetString();
            int width = before.GetProperty("width").GetInt32(), height = before.GetProperty("height").GetInt32();
            if (string.IsNullOrWhiteSpace(projection) || after.GetProperty("projection_type").GetString() != projection ||
                width <= 0 || height <= 0 || width != after.GetProperty("width").GetInt32() || height != after.GetProperty("height").GetInt32())
                throw new InvalidDataException($"A calibrated camera changed projection family or image size. {group.Key}");
            var parameters = new List<Parameter>();
            foreach (var entry in before.EnumerateObject().OrderBy(entry => entry.Name, StringComparer.Ordinal))
            {
                if (entry.Name is "width" or "height" || entry.Value.ValueKind != JsonValueKind.Number)
                    continue;
                double initial = Number(before, entry.Name), adjusted = Number(after, entry.Name);
                double? focalPercent = entry.Name is "focal" or "focal_x" or "focal_y" && initial > 0
                    ? 100 * (adjusted - initial) / initial : null;
                parameters.Add(new(entry.Name, initial, adjusted, focalPercent));
            }
            groups.Add(new(group.Key, projection, width, height, group.Count(), parameters.ToArray(),
                OriginalImagePixels(before, projection, width, height), OriginalImagePixels(after, projection, width, height)));
        }

        var summary = new OpenSfmCalibrationSummary(rows.Count, groups.Count, Rms(rows.Select(row => row.HorizontalMetres)),
            Rms(rows.Select(row => row.UpMetres)), rows.Average(row => row.EastMetres), rows.Average(row => row.NorthMetres),
            rows.Average(row => row.UpMetres), rows.Max(row => row.HorizontalMetres), rows.Max(row => Math.Abs(row.UpMetres)),
            groups.SelectMany(group => group.Parameters).Select(parameter => parameter.FocalChangePercent is double value
                ? Math.Abs(value) : (double?)null).DefaultIfEmpty().Max());
        return new(2, "Adjusted camera minus input GPS prior in the reconstruction local ENU frame. Internal fit diagnostics.",
            origin, summary, rows.ToArray(), groups.ToArray(), crs, coordinateEpoch, useGrs80 ? "GRS80" : "WGS 84", 0,
            "WGS 84", maxNativeReadback, maxSelectedEllipsoidDifference, rows.Count + missing.Count, missing.ToArray(),
            "The world-to-camera transform applies Rodrigues rotation in radians to native local ENU metres and adds translation in metres.",
            "Original distorted image pixels measured from the upper-left image corner. The centre of the first pixel is (0.5, 0.5).");
    }

    internal static void WriteGeographicCameraCsv(string path, Review review)
    {
        static string N(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? "";

        var models = review.CameraModels.ToDictionary(row => row.Id, StringComparer.Ordinal);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream);
        writer.WriteLine("image,camera_model,crs,coordinate_epoch,output_ellipsoid,geoid_offset_m,native_enu_ellipsoid," +
            "input_longitude_deg,input_latitude_deg,input_ellipsoid_h_m,longitude_deg,latitude_deg,ellipsoid_h_m," +
            "enu_origin_longitude_deg,enu_origin_latitude_deg,enu_origin_ellipsoid_h_m," +
            "native_center_e_m,native_center_n_m,native_center_u_m,prior_sigma_e_m,prior_sigma_n_m,prior_sigma_u_m," +
            "world_to_camera_rotation_x_rad,world_to_camera_rotation_y_rad,world_to_camera_rotation_z_rad," +
            "world_to_camera_translation_x_m,world_to_camera_translation_y_m,world_to_camera_translation_z_m," +
            "projection,image_width_px,image_height_px,fx_px,fy_px,cx_corner_px,cy_corner_px,radial_k1,radial_k2,radial_k3,tangential_p1,tangential_p2");
        foreach (var row in review.Images)
        {
            var model = models[row.CameraModel];
            var lens = model.AdjustedOriginalImagePixels;
            writer.WriteLine(string.Join(',', new string[]
            {
                JobExchange.Csv(row.Image), JobExchange.Csv(row.CameraModel), JobExchange.Csv(review.CoordinateReferenceSystem),
                review.CoordinateEpoch?.ToString(CultureInfo.InvariantCulture) ?? "", JobExchange.Csv(review.Ellipsoid),
                N(review.GeoidOffsetMetres), JobExchange.Csv(review.NativeEngineEllipsoid),
                N(row.InputGeographic.Longitude), N(row.InputGeographic.Latitude), N(row.InputGeographic.EllipsoidMetres),
                N(row.CalibratedGeographic.Longitude), N(row.CalibratedGeographic.Latitude), N(row.CalibratedGeographic.EllipsoidMetres),
                N(review.EnuOrigin.Longitude), N(review.EnuOrigin.Latitude), N(review.EnuOrigin.EllipsoidMetres),
                N(row.AdjustedEnuMetres.X), N(row.AdjustedEnuMetres.Y), N(row.AdjustedEnuMetres.Z),
                N(row.PriorSigmaEnuMetres.X), N(row.PriorSigmaEnuMetres.Y), N(row.PriorSigmaEnuMetres.Z),
                N(row.WorldToCameraRotationRadians.X), N(row.WorldToCameraRotationRadians.Y), N(row.WorldToCameraRotationRadians.Z),
                N(row.WorldToCameraTranslationMetres.X), N(row.WorldToCameraTranslationMetres.Y), N(row.WorldToCameraTranslationMetres.Z),
                JobExchange.Csv(model.Projection), model.Width.ToString(CultureInfo.InvariantCulture),
                model.Height.ToString(CultureInfo.InvariantCulture), N(lens?.Fx), N(lens?.Fy), N(lens?.Cx), N(lens?.Cy),
                N(lens?.K1), N(lens?.K2), N(lens?.K3), N(lens?.P1), N(lens?.P2)
            }));
        }
    }

    private static PixelIntrinsics? OriginalImagePixels(JsonElement model, string projection, int width, int height)
    {
        double scale = Math.Max(width, height);
        double Coefficient(string name) => model.TryGetProperty(name, out _) ? Number(model, name) : 0;
        return projection switch
        {
            "brown" => new(Number(model, "focal_x") * scale, Number(model, "focal_y") * scale,
                width / 2d + Number(model, "c_x") * scale, height / 2d + Number(model, "c_y") * scale,
                Number(model, "k1"), Number(model, "k2"), Number(model, "k3"), Number(model, "p1"), Number(model, "p2")),
            "perspective" => new(Number(model, "focal") * scale, Number(model, "focal") * scale, width / 2d, height / 2d,
                Coefficient("k1"), Coefficient("k2"), 0, 0, 0),
            _ => null
        };
    }

    private static EcefPosition ToGrs80Ecef(FlightTagCoordinate geodetic)
    {
        // The matching native WGS 84 calculation already validates the common numeric longitude, latitude and height.
        var (sinLat, cosLat) = Math.SinCos(geodetic.Latitude * RadiansPerDegree);
        var (sinLon, cosLon) = Math.SinCos(geodetic.Longitude * RadiansPerDegree);
        double radius = Grs80PrimeVertical(sinLat);
        double horizontal = (radius + geodetic.EllipsoidMetres) * cosLat;
        return new(horizontal * cosLon, horizontal * sinLon,
            (radius * (1 - Grs80EccentricitySquared) + geodetic.EllipsoidMetres) * sinLat);
    }

    private static FlightTagCoordinate FromGrs80Ecef(EcefPosition position)
    {
        double radial = double.Hypot(position.XMeters, position.YMeters);
        double norm = double.Hypot(radial, position.ZMeters);
        if (!double.IsFinite(norm) || norm is < 6_000_000 or > 7_000_000)
            throw new InvalidDataException("The calibrated camera is outside supported Earth-centered positions.");

        double latitude = Math.Atan2(position.ZMeters, radial * (1 - Grs80EccentricitySquared));
        for (int i = 0; i < 6; i++)
        {
            double sin = Math.Sin(latitude);
            latitude = Math.Atan2(position.ZMeters + Grs80PrimeVertical(sin) * Grs80EccentricitySquared * sin, radial);
        }
        var (sinLat, cosLat) = Math.SinCos(latitude);
        double radius = Grs80PrimeVertical(sinLat);
        double height = Math.Abs(cosLat) > 0.5
            ? radial / cosLat - radius
            : position.ZMeters / sinLat - radius * (1 - Grs80EccentricitySquared);
        return new(Math.Atan2(position.YMeters, position.XMeters) / RadiansPerDegree, latitude / RadiansPerDegree, height);
    }

    private static double Grs80PrimeVertical(double sinLatitude) => MajorAxis /
        Math.Sqrt(1 - Grs80EccentricitySquared * sinLatitude * sinLatitude);

    internal static FlightTagCoordinate ToGeographic(Review review, Pix4dPoint3 local)
    {
        var origin = review.EnuOrigin;
        bool useGrs80 = review.CoordinateReferenceSystem == RtkIntakeCriteria.Nad83Crs;
        var position = useGrs80 ? ToGrs80Ecef(origin) : origin.ToEcef();
        return ToGeographic(origin, position, local, useGrs80);
    }

    internal static Func<Pix4dPoint3, FlightTagCoordinate> CreateEnuToGeographic(FlightTagCoordinate origin, string geographicCrs)
    {
        bool useGrs80 = geographicCrs == RtkIntakeCriteria.Nad83Crs;
        var position = useGrs80 ? ToGrs80Ecef(origin) : origin.ToEcef();
        return local => ToGeographic(origin, position, local, useGrs80);
    }

    private static FlightTagCoordinate ToGeographic(FlightTagCoordinate origin, EcefPosition position,
        Pix4dPoint3 local, bool useGrs80)
    {
        var offset = origin.EastNorthUpToEcef(local.X, local.Y, local.Z);
        var shifted = new EcefPosition(position.XMeters + offset.XMeters, position.YMeters + offset.YMeters,
            position.ZMeters + offset.ZMeters);
        return useGrs80 ? FromGrs80Ecef(shifted) : FlightTagCoordinate.FromEcef(shifted);
    }

    internal static Pix4dPoint3 CameraCentre(Pix4dPoint3 worldToCameraRotation, Pix4dPoint3 translation)
    {
        var center = translation * -1;
        double angle = worldToCameraRotation.Length;
        if (angle == 0)
            return center;
        var axis = worldToCameraRotation * (-1 / angle);
        var (sin, cos) = Math.SinCos(angle);
        return center + axis.Cross(center) * sin + axis.Cross(axis.Cross(center)) * (1 - cos);
    }

    private static double Rms(IEnumerable<double> values) => Math.Sqrt(values.Average(value => value * value));

    private static double Number(JsonElement parent, string key)
    {
        double value = parent.GetProperty(key).GetDouble();
        return double.IsFinite(value) ? value : throw new InvalidDataException($"Non-finite camera value. {key}");
    }

    private static Pix4dPoint3 Vector(JsonElement parent, string key)
    {
        var data = parent.GetProperty(key);
        if (data.GetArrayLength() != 3)
            throw new InvalidDataException($"Expected a three-component camera value. {key}");
        var point = new Pix4dPoint3(data[0].GetDouble(), data[1].GetDouble(), data[2].GetDouble());
        return point.Finite ? point : throw new InvalidDataException($"Non-finite camera value. {key}");
    }

    internal sealed record Review(int SchemaVersion, string Metric, FlightTagCoordinate EnuOrigin,
        OpenSfmCalibrationSummary Summary, PoseResidual[] Images, CameraModel[] CameraModels, string CoordinateReferenceSystem,
        decimal? CoordinateEpoch, string Ellipsoid, double GeoidOffsetMetres, string NativeEngineEllipsoid,
        double MaximumNativePriorReadbackMetres, double MaximumNativeVsSelectedEllipsoidPriorMetres, int InputImageCount,
        string[] UnregisteredImages, string NativePoseConvention, string OriginalImagePixelConvention);
    internal sealed record PoseResidual(string Image, string CameraModel, Pix4dPoint3 InputEnuMetres,
        Pix4dPoint3 AdjustedEnuMetres, Pix4dPoint3 PriorSigmaEnuMetres, double EastMetres, double NorthMetres,
        double UpMetres, double HorizontalMetres, FlightTagCoordinate InputGeographic, FlightTagCoordinate CalibratedGeographic,
        Pix4dPoint3 WorldToCameraRotationRadians, Pix4dPoint3 WorldToCameraTranslationMetres);
    internal sealed record CameraModel(string Id, string Projection, int Width, int Height, int ImageCount, Parameter[] Parameters,
        PixelIntrinsics? InitialOriginalImagePixels, PixelIntrinsics? AdjustedOriginalImagePixels);
    internal sealed record PixelIntrinsics(double Fx, double Fy, double Cx, double Cy, double K1, double K2, double K3, double P1, double P2);
    internal sealed record Parameter(string Name, double Initial, double Adjusted, double? FocalChangePercent);
}
