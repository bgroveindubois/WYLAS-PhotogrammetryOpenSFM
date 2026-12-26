using System.Globalization;
using System.Text.Json;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed record OpenSfmCameraGroup(string Id, string Flight, FlightCameraCalibrationKey? Key,
    IReadOnlyList<string> ImageNames, string? IdentityIssue = null);

public sealed record OpenSfmCameraGroupBinding(string Flight, FlightCameraCalibrationKey Key,
    FlightCameraCalibrationRevision Revision);

public sealed class OpenSfmCameraGroupPlan(IEnumerable<OpenSfmCameraGroupBinding> bindings)
{
    public IReadOnlyList<OpenSfmCameraGroupBinding> Bindings { get; } = Array.AsReadOnly(bindings.ToArray());
}

public sealed record OpenSfmCameraCalibrationCandidate(OpenSfmCameraGroup Group, FlightCameraLens Lens,
    FlightCameraCalibrationSource Source, FlightCameraCalibrationMetrics Metrics);

public static partial class OpenSfmInitialWorker
{
    public const string CameraGroupsArtifactName = "camera-groups.json";

    /// <summary>Reads the imaging identity from each admitted, hash-verified original JPEG.</summary>
    public static async Task<IReadOnlyList<OpenSfmCameraGroup>> DiscoverCameraGroupsAsync(PhotogrammetryProject project,
        CancellationToken token = default)
    {
        var sources = await project.AuditRtkSourcesAsync(token).ConfigureAwait(false);
        RequireVerifiedCameraSources(sources);
        return Array.AsReadOnly(GroupCameraInputs(sources).Select(group => group.Group).ToArray());
    }

    private static void RequireVerifiedCameraSources(IReadOnlyList<RtkSourceAudit> sources)
    {
        if (sources.Any(item => item.VerifiedPath is null || item.Issue is not null || item.Photo.Metadata is null))
            throw new InvalidDataException("Reverify the included RTK source images before choosing or running camera calibration.");
    }

    private static CameraInputGroup[] GroupCameraInputs(IReadOnlyList<RtkSourceAudit> sources)
    {
        return sources.Select(source =>
        {
            var metadata = source.Photo.Metadata!;
            var mode = source.ImagingMode;
            bool hasImagingIdentity = !string.IsNullOrWhiteSpace(metadata.CameraSerialNumber) &&
                !string.IsNullOrWhiteSpace(metadata.CameraModel) && mode?.LensMode is "WideCamera" && mode.IsDewarped.HasValue;
            var factoryLens = ReadFactoryLens(mode?.FactoryCalibration, metadata.Width, metadata.Height,
                out string? factoryDate, out string? factorySignature);
            FlightCameraCalibrationKey? key = hasImagingIdentity && factorySignature is not null
                ? new FlightCameraCalibrationKey(metadata.CameraSerialNumber!, metadata.CameraModel!, mode!.LensMode!,
                    metadata.Width, metadata.Height, mode.IsDewarped!.Value, factorySignature).Normalize()
                : null;
            string? issue = key is not null ? null : hasImagingIdentity
                ? "No verified dated factory lens was found in the originals. Library calibration is unavailable."
                : "Camera serial or imaging mode could not be verified. This image uses a separate native camera model.";
            string? observedCalibration = factorySignature ?? (mode?.FactoryCalibration is string raw
                ? CameraCalibrationFormat.Hash(raw) : null);
            var identity = new CameraGroupIdentity(source.Photo.Flight, metadata.CameraSerialNumber?.Trim().ToUpperInvariant(),
                metadata.CameraModel?.Trim().ToUpperInvariant(), metadata.Width, metadata.Height, mode?.LensMode,
                mode?.IsDewarped, observedCalibration, hasImagingIdentity ? null : source.Photo.ImageName);
            return (Identity: identity, Key: key, Factory: mode?.IsDewarped == false ? factoryLens : null,
                FactoryDate: factoryDate, Issue: issue, Photo: source.Photo.ImageName);
        }).GroupBy(input => input.Identity).Select(same =>
        {
            var item = same.First();
            var group = new OpenSfmCameraGroup("wylas-" + CameraCalibrationFormat.Hash(same.Key), same.Key.Flight,
                item.Key, Array.AsReadOnly(same.Select(member => member.Photo).Order(StringComparer.Ordinal).ToArray()), item.Issue);
            return new CameraInputGroup(group, item.Factory, same.Key.Width, same.Key.Height, item.FactoryDate);
        }).OrderBy(group => group.Group.Flight, StringComparer.Ordinal).ThenBy(group => group.Group.Id, StringComparer.Ordinal).ToArray();
    }

    private static FlightCameraLens? ReadFactoryLens(string? calibration, int width, int height, out string? date,
        out string? signature)
    {
        date = null;
        signature = null;
        if (calibration is null)
            return null;
        var fields = calibration.Split(';');
        if (fields.Length != 2 || width <= 0 || height <= 0 ||
            !DateOnly.TryParseExact(fields[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return null;
        var values = fields[1].Split(',').Select(field =>
            double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : double.NaN).ToArray();
        if (values.Length != 9 || values.Any(value => !double.IsFinite(value)) || values[0] <= 0 || values[1] <= 0 ||
            Math.Abs(values[2]) >= width / 2d || Math.Abs(values[3]) >= height / 2d)
            return null;
        double longEdge = Math.Max(width, height);
        var lens = new FlightCameraLens(FlightCameraProjection.Brown, values[0] / longEdge, values[1] / longEdge,
            values[2] / longEdge, values[3] / longEdge, values[4], values[5], values[8], values[6], values[7]);
        date = fields[0];
        signature = FlightCameraCalibrationKey.CreateFactorySignature(date, lens);
        return lens;
    }

    private static CameraGroupManifest PrepareCameraGroups(CameraInputGroup[] groups, OpenSfmCameraGroupPlan? plan,
        OpenSfmCameraProfile profile)
    {
        var bindings = new Dictionary<(string Flight, FlightCameraCalibrationKey Key), FlightCameraCalibrationRevision>();
        foreach (var binding in plan?.Bindings ?? [])
        {
            var key = binding.Key.Normalize();
            if (!binding.Revision.HasVerifiedApproval || binding.Revision.Key != key)
                throw new InvalidDataException("The selected camera calibration must be a verified library approval for this exact camera and mode.");
            if (!bindings.TryAdd((binding.Flight, key), binding.Revision))
                throw new InvalidDataException("Choose one approved camera calibration revision per flight and camera mode.");
        }

        bool libraryFixed = bindings.Count > 0;
        if (libraryFixed && profile is not (OpenSfmCameraProfile.AdjustedPerspective or OpenSfmCameraProfile.AutoRtkFlightBrown))
            throw new InvalidOperationException("Use the standard camera mode with approved library calibrations, or use a factory camera trial.");
        if (bindings.Keys.Any(key => !groups.Any(group => group.Group.Flight == key.Flight && group.Group.Key == key.Key)))
            throw new InvalidDataException("A selected calibration no longer matches an admitted flight and its original camera mode.");
        bool fixedIntrinsics = libraryFixed || profile == OpenSfmCameraProfile.DjiFactoryBrownFixedTrial;
        var planned = groups.Select(group =>
        {
            var identity = group.Group;
            FlightCameraCalibrationRevision? revision = null;
            if (libraryFixed && (identity.Key is null || !bindings.TryGetValue((identity.Flight, identity.Key), out revision)))
                throw new InvalidOperationException("OpenSfM cannot mix fixed and adjusted optics. Select an approved revision for each included flight and camera group, or run with all camera optics adjustable.");
            FlightCameraLens? lens = profile switch
            {
                OpenSfmCameraProfile.AdjustedPerspective or OpenSfmCameraProfile.AutoRtkFlightBrown => revision?.Lens,
                OpenSfmCameraProfile.DjiFactoryBrownFixedTrial or OpenSfmCameraProfile.DjiFactoryBrownAdjustedTrial =>
                    identity.Key is not null && group.FactoryLens is not null ? group.FactoryLens :
                    throw new InvalidOperationException("A DJI Brown trial requires dated, un-dewarped originals for every camera group."),
                _ => throw new ArgumentOutOfRangeException(nameof(profile))
            };
            return new CameraGroupRunItem(identity, group.Width, group.Height, group.FactoryDate, revision?.RevisionId, lens);
        }).ToArray();

        return new(1, fixedIntrinsics, planned);
    }

    private static void VerifyGroupModels(JsonElement models, CameraGroupManifest manifest,
        IReadOnlySet<string> needed, bool requireSeedValues)
    {
        var planned = manifest.Groups.ToDictionary(group => group.Group.Id, StringComparer.Ordinal);
        foreach (var model in models.EnumerateObject())
        {
            if (!planned.TryGetValue(model.Name, out var camera) ||
                model.Value.GetProperty("width").GetInt32() != camera.Width ||
                model.Value.GetProperty("height").GetInt32() != camera.Height)
                throw new InvalidDataException("OpenSfM wrote an unexpected group camera model or changed its declared dimensions.");
            if (camera.OverrideLens is not { } lens)
                continue;
            if (!requireSeedValues && !manifest.FixedIntrinsics)
                continue;
            var expected = JsonSerializer.SerializeToElement(lens.ToOpenSfmCameraModel(camera.Group.Key!), Json);
            foreach (var parameter in expected.EnumerateObject())
            {
                if (!model.Value.TryGetProperty(parameter.Name, out var actual) || parameter.Value.ValueKind != actual.ValueKind ||
                    (actual.ValueKind == JsonValueKind.Number
                        ? Math.Abs(Number(actual) - parameter.Value.GetDouble()) > 1e-12
                        : actual.GetString() != parameter.Value.GetString()))
                    throw new InvalidDataException($"OpenSfM changed a declared group camera calibration. {camera.Group.Flight} · {parameter.Name}");
            }
        }
        if (needed.Any(key => !models.TryGetProperty(key, out _)))
            throw new InvalidDataException("OpenSfM omitted a camera model required by the verified flight roster.");
    }

    internal static void VerifyGroupRoster(JsonElement reconstruction, CameraGroupManifest manifest)
    {
        var imageGroups = GroupByImage(manifest);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var shot in reconstruction.GetProperty("shots").EnumerateObject())
        {
            string camera = shot.Value.GetProperty("camera").GetString()!;
            if (!imageGroups.TryGetValue(shot.Name, out string? expected) || camera != expected)
                throw new InvalidDataException($"OpenSfM changed a registered photo's flight camera group. {shot.Name}");
            used.Add(camera);
        }
        VerifyGroupModels(reconstruction.GetProperty("cameras"), manifest, used, requireSeedValues: false);
    }

    private static Dictionary<string, string> GroupByImage(CameraGroupManifest manifest) => manifest.Groups
        .SelectMany(group => group.Group.ImageNames.Select(image => (Image: image, group.Group.Id)))
        .ToDictionary(row => row.Image, row => row.Id, StringComparer.Ordinal);

    internal sealed record CameraGroupManifest(int SchemaVersion, bool FixedIntrinsics, CameraGroupRunItem[] Groups);
    internal sealed record CameraGroupRunItem(OpenSfmCameraGroup Group, int Width, int Height, string? FactoryCalibrationDate,
        string? ApprovedRevisionId, FlightCameraLens? OverrideLens);

    private sealed record CameraInputGroup(OpenSfmCameraGroup Group, FlightCameraLens? FactoryLens, int Width, int Height,
        string? FactoryDate);
    private sealed record CameraGroupIdentity(string Flight, string? Serial, string? Model, int Width, int Height,
        string? LensMode, bool? IsDewarped, string? FactorySignature, string? UnverifiedImage);
}
