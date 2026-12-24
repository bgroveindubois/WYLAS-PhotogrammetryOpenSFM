using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Drone;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

public readonly record struct PhotogrammetryGroundPointId(Guid SourceId, string Name);

public sealed record PhotogrammetryGroundPoint(PhotogrammetryGroundPointId Id,
    decimal Northing, decimal Easting, decimal Height, string Description, ProjectMapPosition Location)
{
    [JsonIgnore] public string Name => Id.Name;
    [JsonIgnore] public bool IsGcp => Description.Trim().Equals("GCP", StringComparison.OrdinalIgnoreCase);
}

public sealed record PhotogrammetryGroundSource(Guid Id, string SourcePath, string? RelativePath, string Sha256,
    DateTimeOffset ImportedUtc, ProjectCrs Grid, LinearUnit HeightUnit, ProjectGeoid Geoid,
    IReadOnlyList<PhotogrammetryGroundPoint> Points);

public sealed record PhotogrammetryGroundMark(PhotogrammetryGroundPointId PointId, string ImageName, string ImageSha256,
    Pix4dPixel Pixel, int Width, int Height, DateTimeOffset MarkedUtc);

/// <summary>Project-scoped surveyed points and manually measured original-image positions for review.</summary>
public sealed class PhotogrammetryGroundControl
{
    private const string SidecarName = "ground-control.json";
    private const int MaximumSourceBytes = 8 * 1024 * 1024;
    private const int MaximumSidecarBytes = 16 * 1024 * 1024;
    private const int MaximumPointsPerSource = 10_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private readonly PhotogrammetryProject project;
    private readonly string projectDirectory;
    private readonly PhotogrammetryOutputReference reference;
    private readonly byte[]? savedFingerprint;

    public string SidecarPath { get; }
    public IReadOnlyList<PhotogrammetryGroundSource> Sources { get; }
    public IReadOnlyList<PhotogrammetryGroundPoint> Points { get; }
    public IReadOnlyList<PhotogrammetryGroundMark> Marks { get; }
    public IReadOnlyList<PhotogrammetryGroundPointId> QcFlaggedPoints { get; }
    public PhotogrammetryGcpSiteAppliedRegistration? SiteRegistration { get; }
    internal Guid ProjectId => project.Id;
    internal string ProjectPath => project.Path;
    internal string? SavedSha256 => savedFingerprint is null ? null : Convert.ToHexStringLower(savedFingerprint);

    private PhotogrammetryGroundControl(PhotogrammetryProject project, State state, byte[]? savedFingerprint)
    {
        this.project = project;
        this.savedFingerprint = savedFingerprint;
        projectDirectory = Path.GetDirectoryName(project.Path)!;
        SidecarPath = SidecarForProject(projectDirectory, project.Name);
        reference = state.Reference;
        Sources = Array.AsReadOnly(state.Sources.Select(source => source with
            { Points = Array.AsReadOnly(source.Points.ToArray()) }).ToArray());
        Points = Array.AsReadOnly(Sources.SelectMany(source => source.Points).ToArray());
        Marks = Array.AsReadOnly(state.Marks.ToArray());
        QcFlaggedPoints = Array.AsReadOnly(state.QcFlaggedPoints?.ToArray() ?? []);
        SiteRegistration = state.SiteRegistration is { } registration ? registration with
        {
            Fit = registration.Fit with
            {
                Residuals = Array.AsReadOnly(registration.Fit.Residuals.Select(row => row with
                {
                    Point = row.Point with { Evidence = Array.AsReadOnly(row.Point.Evidence.ToArray()) }
                }).ToArray())
            }
        } : null;
    }

    public static Task<PhotogrammetryGroundControl> OpenAsync(PhotogrammetryProject project, CancellationToken token = default) =>
        Task.Run(() =>
        {
            ArgumentNullException.ThrowIfNull(project);
            var current = project.OutputReference;
            if (current?.HorizontalEpsg is null)
                throw new InvalidOperationException("Save a projected project reference before opening ground control.");
            current.ValidateSettings();
            string path = SidecarForProject(Path.GetDirectoryName(project.Path)!, project.Name);
            byte[]? payload = ReadSidecar(path, token);
            if (payload is null)
                return new PhotogrammetryGroundControl(project, new(1, project.Id, current, [], []), null);
            try
            {
                var state = JsonSerializer.Deserialize<State>(payload, Json);
                Validate(state, project.Id, current);
                return new PhotogrammetryGroundControl(project, state!, SHA256.HashData(payload));
            }
            catch (JsonException error)
            {
                throw new InvalidDataException("The project ground-control file is invalid.", error);
            }
        }, token);

    internal static string SidecarForProject(string directory, string name) =>
        Path.Combine(directory, name, "00_Project", SidecarName);

    /// <summary>Reads PNEZD in the saved projected CRS's native XY units and the saved elevation unit/reference.</summary>
    public async Task<PhotogrammetryGroundControl> ImportPnezdAsync(string path, CancellationToken token = default)
    {
        string absolute = Path.GetFullPath(path);
        var (parsed, sha256) = await Task.Run(() => ReadPnezd(absolute, token), token).ConfigureAwait(false);
        if (Sources.Any(source => source.Sha256 == sha256))
            throw new InvalidDataException("These exact PNEZD source bytes have already been imported.");
        int epsg = reference.HorizontalEpsg!.Value;
        var (grid, geographicCrs) = await ProjectCoordinateTools.DefinePhotogrammetryProjectGridAsync(epsg, token)
            .ConfigureAwait(false);
        int geographic = geographicCrs == RtkIntakeCriteria.Nad83Crs ? 6318 : 4326;
        // Map longitude and latitude use the project's geographic datum, as do the photo priors on the flight map.
        var positions = await ProjectCoordinateTools.TransformAsync(epsg, geographic,
            parsed.Select(point => (point.East, point.North)).ToArray(), token).ConfigureAwait(false);
        var locations = positions.Select(point => new ProjectMapPosition((double)point.East, (double)point.North)).ToArray();
        if (locations.Any(location => !location.Valid))
            throw new InvalidDataException("The project grid produced an invalid ground-control map location.");
        await ProjectCoordinateTools.DefinePhotogrammetryOutputAsync(epsg, geographicCrs,
            locations.Select(location => (location.Longitude, location.Latitude)).ToArray(), token).ConfigureAwait(false);

        var id = Guid.NewGuid();
        var points = parsed.Select((point, i) => new PhotogrammetryGroundPoint(new(id, point.Name),
            point.North, point.East, point.Height, point.Description, locations[i])).ToArray();
        string relative = Path.GetRelativePath(projectDirectory, absolute);
        var source = new PhotogrammetryGroundSource(id, absolute, Path.IsPathRooted(relative) ? null : relative,
            sha256, DateTimeOffset.UtcNow, grid, reference.HeightUnit, reference.Geoid, points);
        return await SaveAsync([.. Sources, source], Marks, QcFlaggedPoints, token).ConfigureAwait(false);
    }

    public async Task<PhotogrammetryGroundControl> SetMarkAsync(PhotogrammetryGroundPointId id, string imageName,
        string imageSha256, Pix4dPixel pixel, CancellationToken token = default)
    {
        RequirePoint(id);
        var photo = project.RtkIntake?.Photos.SingleOrDefault(candidate => candidate.Included &&
            candidate.ImageName.Equals(imageName, StringComparison.Ordinal));
        if (photo?.Sha256 is not { } digest || !digest.Equals(imageSha256, StringComparison.OrdinalIgnoreCase) ||
            photo.Metadata is not { } metadata)
            throw new InvalidDataException("Choose an exact admitted JPEG and its saved fingerprint before marking.");
        if (!Inside(pixel, metadata.Width, metadata.Height))
            throw new InvalidDataException("Mark a finite pixel inside the original full-resolution JPEG.");
        var audit = await RtkPhotoIntake.AuditAsync(photo, projectDirectory, token).ConfigureAwait(false);
        if (audit.Issue is not null)
            throw new InvalidDataException($"The JPEG could not be verified for marking. {audit.Issue}");
        var mark = new PhotogrammetryGroundMark(id, imageName, digest, pixel, metadata.Width, metadata.Height,
            DateTimeOffset.UtcNow);
        return await SaveAsync(Sources, [.. Marks.Where(entry => entry.PointId != id || entry.ImageName != imageName), mark],
            QcFlaggedPoints, token).ConfigureAwait(false);
    }

    public Task<PhotogrammetryGroundControl> RemoveMarkAsync(PhotogrammetryGroundPointId id, string imageName,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        RequirePoint(id);
        var remaining = Marks.Where(mark => mark.PointId != id || mark.ImageName != imageName).ToArray();
        return remaining.Length == Marks.Count ? Task.FromResult(this) : SaveAsync(Sources, remaining, QcFlaggedPoints, token);
    }

    public Task<PhotogrammetryGroundControl> SetQcFlagAsync(PhotogrammetryGroundPointId id, bool flagged,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!RequirePoint(id).IsGcp)
            throw new InvalidDataException("Choose an imported point with description GCP to set its QC flag.");
        if (QcFlaggedPoints.Contains(id) == flagged)
            return Task.FromResult(this);
        IReadOnlyList<PhotogrammetryGroundPointId> updated = flagged
            ? [.. QcFlaggedPoints, id] : QcFlaggedPoints.Where(point => point != id).ToArray();
        return SaveAsync(Sources, Marks, updated, token);
    }

    public async Task<PhotogrammetryGroundControl> ApplySiteRegistrationAsync(PhotogrammetryGcpSiteMeasurements measurements,
        IReadOnlySet<PhotogrammetryGroundPointId> excluded, bool allowScale = false, bool allowRotation = false,
        CancellationToken token = default)
    {
        if (measurements.ProjectId != ProjectId || measurements.Reference != reference ||
            measurements.GroundControlSha256 != SavedSha256 || measurements.HeightUnit != reference.HeightUnit)
            throw new InvalidDataException("Ground control or the project reference changed. Reopen the fit preview.");
        var coded = Points.Where(point => point.IsGcp).Select(point => point.Id).ToHashSet();
        var qc = QcFlaggedPoints.ToHashSet();
        var expected = Marks.Where(mark => coded.Contains(mark.PointId)).GroupBy(mark => mark.PointId)
            .ToDictionary(group => group.Key, group => group.ToHashSet());
        if (measurements.Points.Count != expected.Count || measurements.Points.Any(point =>
                !expected.Remove(point.PointId, out var expectedMarks) || !expectedMarks.SetEquals(point.Evidence) ||
                point.IsQcCheck != qc.Contains(point.PointId)))
            throw new InvalidDataException("The fit preview no longer matches the saved GCP marks or QC flags. Reopen the fit preview.");
        var fit = PhotogrammetryGcpSiteRegistration.Fit(measurements, excluded, allowScale, allowRotation);
        if (fit.Transform is null)
            throw new InvalidDataException(fit.Issue ?? "No valid ground control registration is available to apply.");
        var registration = new PhotogrammetryGcpSiteAppliedRegistration(Guid.NewGuid(), project.Id, DateTimeOffset.UtcNow,
            measurements.Step1Revision, measurements.CalibrationSha256, measurements.GroundControlSha256, reference,
            measurements.HorizontalUnit, measurements.HeightUnit, measurements.GeoidGridSha256, allowScale, allowRotation, fit);
        var step1 = await PhotogrammetryGcpSiteRegistration.RequireCalibrationAsync(project, token).ConfigureAwait(false);
        if (!registration.MatchesStep1(step1))
            throw new InvalidDataException("Step 1 changed. Reopen the fit preview.");
        await step1.VerifyReviewAsync(token).ConfigureAwait(false);
        return await SaveAsync(Sources, Marks, QcFlaggedPoints, token, registration).ConfigureAwait(false);
    }

    private PhotogrammetryGroundPoint RequirePoint(PhotogrammetryGroundPointId id) =>
        Points.FirstOrDefault(point => point.Id == id)
        ?? throw new InvalidDataException("Choose an imported point from this photogrammetry project.");

    internal byte[]? RequireCurrent(CancellationToken token)
    {
        byte[]? current = ReadSidecar(SidecarPath, token);
        if (savedFingerprint is null ? current is not null :
            current is null || !savedFingerprint.AsSpan().SequenceEqual(SHA256.HashData(current)))
            throw new IOException("Ground control changed. Reopen the project ground-control workspace before another review or edit.");
        return current;
    }

    private async Task<PhotogrammetryGroundControl> SaveAsync(IReadOnlyList<PhotogrammetryGroundSource> sources,
        IReadOnlyList<PhotogrammetryGroundMark> marks, IReadOnlyList<PhotogrammetryGroundPointId> flags, CancellationToken token,
        PhotogrammetryGcpSiteAppliedRegistration? registration = null)
    {
        var state = new State(1, project.Id, reference, sources, marks, flags.Count > 0 ? flags : null, registration ?? SiteRegistration);
        Validate(state, project.Id, reference);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(state, Json);
        if (payload.Length > MaximumSidecarBytes)
            throw new InvalidDataException("The project ground-control file exceeds 16 MiB.");
        token.ThrowIfCancellationRequested();
        string directory = Path.GetDirectoryName(SidecarPath)!;
        Directory.CreateDirectory(directory);
        // A ground-control save cannot race replacement of the project reference or admitted JPEG roster.
        using var projectLock = new FileStream(Path.Combine(directory, "rtk-manifest.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
        byte[]? current = RequireCurrent(token);
        string temporary = Path.Combine(directory, $".ground-control-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await output.WriteAsync(payload, token).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            if (current is null)
                File.Move(temporary, SidecarPath);
            else
                File.Replace(temporary, SidecarPath, destinationBackupFileName: null);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return new(project, state, SHA256.HashData(payload));
    }

    private static (List<GnssProjectImports.PnezdInputPoint> Points, string Sha256) ReadPnezd(string source, CancellationToken token)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] payload = ReadBounded(input, MaximumSourceBytes, token);
        using var stream = new MemoryStream(payload, writable: false);
        var points = GnssProjectImports.ReadPnezdPoints(stream, MaximumPointsPerSource, token);
        if (points.Select(point => point.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != points.Count)
            throw new InvalidDataException("Ground-control PNEZD IDs must be unique within each source file.");
        return (points, Convert.ToHexStringLower(SHA256.HashData(payload)));
    }

    private static byte[]? ReadSidecar(string path, CancellationToken token)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return ReadBounded(input, MaximumSidecarBytes, token);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static byte[] ReadBounded(FileStream stream, int maximumBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (stream.Length is <= 0 || stream.Length > maximumBytes)
            throw new InvalidDataException($"The source file is empty or exceeds {maximumBytes / (1024 * 1024)} MiB.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        return bytes;
    }

    private static bool Inside(Pix4dPixel pixel, int width, int height) =>
        double.IsFinite(pixel.X) && double.IsFinite(pixel.Y) && pixel.X >= 0 && pixel.Y >= 0 &&
        pixel.X < width && pixel.Y < height;

    private static bool Sha(string? digest) => digest is { Length: 64 } && digest.All(Uri.IsHexDigit);

    private static void Validate(State? state, Guid projectId, PhotogrammetryOutputReference reference)
    {
        if (state is not { SchemaVersion: 1, Sources: not null, Marks: not null } ||
            state.ProjectId != projectId || state.Reference != reference)
            throw new InvalidDataException("Ground control must belong to this project and its saved reference.");
        var sourceIds = new HashSet<Guid>();
        var sourceDigests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pointIds = new HashSet<PhotogrammetryGroundPointId>();
        var gcps = new HashSet<PhotogrammetryGroundPointId>();
        foreach (var source in state.Sources)
        {
            if (source is null || source.Id == Guid.Empty || !sourceIds.Add(source.Id) ||
                string.IsNullOrWhiteSpace(source.SourcePath) || !Path.IsPathFullyQualified(source.SourcePath) ||
                source.SourcePath.Contains('\0') ||
                source.RelativePath is { } relative && (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains('\0')) ||
                !Sha(source.Sha256) || !sourceDigests.Add(source.Sha256) || source.ImportedUtc == default ||
                source.Grid is null || source.Grid.Epsg != reference.HorizontalEpsg || !Enum.IsDefined(source.Grid.NativeUnit) ||
                source.HeightUnit != reference.HeightUnit || source.Geoid != reference.Geoid ||
                source.Points is null || source.Points.Count is 0 or > MaximumPointsPerSource)
                throw new InvalidDataException("Invalid or duplicate ground-control source evidence.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var point in source.Points)
            {
                if (point is null || point.Id.SourceId != source.Id || string.IsNullOrWhiteSpace(point.Name) ||
                    !names.Add(point.Name) || point.Description is null || !point.Location.Valid || !pointIds.Add(point.Id))
                    throw new InvalidDataException("Invalid or duplicate ground-control point in the project sidecar.");
                if (point.IsGcp)
                    gcps.Add(point.Id);
            }
        }
        foreach (var id in state.QcFlaggedPoints ?? [])
        {
            if (!gcps.Contains(id))
                throw new InvalidDataException("Invalid or duplicate GCP quality-control flag in the project sidecar.");
        }
        if (state.QcFlaggedPoints is { } flags && flags.Distinct().Count() != flags.Count)
            throw new InvalidDataException("Duplicate GCP quality-control flag in the project sidecar.");
        var observed = new HashSet<(PhotogrammetryGroundPointId, string)>();
        foreach (var mark in state.Marks)
        {
            if (!ValidMark(mark) || !pointIds.Contains(mark!.PointId) || !observed.Add((mark.PointId, mark.ImageName)))
                throw new InvalidDataException("Invalid or duplicate ground-control image mark in the project sidecar.");
        }
        if (state.SiteRegistration is { } registration)
            ValidateRegistration(registration, state, gcps);
    }

    private static bool ValidMark(PhotogrammetryGroundMark? mark) => mark is not null &&
        !string.IsNullOrWhiteSpace(mark.ImageName) && mark.ImageName.IndexOfAny(['/', '\\', '\0']) < 0 &&
        Sha(mark.ImageSha256) && Inside(mark.Pixel, mark.Width, mark.Height) && mark.MarkedUtc != default;

    private static void ValidateRegistration(PhotogrammetryGcpSiteAppliedRegistration registration, State state,
        HashSet<PhotogrammetryGroundPointId> gcps)
    {
        if (registration.Id == Guid.Empty || registration.ProjectId != state.ProjectId || registration.Reference != state.Reference ||
            registration.AppliedUtc == default || registration.AppliedUtc.Offset != TimeSpan.Zero ||
            registration.Step1Revision is not { Length: > 6 } revision || !revision.StartsWith("step1-", StringComparison.Ordinal) ||
            revision.IndexOfAny(['/', '\\', '\0']) >= 0 || !Sha(registration.CalibrationSha256) || !Sha(registration.GroundControlSha256) ||
            registration.GeoidGridSha256 != (state.Reference.Geoid == ProjectGeoid.Geoid18Navd88
                ? ProjectCoordinateTools.Geoid18ConusGridSha256 : null) ||
            registration.HeightUnit != state.Reference.HeightUnit || !Enum.IsDefined(registration.HorizontalUnit) ||
            state.Sources.Any(source => source.Grid.NativeUnit != registration.HorizontalUnit) || registration.Fit is not
            { Issue: null, IncludedCount: > 0, Residuals: not null, Transform: { } transform } fit ||
            transform.AllowScale != registration.AllowScale || transform.AllowRotation != registration.AllowRotation ||
            !new[] { transform.PivotEasting, transform.PivotNorthing, transform.DeltaEast, transform.DeltaNorth,
                transform.DeltaHeight, transform.Scale, transform.RotationDegrees }.All(double.IsFinite) || transform.Scale <= 0 ||
            (!transform.AllowScale && transform.Scale != 1) || (!transform.AllowRotation && transform.RotationDegrees != 0) ||
            Math.Abs(transform.RotationDegrees) > 180 || fit.Residuals.Count == 0)
            throw new InvalidDataException("Invalid project GCP registration evidence.");
        var targets = state.Sources.SelectMany(source => source.Points).Where(point => gcps.Contains(point.Id))
            .ToDictionary(point => point.Id, point => new Pix4dPoint3((double)point.Easting, (double)point.Northing, (double)point.Height));
        var seen = new HashSet<PhotogrammetryGroundPointId>();
        int used = 0;
        foreach (var row in fit.Residuals)
        {
            if (row?.Point is not { Evidence.Count: > 0 } point || !targets.TryGetValue(point.PointId, out var target) ||
                !seen.Add(point.PointId) || target != point.Surveyed ||
                (point.IsQcCheck && row.Included) ||
                point.Evidence.Any(mark => !ValidMark(mark) || mark.PointId != point.PointId) ||
                point.Evidence.Select(mark => mark.ImageName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != point.Marks ||
                (point.Measured is { } measured ? !measured.Finite || point.Issue is not null || point.Marks < 2 ||
                    point is not { ReprojectionPixels: >= 0 and <= Pix4dTriangulation.MaximumReprojectionPixels,
                        RayAngleDegrees: >= Pix4dTriangulation.MinimumRayAngleDegrees and <= 90 } ||
                    row.Residual is not { Finite: true } residual || (transform.Apply(measured) - point.Surveyed - residual).Length > 1e-7 :
                    string.IsNullOrWhiteSpace(point.Issue) || row.Included || row.Residual is not null))
                throw new InvalidDataException("Invalid GCP source or residual in the saved site registration.");
            if (row.Included)
                used++;
        }
        if (used != fit.IncludedCount || (registration.IsLocalSite && used < 2))
            throw new InvalidDataException("The saved GCP registration has inconsistent fit counts.");
    }

    private sealed record State(int SchemaVersion, Guid ProjectId, PhotogrammetryOutputReference Reference,
        IReadOnlyList<PhotogrammetryGroundSource> Sources, IReadOnlyList<PhotogrammetryGroundMark> Marks,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<PhotogrammetryGroundPointId>? QcFlaggedPoints = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        PhotogrammetryGcpSiteAppliedRegistration? SiteRegistration = null);
}
