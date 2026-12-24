using System.Globalization;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Drone;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed record PhotogrammetryGcpSitePoint(PhotogrammetryGroundPointId PointId, Pix4dPoint3 Surveyed,
    Pix4dPoint3? Measured, double? ReprojectionPixels, double? RayAngleDegrees, string? Issue,
    IReadOnlyList<PhotogrammetryGroundMark> Evidence,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsQcCheck = false)
{
    [JsonIgnore] public int Marks => Evidence.Count;
}

public sealed record PhotogrammetryGcpSiteMeasurements(Guid ProjectId, string Step1Revision,
    string CalibrationSha256, string GroundControlSha256, PhotogrammetryOutputReference Reference,
    LinearUnit HorizontalUnit, LinearUnit HeightUnit, string? GeoidGridSha256, IReadOnlyList<PhotogrammetryGcpSitePoint> Points);

/// <summary>Applies a rotation and uniform scale in the grid plane about the measured GCP centroid, then adds a translation.</summary>
public sealed record PhotogrammetryGcpSiteTransform(double PivotEasting, double PivotNorthing, double DeltaEast,
    double DeltaNorth, double DeltaHeight, double Scale, double RotationDegrees, bool AllowScale, bool AllowRotation)
{
    [JsonIgnore] public bool IsLocalSite => AllowScale || AllowRotation;

    public Pix4dPoint3 Apply(Pix4dPoint3 point) => Apply(point.X, point.Y, point.Z);

    public Pix4dPoint3 Apply(double east, double north, double height)
    {
        var (sin, cos) = Math.SinCos(RotationDegrees * Math.PI / 180);
        double e = east - PivotEasting, n = north - PivotNorthing;
        return new(PivotEasting + Scale * (cos * e - sin * n) + DeltaEast,
            PivotNorthing + Scale * (sin * e + cos * n) + DeltaNorth, height + DeltaHeight);
    }
}

/// <summary>Signed fitted minus surveyed coordinates in the native project XY and elevation units.</summary>
public sealed record PhotogrammetryGcpSiteResidual(PhotogrammetryGcpSitePoint Point, bool Included, Pix4dPoint3? Residual);

public sealed record PhotogrammetryGcpSiteFit(PhotogrammetryGcpSiteTransform? Transform,
    IReadOnlyList<PhotogrammetryGcpSiteResidual> Residuals, string? Issue, int IncludedCount);

public sealed record PhotogrammetryGcpSiteAppliedRegistration(Guid Id, Guid ProjectId, DateTimeOffset AppliedUtc, string Step1Revision,
    string CalibrationSha256, string GroundControlSha256, PhotogrammetryOutputReference Reference,
    LinearUnit HorizontalUnit, LinearUnit HeightUnit, string? GeoidGridSha256, bool AllowScale, bool AllowRotation,
    PhotogrammetryGcpSiteFit Fit)
{
    [JsonIgnore] public PhotogrammetryGcpSiteTransform Transform => Fit.Transform!;
    [JsonIgnore] public bool IsLocalSite => AllowScale || AllowRotation;

    public bool MatchesStep1(OpenSfmStep1Session? session) => session is not null &&
        PhotogrammetryGcpSiteRegistration.HasCalibration(session) && session.Receipt.ProjectId == ProjectId &&
        Path.GetFileName(session.DirectoryPath).Equals(Step1Revision, StringComparison.Ordinal) &&
        string.Equals(session.Receipt.CalibrationReviewSha256, CalibrationSha256, StringComparison.OrdinalIgnoreCase);
}

public static class PhotogrammetryGcpSiteRegistration
{
    public static async Task<PhotogrammetryGcpSiteMeasurements> MeasureAsync(PhotogrammetryProject project,
        PhotogrammetryGroundControl control, CancellationToken token = default)
    {
        if (project.RtkIntake is not { } intake || project.OutputReference is not { HorizontalEpsg: int epsg } reference ||
            control.ProjectId != project.Id || !Path.GetFullPath(control.ProjectPath).Equals(project.Path, StringComparison.OrdinalIgnoreCase) ||
            control.SavedSha256 is not { } evidence)
            throw new InvalidOperationException("Open the saved project with a projected reference, accepted photos and saved ground-control marks.");
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
        control.RequireCurrent(token);
        var markedPoints = control.Marks.ToLookup(mark => mark.PointId);
        var points = control.Points.Where(point => point.IsGcp && markedPoints.Contains(point.Id)).ToArray();
        var qc = control.QcFlaggedPoints.ToHashSet();
        if (points.Length == 0)
            throw new InvalidOperationException("Tag at least one point coded GCP in the project photos.");

        var session = await RequireCalibrationAsync(project, token).ConfigureAwait(false);
        string calibrationSha256 = session.Receipt.CalibrationReviewSha256!;
        var photos = intake.Photos.Where(photo => photo.Included).ToDictionary(photo => photo.ImageName, StringComparer.Ordinal);
        var calibration = await PhotogrammetryGcpPhotoCandidates.ReadCalibrationAsync(session, intake.Criteria, photos.Keys, token)
            .ConfigureAwait(false);
        var models = calibration.CameraModels.ToDictionary(model => model.Id, StringComparer.Ordinal);
        var cameras = calibration.Images.ToDictionary(view => view.Image,
            view => PhotogrammetryGcpPhotoCandidates.BuildCamera(view, models[view.CameraModel]), StringComparer.Ordinal);
        var photoIssues = new Dictionary<string, string?>(StringComparer.Ordinal);
        var positions = new Dictionary<string, RtkPhotoPosition>(StringComparer.Ordinal);
        var rows = new PhotogrammetryGcpSitePoint[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var point = points[i];
            var surveyed = new Pix4dPoint3((double)point.Easting, (double)point.Northing, (double)point.Height);
            var marks = Array.AsReadOnly(markedPoints[point.Id].OrderBy(mark => mark.ImageName, StringComparer.Ordinal).ToArray());
            var result = new PhotogrammetryGcpSitePoint(point.Id, surveyed, null, null, null, null, marks, qc.Contains(point.Id));
            try
            {
                if (marks.Count < 2)
                    throw new InvalidDataException("Mark the same feature in at least two calibrated photos.");
                foreach (var mark in marks)
                {
                    if (!photos.TryGetValue(mark.ImageName, out var photo) ||
                        !string.Equals(photo.Sha256, mark.ImageSha256, StringComparison.OrdinalIgnoreCase) ||
                        photo.Metadata is not { } metadata || (mark.Width, mark.Height) != (metadata.Width, metadata.Height))
                        throw new InvalidDataException($"{mark.ImageName}: Mark does not match the admitted original photo.");
                    if (!cameras.TryGetValue(mark.ImageName, out var camera) || camera is null ||
                        (mark.Width, mark.Height) != (camera.Width, camera.Height))
                        throw new InvalidDataException($"{mark.ImageName}: No supported original-resolution calibrated camera.");
                    if (!photoIssues.TryGetValue(mark.ImageName, out string? issue))
                    {
                        var audit = await RtkPhotoIntake.AuditAsync(photo, Path.GetDirectoryName(project.Path)!, token)
                            .ConfigureAwait(false);
                        issue = audit.Issue ?? (audit.VerifiedPath is null ? "Original photo unavailable." : null);
                        photoIssues.Add(mark.ImageName, issue);
                    }
                    if (issue is not null)
                        throw new InvalidDataException($"{mark.ImageName}: {issue}");
                }
                var fit = Pix4dTriangulation.Solve(name => cameras[name]!, default, calibrationSha256,
                    marks.Select(mark => new Pix4dPhotoMark(mark.ImageName, mark.Pixel, mark.ImageSha256)).ToArray());
                var geographic = OpenSfmCalibrationReview.ToGeographic(calibration, fit.OutputPoint);
                positions.Add(i.ToString(CultureInfo.InvariantCulture), new(geographic.Longitude, geographic.Latitude, geographic.EllipsoidMetres));
                result = result with { ReprojectionPixels = fit.ReprojectionPixels, RayAngleDegrees = fit.RayAngleDegrees };
            }
            catch (InvalidDataException error)
            {
                result = result with { Issue = error.Message };
            }
            rows[i] = result;
        }

        var projected = positions.Count == 0 ? null : await reference.TransformEllipsoidalPositionsAsync(intake.Criteria, positions, token)
            .ConfigureAwait(false);
        if (projected is not null)
            foreach (var (id, position) in projected.Positions)
            {
                int index = int.Parse(id, CultureInfo.InvariantCulture);
                rows[index] = rows[index] with { Measured = new((double)position.Easting, (double)position.Northing, (double)position.Height) };
            }
        LinearUnit unit = projected?.Grid.NativeUnit ?? (await ProjectCoordinateTools.DefinePhotogrammetryProjectGridAsync(epsg, token)
            .ConfigureAwait(false)).Grid.NativeUnit;
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
        control.RequireCurrent(token);
        var latest = await RequireCalibrationAsync(project, token).ConfigureAwait(false);
        if (latest.DirectoryPath != session.DirectoryPath || latest.Receipt.CalibrationReviewSha256 != calibrationSha256)
            throw new InvalidDataException("Step 1 changed while measuring the ground marks. Reopen the fit preview.");
        return new(project.Id, Path.GetFileName(session.DirectoryPath), calibrationSha256, evidence, reference, unit,
            reference.HeightUnit, projected?.GridSha256, Array.AsReadOnly(rows));
    }

    public static PhotogrammetryGcpSiteFit Fit(PhotogrammetryGcpSiteMeasurements measurements,
        IReadOnlySet<PhotogrammetryGroundPointId> excluded, bool allowScale = false, bool allowRotation = false)
    {
        ArgumentNullException.ThrowIfNull(excluded);
        var points = measurements.Points;
        var usable = points.Where(point => !point.IsQcCheck && point.Issue is null && point.Measured is { Finite: true } &&
            point.Surveyed.Finite && !excluded.Contains(point.PointId)).ToArray();
        var includedIds = usable.Select(point => point.PointId).ToHashSet();
        PhotogrammetryGcpSiteFit Result(PhotogrammetryGcpSiteTransform? transform, string? issue) => new(transform,
            Array.AsReadOnly(points.Select(point => new PhotogrammetryGcpSiteResidual(point, includedIds.Contains(point.PointId),
                transform is not null && point.Measured is { Finite: true } measured && point.Surveyed.Finite
                    ? transform.Apply(measured) - point.Surveyed : null)).ToArray()), issue, usable.Length);

        if (usable.Length == 0)
            return Result(null, "Include at least one fitting GCP with a valid three-dimensional photo measurement. QC checks are held out.");
        if ((allowScale || allowRotation) && usable.Length < 2)
            return Result(null, "Scale or rotation requires at least two included GCPs at distinct horizontal locations.");

        var measuredOrigin = new Pix4dPoint3(usable.Average(point => point.Measured!.Value.X),
            usable.Average(point => point.Measured!.Value.Y), 0);
        var surveyedOrigin = new Pix4dPoint3(usable.Average(point => point.Surveyed.X), usable.Average(point => point.Surveyed.Y), 0);
        double deltaHeight = usable.Average(point => point.Surveyed.Z - point.Measured!.Value.Z);
        double rotation = 0, scale = 1;
        if (allowScale || allowRotation)
        {
            double measuredSpread = 0, surveyedSpread = 0, cross = 0, dot = 0;
            foreach (var point in usable)
            {
                var a = point.Measured!.Value - measuredOrigin;
                var b = point.Surveyed - surveyedOrigin;
                measuredSpread += a.X * a.X + a.Y * a.Y;
                surveyedSpread += b.X * b.X + b.Y * b.Y;
                cross += a.X * b.Y - a.Y * b.X;
                dot += a.X * b.X + a.Y * b.Y;
            }
            double covariance = allowRotation ? double.Hypot(dot, cross) : dot;
            if (!double.IsFinite(measuredSpread + surveyedSpread) || Math.Min(measuredSpread, surveyedSpread) <= 1e-12 ||
                !double.IsFinite(covariance) || covariance <= 1e-12 * Math.Sqrt(measuredSpread) * Math.Sqrt(surveyedSpread))
                return Result(null, "The included horizontal geometry cannot determine the requested scale or rotation. Review the GCPs.");
            if (allowRotation)
                rotation = Math.Atan2(cross, dot) * 180 / Math.PI;
            if (allowScale)
                scale = covariance / measuredSpread;
        }
        var delta = surveyedOrigin - measuredOrigin;
        var transform = new PhotogrammetryGcpSiteTransform(measuredOrigin.X, measuredOrigin.Y, delta.X, delta.Y,
            deltaHeight, scale, rotation, allowScale, allowRotation);
        if (!measuredOrigin.Finite || !delta.Finite || !double.IsFinite(deltaHeight) || !double.IsFinite(scale) || scale <= 0 ||
            points.Any(point => point.Measured is { } measured && !transform.Apply(measured).Finite))
            return Result(null, "The included GCP coordinates do not produce a finite site fit.");
        return Result(transform, null);
    }

    internal static bool HasCalibration(OpenSfmStep1Session session) => session.Receipt is
    {
        PublicFixture: false, CalibrationReviewSha256: not null, ReportSha256: not null,
        State: OpenSfmStep1State.AwaitingCheckpoints or OpenSfmStep1State.CheckpointsPassed or
            OpenSfmStep1State.CheckpointsFailed or OpenSfmStep1State.IncompleteRegistration
    };

    internal static async Task<OpenSfmStep1Session> RequireCalibrationAsync(PhotogrammetryProject project, CancellationToken token)
    {
        var session = await OpenSfmStep1Session.LatestAsync(project, token).ConfigureAwait(false);
        return session is not null && HasCalibration(session) ? session :
            throw new InvalidOperationException("Run Step 1 to obtain a current verified camera calibration before fitting GCPs.");
    }
}
