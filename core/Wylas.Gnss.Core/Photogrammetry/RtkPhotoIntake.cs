using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

public enum RtkPhotoCoordinateReference
{
    Wgs84, Nad83_2011
}

public enum RtkPhotoPositionSource
{
    DjiXmp, ExifGps
}

public sealed record RtkIntakeCriteria(
    double MaximumHorizontalSigmaMetres, double MaximumVerticalSigmaMetres,
    string CoordinateEvidence, decimal? CoordinateEpoch,
    RtkPhotoCoordinateReference CoordinateReference = RtkPhotoCoordinateReference.Wgs84,
    RtkPhotoPositionSource PositionSource = RtkPhotoPositionSource.DjiXmp,
    LinearUnit SourceHeightUnit = LinearUnit.Meter, ProjectGeoid SourceGeoid = ProjectGeoid.NoneEllipsoidal)
{
    public const string Wgs84CoordinateDescription = "EPSG:4979 · WGS 84 geographic 3D · ellipsoid metres · zero geoid offset";
    public const string Nad83CoordinateDescription = "EPSG:6319 · NAD83(2011) geographic 3D · ellipsoid metres · zero geoid offset";
    internal const string Wgs84Crs = "EPSG:4979";
    internal const string Nad83Crs = "EPSG:6319";

    [JsonIgnore]
    public string CoordinateDescription => (CoordinateReference, SourceHeightUnit, SourceGeoid) switch
    {
        (RtkPhotoCoordinateReference.Wgs84, LinearUnit.Meter, ProjectGeoid.NoneEllipsoidal) => Wgs84CoordinateDescription,
        (RtkPhotoCoordinateReference.Nad83_2011, LinearUnit.Meter, ProjectGeoid.NoneEllipsoidal) => Nad83CoordinateDescription,
        (_, _, ProjectGeoid.Geoid18Navd88) => $"EPSG:6349 · NAD83(2011) decimal degrees · NAVD88 / GEOID18 CONUS · {SourceHeightUnitLabel}",
        _ => $"{CoordinateCrs} · geographic decimal degrees · ellipsoid height · {SourceHeightUnitLabel}"
    };

    private string SourceHeightUnitLabel => SourceHeightUnit switch
    {
        LinearUnit.Meter => "metres",
        LinearUnit.InternationalFoot => "international feet",
        LinearUnit.UsSurveyFoot => "US survey feet",
        _ => throw new InvalidDataException("Choose a supported input height unit.")
    };

    [JsonIgnore]
    public string CoordinateCrs => CrsFor(CoordinateReference);

    [JsonIgnore]
    public string CanonicalCoordinateDescription => CoordinateReference switch
    {
        RtkPhotoCoordinateReference.Wgs84 => Wgs84CoordinateDescription,
        RtkPhotoCoordinateReference.Nad83_2011 => Nad83CoordinateDescription,
        _ => throw new InvalidDataException("Select a supported geographic ellipsoid reference for the photo coordinates.")
    };

    [JsonIgnore]
    public string PositionSourceDescription => PositionSource switch
    {
        RtkPhotoPositionSource.DjiXmp => "DJI XMP camera position",
        RtkPhotoPositionSource.ExifGps => "JPEG EXIF GPS camera position",
        _ => throw new InvalidDataException("Choose a supported photo position source.")
    };

    /// <summary>Reads the original numeric height in the declared input convention.</summary>
    public RtkPhotoSourcePosition? SourcePosition(DjiRtkPhoto photo) => PositionSource switch
    {
        RtkPhotoPositionSource.ExifGps when photo.ExifPosition is { } position =>
            new(position.LongitudeDegrees, position.LatitudeDegrees, position.EllipsoidHeightMetres),
        RtkPhotoPositionSource.ExifGps => null,
        RtkPhotoPositionSource.DjiXmp when photo is
            { LongitudeDegrees: double longitude, LatitudeDegrees: double latitude, EllipsoidHeightMetres: double height } =>
            new(longitude, latitude, height),
        RtkPhotoPositionSource.DjiXmp => null,
        _ => throw new InvalidDataException("Choose a supported photo position source.")
    };

    /// <summary>Returns an ellipsoid-only position. GEOID18 input requires the batch normalization.</summary>
    public RtkPhotoPosition? CameraPosition(DjiRtkPhoto photo) =>
        SourceGeoid == ProjectGeoid.NoneEllipsoidal && SourcePosition(photo) is { } source ? EllipsoidPosition(source) : null;

    internal RtkPhotoPosition EllipsoidPosition(RtkPhotoSourcePosition source) => new(source.LongitudeDegrees,
        source.LatitudeDegrees, HeightInMetres(source.Height));

    internal double HeightInMetres(double height) => SourceHeightUnit == LinearUnit.Meter ? height :
        (double)CoordinateUnits.Convert((decimal)height, SourceHeightUnit, LinearUnit.Meter);

    internal bool RequiresExifHeightCorroboration => PositionSource == RtkPhotoPositionSource.ExifGps &&
        (SourceHeightUnit != LinearUnit.Meter || SourceGeoid != ProjectGeoid.NoneEllipsoidal);

    internal static string CrsFor(RtkPhotoCoordinateReference reference) => reference switch
    {
        RtkPhotoCoordinateReference.Wgs84 => Wgs84Crs,
        RtkPhotoCoordinateReference.Nad83_2011 => Nad83Crs,
        _ => throw new InvalidDataException("Select a supported geographic ellipsoid reference for the photo coordinates.")
    };

    internal ProjectCoordinateSettings CoordinateSettings(string projectName) =>
        new(projectName, null,
            new(new(CoordinateCrs, CoordinateReference == RtkPhotoCoordinateReference.Nad83_2011 ? "NAD83(2011)" : "WGS 84 ensemble",
                    CoordinateEpoch, CoordinateHeightType.Ellipsoidal, null),
                GeographicAngleFormat.DecimalDegrees, LinearUnit.Meter),
            LinearUnit.Meter, LinearUnit.Meter);

    internal void Validate()
    {
        if (!double.IsFinite(MaximumHorizontalSigmaMetres) || MaximumHorizontalSigmaMetres <= 0 ||
            !double.IsFinite(MaximumVerticalSigmaMetres) || MaximumVerticalSigmaMetres <= 0)
            throw new ArgumentException("Enter positive finite horizontal and vertical uncertainty limits in metres.");
        if (string.IsNullOrWhiteSpace(CoordinateEvidence) || CoordinateEvidence.Length > 2000)
            throw new ArgumentException("Record the evidence for the declared photo coordinates, height reference and units (up to 2,000 characters).");
        _ = PositionSourceDescription;
        CoordinateUnits.RequireKnown(SourceHeightUnit);
        if (SourceGeoid is not (ProjectGeoid.NoneEllipsoidal or ProjectGeoid.Geoid18Navd88))
            throw new InvalidDataException("Choose an ellipsoid height or NAVD88 / GEOID18 CONUS source.");
        if (PositionSource == RtkPhotoPositionSource.DjiXmp &&
            (SourceHeightUnit != LinearUnit.Meter || SourceGeoid != ProjectGeoid.NoneEllipsoidal))
            throw new InvalidDataException("Native DJI XMP RtkAlt is supported as ellipsoid metres. Use verified EXIF GPS values for a different height declaration.");
        if (SourceGeoid == ProjectGeoid.Geoid18Navd88 &&
            (CoordinateReference != RtkPhotoCoordinateReference.Nad83_2011 || CoordinateEpoch != 2010m))
            throw new InvalidDataException("GEOID18 input requires NAD83(2011) and a confirmed coordinate epoch of 2010.0.");
        CoordinateSettings("RTK coordinate declaration").Validate();
    }
}

public sealed record RtkPhotoSelection(string Flight, string Path);

public sealed record RtkPhotoSourcePosition(double LongitudeDegrees, double LatitudeDegrees, double Height);

public sealed record RtkPhotoNormalization(IReadOnlyDictionary<string, RtkPhotoPosition> Positions, string Operation,
    string? Grid = null, string? GridSha256 = null, string? EngineVersion = null, string? Pipeline = null);

public sealed record RtkPhotoHeightCheck(double EllipsoidHeightMetres, string? GridSha256, double? GeoidUndulationMetres);

public sealed record RtkIntakePhoto(string Flight, string AbsolutePath, string? RelativePath,
    long? ByteLength, DateTime? LastWriteUtc, string? Sha256, DjiRtkPhoto? Metadata, IReadOnlyList<string> Issues)
{
    public string ImageName => Path.GetFileName(AbsolutePath);
    public bool Included => Issues.Count == 0;
    public RtkPhotoHeightCheck? HeightCheck { get; init; }
}

public sealed record RtkSourceAudit(RtkIntakePhoto Photo, string? VerifiedPath, string? Issue)
{
    internal DjiImagingMode? ImagingMode { get; init; }
}

internal sealed record DjiImagingMode(string? LensMode, bool? IsDewarped, string? FactoryCalibration);

/// <summary>Source admission, with no estimate of independent camera or ground accuracy.</summary>
public sealed class RtkPhotoIntake
{
    public const int MaximumPhotos = 5000;
    private const double HeightRepeatabilityMetres = 0.000001;
    private const string HeightConflict = "The declared EXIF height does not agree with DJI XMP RtkAlt after conversion to ellipsoid metres. Check the input height reference and unit.";
    public RtkIntakeCriteria Criteria { get; }
    public IReadOnlyList<RtkIntakePhoto> Photos { get; }

    internal RtkPhotoIntake(RtkIntakeCriteria criteria, IEnumerable<RtkIntakePhoto> photos)
    {
        Criteria = criteria;
        Photos = Array.AsReadOnly(photos.Select(photo => photo with
        {
            Issues = Array.AsReadOnly(photo.Issues.ToArray())
        }).ToArray());
    }

    /// <summary>Converts the admitted photo positions to their geographic ellipsoid frame and metres for reconstruction.</summary>
    public async Task<RtkPhotoNormalization> NormalizeCameraPositionsAsync(CancellationToken token = default)
    {
        ValidateSaved(Criteria, Photos);
        var included = Photos.Where(photo => photo.Included).ToArray();
        var normalized = await NormalizeAsync(Criteria, included, token).ConfigureAwait(false);
        if (Criteria.RequiresExifHeightCorroboration)
        {
            foreach (var photo in included)
            {
                double height = normalized.Positions[photo.ImageName].EllipsoidHeightMetres;
                if (!photo.Metadata!.CorroboratesEllipsoidHeight(height) ||
                    Math.Abs(photo.HeightCheck!.EllipsoidHeightMetres - height) > HeightRepeatabilityMetres)
                    throw new InvalidDataException($"{photo.ImageName} · {HeightConflict}");
            }
        }
        return normalized;
    }

    private static async Task<RtkPhotoNormalization> NormalizeAsync(RtkIntakeCriteria criteria,
        IReadOnlyList<RtkIntakePhoto> photos, CancellationToken token)
    {
        var inputs = photos.OrderBy(photo => photo.ImageName, StringComparer.Ordinal)
            .Select(photo => (photo.ImageName, Source: criteria.SourcePosition(photo.Metadata!)!)).ToArray();
        var positions = new Dictionary<string, RtkPhotoPosition>(inputs.Length, StringComparer.OrdinalIgnoreCase);
        var canonical = new ReadOnlyDictionary<string, RtkPhotoPosition>(positions);
        if (criteria.SourceGeoid == ProjectGeoid.Geoid18Navd88)
        {
            var reference = new GlobalCoordinateConvention(new("EPSG:6349", "NAD83(2011)", criteria.CoordinateEpoch,
                    CoordinateHeightType.Orthometric, ProjectCoordinateTools.Geoid18ConusVerticalReference),
                GeographicAngleFormat.DecimalDegrees, criteria.SourceHeightUnit);
            var points = inputs.Select(item => new Geoid18HeightPoint(item.ImageName, item.Source.LongitudeDegrees,
                item.Source.LatitudeDegrees, (decimal)item.Source.Height)).ToArray();
            var result = await ProjectCoordinateTools.ConvertGeoid18HeightsAsync(new(reference, LinearUnit.Meter, points), token)
                .ConfigureAwait(false);
            foreach (var point in result.Points)
                positions.Add(point.Id, new(point.Longitude, point.Latitude, (double)point.OutputHeight));
            return new(canonical, "GEOID18 CONUS h = H + N after converting the declared source unit to metres",
                result.Grid, result.GridSha256, result.EngineVersion, result.Pipeline);
        }

        foreach (var (name, position) in inputs)
        {
            token.ThrowIfCancellationRequested();
            positions.Add(name, criteria.EllipsoidPosition(position));
        }
        return new(canonical, criteria.SourceHeightUnit == LinearUnit.Meter ? "Identity ellipsoid metres" :
            "Ellipsoid height unit conversion to metres");
    }

    public static async Task<RtkPhotoIntake> ReviewAsync(IEnumerable<RtkPhotoSelection> selections,
        RtkIntakeCriteria criteria, IProgress<int>? inspectedCount = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(selections);
        ArgumentNullException.ThrowIfNull(criteria);
        criteria.Validate();
        var photos = new List<RtkIntakePhoto>();
        foreach (var selection in selections)
        {
            token.ThrowIfCancellationRequested();
            if (photos.Count == MaximumPhotos)
                throw new InvalidDataException($"An RTK intake review supports at most {MaximumPhotos:N0} source photographs.");
            ArgumentException.ThrowIfNullOrWhiteSpace(selection.Flight);
            string path = Path.GetFullPath(selection.Path);
            if (!IsJpeg(path))
                throw new InvalidDataException("Choose JPEG source photographs for DJI RTK review.");
            photos.Add(await InspectAsync(path, selection.Flight.Trim(), criteria, token).ConfigureAwait(false));
            inspectedCount?.Report(photos.Count);
        }
        if (photos.Count == 0)
            throw new InvalidDataException("Select at least one original JPEG photograph.");

        var nameCounts = photos.ToLookup(photo => photo.ImageName, StringComparer.OrdinalIgnoreCase);
        var eventCounts = photos.Where(photo => photo.Metadata?.CaptureUtc is not null).ToLookup(EventKey);
        for (int i = 0; i < photos.Count; i++)
        {
            var photo = photos[i];
            var issues = new List<string>(photo.Issues);
            if (nameCounts[photo.ImageName].Count() > 1)
                issues.Add("The filename is repeated in the selected dataset.");
            if (photo.Metadata?.CaptureUtc is not null && DuplicateEvent(photo, eventCounts[EventKey(photo)]))
                issues.Add("The UTC exposure time is repeated for this camera or its serial number is ambiguous.");
            photos[i] = photo with { Issues = issues };
        }
        if (criteria.RequiresExifHeightCorroboration && photos.Any(photo => photo.Included))
        {
            var candidates = photos.Where(photo => photo.Included).ToArray();
            var normalized = await NormalizeAsync(criteria, candidates, token).ConfigureAwait(false);
            for (int i = 0; i < photos.Count; i++)
            {
                var photo = photos[i];
                if (!photo.Included)
                    continue;
                double height = normalized.Positions[photo.ImageName].EllipsoidHeightMetres;
                double? undulation = normalized.GridSha256 is not null
                    ? height - criteria.HeightInMetres(criteria.SourcePosition(photo.Metadata!)!.Height) : null;
                photos[i] = photo.Metadata!.CorroboratesEllipsoidHeight(height)
                    ? photo with { HeightCheck = new(height, normalized.GridSha256, undulation) }
                    : photo with { Issues = [HeightConflict] };
            }
        }
        return new(criteria, photos);
    }

    private static (string Model, DateTimeOffset? Time) EventKey(RtkIntakePhoto photo) =>
        (photo.Metadata?.CameraModel?.ToUpperInvariant() ?? "", photo.Metadata?.CaptureUtc);

    private static bool DuplicateEvent(RtkIntakePhoto photo, IEnumerable<RtkIntakePhoto> group) =>
        group.Count(other => string.IsNullOrWhiteSpace(photo.Metadata?.CameraSerialNumber) ||
            string.IsNullOrWhiteSpace(other.Metadata?.CameraSerialNumber) ||
            string.Equals(photo.Metadata.CameraSerialNumber, other.Metadata.CameraSerialNumber,
                StringComparison.OrdinalIgnoreCase)) > 1;

    private static async Task<RtkIntakePhoto> InspectAsync(string path, string flight, RtkIntakeCriteria criteria,
        CancellationToken token)
    {
        long? length = null;
        DateTime? modified = null;
        string? digest = null;
        try
        {
            await using var file = File.OpenRead(path);
            length = file.Length;
            modified = File.GetLastWriteTimeUtc(file.SafeFileHandle);
            digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
            file.Position = 0;
            var metadata = DjiRtkPhoto.Read(file);
            return new(flight, path, null, length, modified, digest, metadata, CheckMetadata(metadata, criteria));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(flight, path, null, length, modified, digest, null, [error.Message]);
        }
    }

    private static IReadOnlyList<string> CheckMetadata(DjiRtkPhoto metadata, RtkIntakeCriteria criteria)
    {
        bool verifyHeight = criteria.RequiresExifHeightCorroboration;
        var issues = metadata.Issues.Where(issue => !verifyHeight || issue != DjiRtkPhoto.RawHeightDisagreement).ToList();
        bool eligible = verifyHeight ? metadata.RtkMetadataEligibleForHeightCheck : metadata.RtkMetadataEligible;
        if (!eligible && issues.Count == 0)
            issues.Add("This JPEG does not carry the required DJI Fixed RTK metadata.");
        if (issues.Count == 0 && (criteria.SourcePosition(metadata) is not { } source ||
                !double.IsFinite(source.Height) || source.Height is < -100_000 or > 100_000))
            issues.Add("The selected source has no complete and finite camera position at a plausible height.");
        if (metadata.EastSigmaMetres is double east && metadata.NorthSigmaMetres is double north &&
            Math.Sqrt(east * east + north * north) > criteria.MaximumHorizontalSigmaMetres)
            issues.Add("Reported horizontal uncertainty exceeds the selected limit.");
        if (metadata.UpSigmaMetres is double up && up > criteria.MaximumVerticalSigmaMetres)
            issues.Add("Reported vertical uncertainty exceeds the selected limit.");
        return issues;
    }

    internal static bool IsJpeg(string path) =>
        Path.GetExtension(path).Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(path).Equals(".jpeg", StringComparison.OrdinalIgnoreCase);

    internal static void ValidateSaved(RtkIntakeCriteria? criteria, IReadOnlyList<RtkIntakePhoto>? photos)
    {
        if (criteria is null || photos is null || photos.Count is 0 or > MaximumPhotos)
            throw new InvalidDataException("The RTK project is missing its input criteria or photo roster.");
        criteria.Validate();
        foreach (var photo in photos)
        {
            if (photo is null || string.IsNullOrWhiteSpace(photo.Flight) || string.IsNullOrWhiteSpace(photo.AbsolutePath) ||
                !Path.IsPathFullyQualified(photo.AbsolutePath) || !IsJpeg(photo.AbsolutePath) ||
                photo.AbsolutePath.Contains('\0') ||
                (photo.RelativePath is { } relative && (Path.IsPathRooted(relative) || !IsJpeg(relative) || relative.Contains('\0'))) ||
                photo.Issues is null || photo.Issues.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException("The RTK photo roster contains an invalid entry.");
            if (photo.Included &&
                (photo.ByteLength is null or <= 0 || photo.LastWriteUtc is not { Kind: DateTimeKind.Utc } ||
                 photo.Sha256 is not { Length: 64 } || !photo.Sha256.All(Uri.IsHexDigit) ||
                 photo.Metadata is not { Issues: not null } metadata || CheckMetadata(metadata, criteria).Count != 0 ||
                 !HasValidHeightCheck(photo, metadata, criteria)))
                throw new InvalidDataException("An included source lacks valid Fixed RTK metadata or source evidence.");
        }
        var included = photos.Where(photo => photo.Included).ToArray();
        var events = included.ToLookup(EventKey);
        if (included.Length == 0 ||
            included.Select(photo => photo.ImageName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != included.Length ||
            included.Any(photo => DuplicateEvent(photo, events[EventKey(photo)])))
            throw new InvalidDataException("The project requires at least one eligible photo and unique included files and camera events.");
    }

    private static bool HasValidHeightCheck(RtkIntakePhoto photo, DjiRtkPhoto metadata, RtkIntakeCriteria criteria)
    {
        if (!criteria.RequiresExifHeightCorroboration)
            return photo.HeightCheck is null;
        if (photo.HeightCheck is not { } check || !metadata.CorroboratesEllipsoidHeight(check.EllipsoidHeightMetres))
            return false;
        double sourceHeightMetres = criteria.HeightInMetres(criteria.SourcePosition(metadata)!.Height);
        if (criteria.SourceGeoid == ProjectGeoid.Geoid18Navd88)
            return check.GridSha256 == ProjectCoordinateTools.Geoid18ConusGridSha256 &&
                check.GeoidUndulationMetres is >= -100 and <= 100 &&
                Math.Abs(check.EllipsoidHeightMetres - (sourceHeightMetres + check.GeoidUndulationMetres.Value)) <= HeightRepeatabilityMetres;
        return check.GridSha256 is null && check.GeoidUndulationMetres is null &&
            Math.Abs(check.EllipsoidHeightMetres - sourceHeightMetres) <= HeightRepeatabilityMetres;
    }

    internal static async Task<RtkSourceAudit> AuditAsync(RtkIntakePhoto photo, string projectDirectory,
        CancellationToken token)
    {
        try
        {
            if (photo.RelativePath is string relative)
            {
                string path = Path.GetFullPath(relative, projectDirectory);
                try
                {
                    return await VerifyAsync(path, photo, token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                {
                    // If the relative path is absent, check the recorded original location.
                }
            }
            return await VerifyAsync(photo.AbsolutePath, photo, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(photo, null, error.Message);
        }
    }

    private static async Task<RtkSourceAudit> VerifyAsync(string path, RtkIntakePhoto photo, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        if (file.Length != photo.ByteLength ||
            !Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false))
                .Equals(photo.Sha256, StringComparison.OrdinalIgnoreCase))
            return new(photo, null, "The JPEG bytes differ from the recorded source.");
        file.Position = 0;
        var observed = DjiRtkPhoto.Read(file, out var imagingMode);
        bool eligible = photo.HeightCheck is { } height ? observed.RtkMetadataEligibleForHeightCheck &&
            observed.CorroboratesEllipsoidHeight(height.EllipsoidHeightMetres) : observed.RtkMetadataEligible;
        if (photo.Metadata is not { } stored || !eligible ||
            !observed.MatchesSavedSource(stored))
            return new(photo, null, "JPEG metadata differs from the accepted RTK camera record.");
        return new(photo, path, null) { ImagingMode = imagingMode };
    }
}
