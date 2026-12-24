using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Drone;
using Wylas.Gnss.Core.Processing;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

/// <summary>A surveyed point in the project's native horizontal grid and declared height unit and reference.</summary>
public sealed record PhotogrammetryGcpPoint(string Id, decimal Easting, decimal Northing, decimal Height);

public enum PhotogrammetryGcpCandidateMode { CalibratedProjection, NearestImagePriors }

/// <summary>Pixel coordinates use the original unrotated image with its first pixel centre at (0.5, 0.5).</summary>
public sealed record PhotogrammetryGcpPhotoCandidate(string ImageName, string SourcePath, string SourceSha256,
    int Width, int Height, Pix4dPixel? Pixel, double HorizontalDistanceMetres);

public sealed record PhotogrammetryGcpPhotoCandidateResult(PhotogrammetryGcpCandidateMode Mode, string? Step1Revision,
    LinearUnit HorizontalUnit, IReadOnlyList<PhotogrammetryGcpPhotoCandidate> Candidates, int UnsupportedCameras,
    int UnavailablePhotoSources);

public sealed record PhotogrammetryGcpPixelMark(string ImageName, string SourceSha256, Pix4dPixel Pixel);

/// <summary>Measured minus surveyed in the local tangent plane at the surveyed point, in metres.</summary>
public sealed record PhotogrammetryGcpMarkResidual(PhotogrammetryGcpPixelMark Mark, double? EastResidualMetres,
    double? NorthResidualMetres, double? HorizontalResidualMetres, string? Issue);

public sealed record PhotogrammetryGcpMarkMeasurements(PhotogrammetryGcpCandidateMode Mode, string? Step1Revision,
    LinearUnit HorizontalUnit, IReadOnlyList<PhotogrammetryGcpMarkResidual> Marks);

/// <summary>Finds geometric image coverage and measures manual image marks without changing the sparse adjustment.</summary>
/// <remarks>Image projection does not establish feature visibility. Mark residuals use a surveyed-elevation plane, not a 3-D point fit.</remarks>
public static class PhotogrammetryGcpPhotoCandidates
{
    private const int NearbyPhotoLimit = 15;
    private const int MaximumCalibrationBytes = 32 * 1024 * 1024;
    private const double Grs80Flattening = 1d / 298.257222101;
    private const double Grs80EccentricitySquared = Grs80Flattening * (2 - Grs80Flattening);
    private const double Radians = Math.PI / 180;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static async Task<PhotogrammetryGcpPhotoCandidateResult> FindAsync(PhotogrammetryProject project,
        PhotogrammetryGcpPoint point, CancellationToken token = default)
    {
        var scene = await ReadSceneAsync(project, point, token).ConfigureAwait(false);
        var candidates = new List<PhotogrammetryGcpPhotoCandidate>();
        int unavailable = 0;
        if (scene.Calibration is null)
        {
            foreach (var photo in scene.Photos.Values.Select(photo => (Photo: photo,
                Position: photo.Metadata is { } metadata ? scene.Criteria.SourcePosition(metadata) : null))
                .Where(item => item.Position is not null)
                .Select(item => (item.Photo, Distance: Distance(scene.Lon, scene.Lat,
                    item.Position!.LongitudeDegrees, item.Position.LatitudeDegrees)))
                .OrderBy(item => item.Distance).ThenBy(item => item.Photo.ImageName, StringComparer.Ordinal))
            {
                if (candidates.Count == NearbyPhotoLimit)
                    break;
                var candidate = await VerifyCandidateAsync(scene, photo.Photo, null, photo.Distance, token).ConfigureAwait(false);
                if (candidate is null)
                    unavailable++;
                else
                    candidates.Add(candidate);
            }
        }
        else
        {
            var local = await ResolvePlaneAsync(scene, point, token).ConfigureAwait(false);
            var matches = new List<(RtkIntakePhoto Photo, Pix4dPixel Pixel, double EdgeDistance, double Distance)>();
            foreach (var view in scene.Views.Values)
            {
                token.ThrowIfCancellationRequested();
                if (view.Camera is not { } camera || camera.Project(local.Point) is not { } pixel)
                    continue;
                double edgeDistance = double.Hypot(pixel.X / camera.Width - 0.5, pixel.Y / camera.Height - 0.5);
                var position = view.Adjusted;
                matches.Add((scene.Photos[view.Name], pixel, edgeDistance, Distance(scene.Lon, scene.Lat, position.Longitude, position.Latitude)));
            }
            foreach (var item in matches.OrderBy(item => item.EdgeDistance).ThenBy(item => item.Distance)
                .ThenBy(item => item.Photo.ImageName, StringComparer.Ordinal))
            {
                var candidate = await VerifyCandidateAsync(scene, item.Photo, item.Pixel, item.Distance, token).ConfigureAwait(false);
                if (candidate is null)
                    unavailable++;
                else
                    candidates.Add(candidate);
            }
        }
        await RequireCurrentAsync(scene, token).ConfigureAwait(false);
        return new(scene.Mode, scene.Revision, scene.Grid.NativeUnit, candidates.AsReadOnly(),
            scene.Views.Values.Count(view => view.Camera is null), unavailable);
    }

    public static async Task<PhotogrammetryGcpMarkMeasurements> MeasureMarksAsync(PhotogrammetryProject project,
        PhotogrammetryGcpPoint point, IReadOnlyList<PhotogrammetryGcpPixelMark> marks, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(marks);
        var scene = await ReadSceneAsync(project, point, token).ConfigureAwait(false);
        if (scene.Calibration is null || marks.Count == 0)
        {
            var unscored = marks.Select(mark => Unscored(mark, "A current calibrated camera model is required.")).ToArray();
            await RequireCurrentAsync(scene, token).ConfigureAwait(false);
            return new(scene.Mode, scene.Revision, scene.Grid.NativeUnit, unscored);
        }

        var local = await ResolvePlaneAsync(scene, point, token).ConfigureAwait(false);
        var results = new List<PhotogrammetryGcpMarkResidual>(marks.Count);
        foreach (var mark in marks)
        {
            token.ThrowIfCancellationRequested();
            if (!scene.Photos.TryGetValue(mark.ImageName, out var photo) ||
                !string.Equals(mark.SourceSha256, photo.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(Unscored(mark, "The image name or source hash does not match the admitted photo."));
                continue;
            }
            if (!scene.Views.TryGetValue(mark.ImageName, out var view))
            {
                results.Add(Unscored(mark, "This photo has no registered pose in the current reconstruction."));
                continue;
            }
            if (view.Camera is not { } camera)
            {
                results.Add(Unscored(mark, "This calibrated camera model is unsupported for image measurements."));
                continue;
            }
            var verified = await RtkPhotoIntake.AuditAsync(photo, Path.GetDirectoryName(scene.Project.Path)!, token)
                .ConfigureAwait(false);
            results.Add(verified.VerifiedPath is not null && verified.Issue is null
                ? Measure(mark, camera, local)
                : Unscored(mark, verified.Issue ?? "The original photo is unavailable."));
        }
        await RequireCurrentAsync(scene, token).ConfigureAwait(false);
        return new(scene.Mode, scene.Revision, scene.Grid.NativeUnit, results.AsReadOnly());
    }

    internal static PhotogrammetryGcpMarkResidual Measure(PhotogrammetryGcpPixelMark mark, Pix4dCalibration.Camera camera,
        GroundPlane ground)
    {
        Pix4dPoint3 ray;
        try { ray = camera.Unproject(mark.Pixel); }
        catch (InvalidDataException error) { return Unscored(mark, error.Message); }
        double denominator = ray.Dot(ground.Normal);
        if (!double.IsFinite(denominator) || Math.Abs(denominator) <= 1e-9 * ray.Length)
            return Unscored(mark, "The calibrated ray is nearly parallel to the surveyed elevation plane.");
        double scale = (ground.Point - camera.Center).Dot(ground.Normal) / denominator;
        if (!double.IsFinite(scale) || scale <= 0)
            return Unscored(mark, "The surveyed elevation plane does not intersect the ray in front of the camera.");
        var delta = camera.Center + ray * scale - ground.Point;
        if (!delta.Finite)
            return Unscored(mark, "The calibrated ray did not produce a finite elevation-plane intersection.");
        var ecef = ground.ModelOrigin.EastNorthUpToEcef(delta.X, delta.Y, delta.Z);
        var local = DirectedTriangleClosure.Compare(default, ecef, new(ground.Surveyed.Latitude, ground.Surveyed.Longitude));
        return new(mark, local.EastMeters, local.NorthMeters, local.HorizontalMeters, null);
    }

    internal static Pix4dCalibration.Camera? BuildCamera(OpenSfmCalibrationReview.PoseResidual view,
        OpenSfmCalibrationReview.CameraModel model)
    {
        if (model.Projection is not ("perspective" or "brown") || model.AdjustedOriginalImagePixels is not { } lens)
            return null;
        if (model.Width <= 0 || model.Height <= 0 || !view.AdjustedEnuMetres.Finite || !view.WorldToCameraRotationRadians.Finite ||
            !double.IsFinite(view.WorldToCameraRotationRadians.Length) || lens.Fx <= 0 || lens.Fy <= 0 ||
            !new[] { lens.Fx, lens.Fy, lens.Cx, lens.Cy, lens.K1, lens.K2, lens.K3, lens.P1, lens.P2 }.All(double.IsFinite))
            throw new InvalidDataException($"Invalid calibrated camera geometry for {view.Image}.");
        var x = Rotate(view.WorldToCameraRotationRadians, new(1, 0, 0));
        var y = Rotate(view.WorldToCameraRotationRadians, new(0, 1, 0));
        var z = Rotate(view.WorldToCameraRotationRadians, new(0, 0, 1));
        return new(model.Width, model.Height, new(lens.Fx, 0, lens.Cx), new(0, lens.Fy, lens.Cy),
            new(lens.K1, lens.K2, lens.K3), lens.P1, lens.P2, view.AdjustedEnuMetres,
            new(x.X, y.X, z.X), new(x.Y, y.Y, z.Y), new(x.Z, y.Z, z.Z));
    }

    internal static GroundPlane CreatePlane(FlightTagCoordinate origin, FlightTagCoordinate surveyed, bool nad83)
    {
        var basis = new Grs80LocalBasis(origin.Latitude, origin.Longitude);
        double eccentricity = nad83 ? Grs80EccentricitySquared : FlightTagCoordinate.Wgs84EccentricitySquared;
        var point = DirectedTriangleClosure.Compare(origin.ToEcef(eccentricity), surveyed.ToEcef(eccentricity), basis);
        var (sinLat, cosLat) = Math.SinCos(surveyed.Latitude * Radians);
        var (sinLon, cosLon) = Math.SinCos(surveyed.Longitude * Radians);
        var normal = DirectedTriangleClosure.Compare(default, new(cosLat * cosLon, cosLat * sinLon, sinLat), basis);
        return new(new(point.EastMeters, point.NorthMeters, point.UpMeters), new(normal.EastMeters, normal.NorthMeters, normal.UpMeters),
            origin, surveyed);
    }

    private static async Task<GroundPlane> ResolvePlaneAsync(Scene scene, PhotogrammetryGcpPoint point, CancellationToken token)
    {
        decimal ellipsoid = CoordinateUnits.Convert(point.Height, scene.Reference.HeightUnit, LinearUnit.Meter);
        if (scene.Reference.Geoid == ProjectGeoid.Geoid18Navd88)
        {
            var source = new GlobalCoordinateConvention(new("EPSG:6349", "NAD83(2011)", scene.Criteria.CoordinateEpoch,
                CoordinateHeightType.Orthometric, ProjectCoordinateTools.Geoid18ConusVerticalReference),
                GeographicAngleFormat.DecimalDegrees, scene.Reference.HeightUnit);
            var heights = await ProjectCoordinateTools.ConvertGeoid18HeightsAsync(new(source, LinearUnit.Meter,
                [new(point.Id, scene.Lon, scene.Lat, point.Height)]), token).ConfigureAwait(false);
            ellipsoid = heights.Points.Single().OutputHeight;
        }
        return CreatePlane(scene.Calibration!.EnuOrigin, new(scene.Lon, scene.Lat, (double)ellipsoid),
            scene.Criteria.CoordinateReference == RtkPhotoCoordinateReference.Nad83_2011);
    }

    private static async Task<Scene> ReadSceneAsync(PhotogrammetryProject project, PhotogrammetryGcpPoint point,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(point);
        ArgumentException.ThrowIfNullOrWhiteSpace(point.Id);
        string fingerprint = await OpenSfmSurfaceSession.HashAsync(project.Path, token).ConfigureAwait(false);
        var saved = await PhotogrammetryProject.OpenAsync(project.Path, token).ConfigureAwait(false);
        if (saved.Id != project.Id || saved.RtkIntake is not { } intake ||
            saved.OutputReference is not { HorizontalEpsg: int epsg } reference)
            throw new InvalidOperationException("Open a saved photogrammetry project with an explicit project grid and accepted RTK photos.");
        reference.Validate(intake.Criteria);
        var crs = intake.Criteria.CoordinateCrs;
        bool nad83 = intake.Criteria.CoordinateReference == RtkPhotoCoordinateReference.Nad83_2011;
        var positions = await ProjectCoordinateTools.TransformAsync(epsg, nad83 ? 6318 : 4326,
            [(point.Easting, point.Northing)], token).ConfigureAwait(false);
        var (longitude, latitude) = positions.Single();
        double lon = (double)longitude, lat = (double)latitude;
        var grid = await ProjectCoordinateTools.DefinePhotogrammetryOutputAsync(epsg, crs, [(lon, lat)], token).ConfigureAwait(false);
        var sources = intake.Photos.Where(photo => photo.Included).ToDictionary(photo => photo.ImageName, StringComparer.Ordinal);
        var latest = await OpenSfmStep1Session.LatestAsync(saved, token).ConfigureAwait(false);
        var views = new Dictionary<string, View>(StringComparer.Ordinal);
        OpenSfmCalibrationReview.Review? calibration = null;
        if (latest is { Receipt.PublicFixture: false, Receipt.State: OpenSfmStep1State.AwaitingCheckpoints or
            OpenSfmStep1State.CheckpointsPassed or OpenSfmStep1State.CheckpointsFailed or OpenSfmStep1State.IncompleteRegistration })
        {
            calibration = await ReadCalibrationAsync(latest, intake.Criteria, sources.Keys, token).ConfigureAwait(false);
            var models = calibration.CameraModels.ToDictionary(model => model.Id, StringComparer.Ordinal);
            foreach (var pose in calibration.Images)
            {
                if (!models.TryGetValue(pose.CameraModel, out var model))
                    throw new InvalidDataException($"The calibrated photo has no saved camera model. {pose.Image}");
                views.Add(pose.Image, new(pose.Image, BuildCamera(pose, model), pose.CalibratedGeographic));
            }
        }
        return new(saved, intake.Criteria, reference, grid, lon, lat, sources, views, latest, calibration, fingerprint);
    }

    internal static async Task<OpenSfmCalibrationReview.Review> ReadCalibrationAsync(OpenSfmStep1Session latest,
        RtkIntakeCriteria criteria, IEnumerable<string> photoNames, CancellationToken token)
    {
        if (latest.Receipt.CalibrationReviewSha256 is not string expected)
            throw new InvalidDataException("The current Step 1 review has no verified calibrated camera geometry.");
        await latest.VerifyReviewAsync(token).ConfigureAwait(false);
        string file = OpenSfmSurfaceSession.OwnedFile(Path.Combine(latest.DirectoryPath, "engine"), OpenSfmCalibrationReview.ArtifactName);
        await using var input = File.OpenRead(file);
        if (input.Length is <= 0 or > MaximumCalibrationBytes)
            throw new InvalidDataException("The saved camera calibration is empty or larger than expected.");
        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token).ConfigureAwait(false)) != expected)
            throw new InvalidDataException("The calibrated camera evidence changed during the GCP review.");
        input.Position = 0;
        var review = await JsonSerializer.DeserializeAsync<OpenSfmCalibrationReview.Review>(input, Json, token).ConfigureAwait(false);
        if (review is not { SchemaVersion: 2, GeoidOffsetMetres: 0, Images: not null, CameraModels: not null, UnregisteredImages: not null } ||
            review.CoordinateReferenceSystem != criteria.CoordinateCrs || review.CoordinateEpoch != criteria.CoordinateEpoch)
            throw new InvalidDataException("The saved camera calibration has an inconsistent or unsupported coordinate reference.");
        var known = photoNames.ToHashSet(StringComparer.Ordinal);
        var registered = review.Images.Select(image => image.Image).ToHashSet(StringComparer.Ordinal);
        var missing = known.Where(name => !registered.Contains(name)).Order(StringComparer.Ordinal).ToArray();
        if (known.Count != review.InputImageCount || review.Images.Length != registered.Count ||
            registered.Count != latest.Receipt.CameraCount || !registered.IsSubsetOf(known) ||
            !missing.SequenceEqual(review.UnregisteredImages.Order(StringComparer.Ordinal)) ||
            !missing.SequenceEqual((latest.Receipt.UnregisteredImages ?? []).Order(StringComparer.Ordinal)))
            throw new InvalidDataException("The calibrated camera evidence differs from the current admitted and registered photos.");
        return review;
    }

    private static async Task<PhotogrammetryGcpPhotoCandidate?> VerifyCandidateAsync(Scene scene, RtkIntakePhoto photo,
        Pix4dPixel? pixel, double distance, CancellationToken token)
    {
        var audit = await RtkPhotoIntake.AuditAsync(photo, Path.GetDirectoryName(scene.Project.Path)!, token).ConfigureAwait(false);
        return audit is { VerifiedPath: string path, Issue: null } && photo.Sha256 is { } digest && photo.Metadata is { } metadata
            ? new(photo.ImageName, path, digest, metadata.Width, metadata.Height, pixel, distance) : null;
    }

    private static async Task RequireCurrentAsync(Scene scene, CancellationToken token)
    {
        var latest = await OpenSfmStep1Session.LatestAsync(scene.Project, token).ConfigureAwait(false);
        if (latest?.DirectoryPath != scene.Initial?.DirectoryPath || latest?.Receipt.State != scene.Initial?.Receipt.State ||
            latest?.Receipt.CalibrationReviewSha256 != scene.Initial?.Receipt.CalibrationReviewSha256 ||
            await OpenSfmSurfaceSession.HashAsync(scene.Project.Path, token).ConfigureAwait(false) != scene.ProjectFingerprint)
            throw new InvalidDataException("The project or Step 1 revision changed. Reopen the GCP photo review.");
    }

    private static double Distance(double lon, double lat, double otherLon, double otherLat)
    {
        double lat0 = lat * Radians, lat1 = otherLat * Radians;
        double a = Math.Pow(Math.Sin((lat1 - lat0) / 2), 2) + Math.Cos(lat0) * Math.Cos(lat1) *
            Math.Pow(Math.Sin((otherLon - lon) * Radians / 2), 2);
        return 2 * 6_371_008.8 * Math.Asin(Math.Sqrt(Math.Clamp(a, 0, 1)));
    }

    private static Pix4dPoint3 Rotate(Pix4dPoint3 rotation, Pix4dPoint3 point)
    {
        double angle = rotation.Length;
        if (angle == 0)
            return point;
        var axis = rotation * (1 / angle);
        var cross = axis.Cross(point);
        var (sine, cosine) = Math.SinCos(angle);
        return point + cross * sine + axis.Cross(cross) * (1 - cosine);
    }

    private static PhotogrammetryGcpMarkResidual Unscored(PhotogrammetryGcpPixelMark mark, string issue) =>
        new(mark, null, null, null, issue);

    internal sealed record GroundPlane(Pix4dPoint3 Point, Pix4dPoint3 Normal, FlightTagCoordinate ModelOrigin, FlightTagCoordinate Surveyed);
    private sealed record View(string Name, Pix4dCalibration.Camera? Camera, FlightTagCoordinate Adjusted);
    private sealed record Scene(PhotogrammetryProject Project, RtkIntakeCriteria Criteria, PhotogrammetryOutputReference Reference,
        ProjectCrs Grid, double Lon, double Lat, Dictionary<string, RtkIntakePhoto> Photos, Dictionary<string, View> Views,
        OpenSfmStep1Session? Initial, OpenSfmCalibrationReview.Review? Calibration, string ProjectFingerprint)
    {
        internal PhotogrammetryGcpCandidateMode Mode => Calibration is null ? PhotogrammetryGcpCandidateMode.NearestImagePriors
            : PhotogrammetryGcpCandidateMode.CalibratedProjection;
        internal string? Revision => Calibration is null ? null : Path.GetFileName(Initial!.DirectoryPath);
    }
}
