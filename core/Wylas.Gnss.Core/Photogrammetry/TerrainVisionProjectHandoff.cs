using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wylas.Gnss.Core.Drone;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed record TerrainVisionHandoffResult(string ProjectPath, string CloudPath, string OrthoPath,
    int MatchedPhotos, string Step1Revision, string Step2Revision, string Step3Revision, Guid? RegistrationId, string Frame);

/// <summary>Creates a referenced project for the Terrain Vision 0.3.89 project and photo readers.</summary>
public static class TerrainVisionProjectHandoff
{
    private const string LasArtifact = "engine/undistorted/depthmaps/fused.las";
    private const string LazArtifact = "engine/undistorted/depthmaps/fused.laz";
    private const string OrthoArtifact = "engine/products/ortho.tif";
    private const string RasterAudit = "engine/products/raster-validation.json";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static async Task<TerrainVisionHandoffResult> CreateAsync(PhotogrammetryProject project,
        string target, bool registered = true, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        target = Path.GetFullPath(target);
        string directory = Path.GetDirectoryName(target)!;
        if (!target.EndsWith(".wylas", StringComparison.OrdinalIgnoreCase) || !Directory.Exists(directory))
            throw new ArgumentException("Save a new .wylas project in an existing folder.", nameof(target));
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException("Choose a new Terrain Vision project filename.");
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
        var current = await OpenSfmSurfaceSession.StatusAsync(project, token).ConfigureAwait(false);
        if (current.Step1 is not { HasTerrainVisionExport: true } calibration)
            throw new InvalidOperationException(current.Step1?.Receipt.TerrainVision?.Issue ??
                "Complete a Step 1 review with verified calibrated cameras and original photos before handoff.");
        if (current.Step2 is not { Receipt.State: OpenSfmSurfaceState.Review } dense ||
            current.Step3 is not { Receipt.State: OpenSfmSurfaceState.Review } raster)
            throw new InvalidOperationException("Complete current Step 2 and Step 3 reviews before handoff.");

        if (!registered)
            throw new InvalidOperationException(PhotogrammetryRegisteredDeliverables.PendingShift);
        var control = await PhotogrammetryGroundControl.OpenAsync(project, token).ConfigureAwait(false);
        if (!PhotogrammetryRegisteredDeliverables.HasCurrentShift(control, calibration))
            throw new InvalidOperationException(control.SiteRegistration is null
                ? PhotogrammetryRegisteredDeliverables.PendingShift : PhotogrammetryRegisteredDeliverables.StaleShift);
        var registration = control.SiteRegistration!;

        string cameraDirectory = await calibration.VerifyTerrainVisionExportAsync(project, token).ConfigureAwait(false);
        await dense.VerifyReviewAsync(token).ConfigureAwait(false);
        await raster.VerifyReviewAsync(token).ConfigureAwait(false);
        string denseArtifact = dense.Receipt.Artifacts!.ContainsKey(LazArtifact) ? LazArtifact : LasArtifact;
        string cloud = OpenSfmSurfaceSession.OwnedFile(dense.DirectoryPath, denseArtifact);
        string ortho = OpenSfmSurfaceSession.OwnedFile(raster.DirectoryPath, OrthoArtifact);
        string rawAudit = OpenSfmSurfaceSession.OwnedFile(raster.DirectoryPath, RasterAudit);
        string las = OpenSfmSurfaceSession.OwnedFile(dense.DirectoryPath, LasArtifact);
        string cameraFile = OpenSfmSurfaceSession.OwnedFile(cameraDirectory,
            $"1_initial/params/WYLAS{Pix4dCalibration.CameraExportSuffix}");
        var cameras = Pix4dCalibration.Read(cameraFile);
        int epsg = cameras.DeclaredProjectedEpsg ?? throw new InvalidDataException("The camera bundle has no verified project grid.");
        var output = project.OutputReference;
        var (grid, _) = await ProjectCoordinateTools.DefinePhotogrammetryProjectGridAsync(epsg, token).ConfigureAwait(false);
        string horizontalUnit = Unit(grid.NativeUnit);
        string verticalUnit = Unit(output?.HeightUnit ?? LinearUnit.Meter);
        string crs = $"EPSG:{epsg}";
        bool useGeoid = output?.Geoid == ProjectGeoid.Geoid18Navd88;
        if (output?.HorizontalEpsg is int expected && expected != epsg)
            throw new InvalidDataException("The camera bundle and project output grid disagree.");
        var sources = await project.AuditRtkSourcesAsync(token).ConfigureAwait(false);
        var photos = sources.ToDictionary(item => item.Photo.ImageName, StringComparer.OrdinalIgnoreCase);
        if (cameras.ImageNames.Count != photos.Count || !cameras.ImageNames.All(photos.ContainsKey) ||
            photos.Values.Any(item => item.VerifiedPath is null || item.Issue is not null))
            throw new InvalidDataException("Every Terrain Vision camera must have an unchanged original photo in the project.");
        foreach (string excluded in dense.Receipt.Coverage?.ExcludedRegisteredImages ?? [])
            if (!photos.Remove(excluded))
                throw new InvalidDataException("The dense source has an invalid retained-camera selection.");
        if (photos.Count < 3)
            throw new InvalidDataException("Terrain Vision requires at least three accepted calibrated photos.");
        string photoRoot = PhotosRoot(photos.Values.Select(item => item.VerifiedPath!).ToArray());

        var cloudInfo = await ReadCloudAsync(las, token).ConfigureAwait(false);
        var orthoInfo = await ReadOrthoAsync(rawAudit, crs, token).ConfigureAwait(false);
        string cloudId = Guid.NewGuid().ToString("N");
        string orthoId = Guid.NewGuid().ToString("N");
        // Terrain applies this placement once to the internal grid inputs and the camera bundle.
        var transform = registration.Transform;
        var placement = GridGround.FromRegistration(transform);
        using var placementJson = JsonDocument.Parse(placement.PythonGeometry());
        var sourceSnapshot = new
        {
            project_id = project.Id, project = Relative(directory, project.Path),
            step1_revision = Path.GetFileName(calibration.DirectoryPath),
            step2_revision = Path.GetFileName(dense.DirectoryPath), step3_revision = Path.GetFileName(raster.DirectoryPath),
            step1_camera_bundle_sha256 = cameras.Sha256, cloud_sha256 = dense.Receipt.Artifacts[denseArtifact],
            ortho_sha256 = raster.Receipt.Artifacts![OrthoArtifact], registration_id = registration.Id,
            grid_crs = crs, horizontal_unit = horizontalUnit, vertical_unit = verticalUnit,
            surface_height_reference = useGeoid ? "NAVD88 / GEOID18 CONUS" : "Ellipsoid height",
            camera_height_reference = "Ellipsoid height", camera_height_unit = horizontalUnit,
            coordinate_epoch = calibration.Receipt.CoordinateEpoch, checkpoint_review = calibration.Receipt.State.ToString(),
            output_space = "ground",
            fit = transform
        };
        var cameraManifest = CameraManifest(cameras, photos, photoRoot, cloudId, orthoId, crs, horizontalUnit,
            verticalUnit, useGeoid, placement);
        var payload = new
        {
            schema = 1, name = Path.GetFileNameWithoutExtension(target), features = Array.Empty<object>(),
            datasets = new[]
            {
                Dataset(cloudId, cloud, Path.GetExtension(cloud).Equals(".laz", StringComparison.OrdinalIgnoreCase) ? "LAZ" : "LAS",
                    directory, "primary", crs, horizontalUnit, verticalUnit, cloudInfo),
                Dataset(orthoId, ortho, "Drafting imagery", directory, "secondary", crs, horizontalUnit, verticalUnit, orthoInfo)
            },
            settings = new
            {
                project_crs = cameras.OutputCrsWkt, output_crs = "", horizontal_unit = horizontalUnit,
                vertical_unit = verticalUnit, output_horizontal_unit = horizontalUnit, output_vertical_unit = verticalUnit,
                output_space = sourceSnapshot.output_space, grid_ground = placementJson.RootElement, pix4d_photos = cameraManifest,
                studio_handoff = sourceSnapshot
            },
            history = new[] { new { at = DateTimeOffset.UtcNow, operation = "Studio photogrammetry handoff", source = sourceSnapshot } }
        };

        string staging = Path.Combine(directory, $".terrain-handoff-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(file, payload, Json, token).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
            var latest = await OpenSfmSurfaceSession.StatusAsync(project, token).ConfigureAwait(false);
            if (latest.Step1?.DirectoryPath != calibration.DirectoryPath || latest.Step2?.DirectoryPath != dense.DirectoryPath ||
                latest.Step3?.DirectoryPath != raster.DirectoryPath ||
                (await PhotogrammetryRegisteredDeliverables.CurrentShiftAsync(project, latest.Step1, token).ConfigureAwait(false))?.Id != registration.Id)
                throw new InvalidDataException("The selected handoff sources changed during verification. Review the current results and try again.");
            token.ThrowIfCancellationRequested();
            File.Move(staging, target);
        }
        finally { File.Delete(staging); }
        return new(target, cloud, ortho, photos.Count, sourceSnapshot.step1_revision, sourceSnapshot.step2_revision,
            sourceSnapshot.step3_revision, registration.Id,
            registration.IsLocalSite ? "Local Site" : "Registered Grid");
    }

    private static object CameraManifest(Pix4dCalibration cameras, IReadOnlyDictionary<string, RtkSourceAudit> photos,
        string photoRoot, string cloudId, string orthoId, string crs, string horizontalUnit, string verticalUnit,
        bool geoid, GridGround placement)
    {
        object[] rows = cameras.ImageNames.Where(photos.ContainsKey).Select(name =>
        {
            var pose = cameras.GetCamera(name);
            var photo = photos[name];
            if (photo.Photo.Metadata is not { } metadata || (metadata.Width, metadata.Height) != (pose.Width, pose.Height))
                throw new InvalidDataException($"Original image dimensions disagree with calibration. {name}");
            return (object)new
            {
                name, width = pose.Width, height = pose.Height,
                intrinsics = new[] { Triple(pose.K1), Triple(pose.K2), [0, 0, 1] },
                radial = Triple(pose.Radial), tangential = new[] { pose.P1, pose.P2 }, center = Triple(pose.Center),
                rotation = new[] { Triple(pose.R1), Triple(pose.R2), Triple(pose.R3) },
                path = Relative(photoRoot, photo.VerifiedPath!), sha256 = photo.Photo.Sha256,
                candidates = Array.Empty<string>(), wrong_size = false, unreadable = false, match_note = "Verified Studio original"
            };
        }).ToArray();

        return new
        {
            schema = 1, calibration_id = cameras.Sha256, calibration = "WYLAS GNSS Studio calibrated photographs",
            camera_export = cameras.CameraExportPath, flights_root = photoRoot, crs = CompactWkt(cameras.OutputCrsWkt),
            offset = Triple(cameras.OutputOffset), images = rows,
            height_evidence = new { output_vertical_reference = "constShift", output_geoid_shift = 0.0 },
            reference_sources = new[] { cloudId, orthoId },
            alignment = new
            {
                project_frame = new { crs = CompactWkt(cameras.OutputCrsWkt), xy = horizontalUnit, z = verticalUnit },
                z_unit = horizontalUnit, height_mode = geoid ? "geoid18" : "same", coordinate_mode = "calibrated",
                geometry = PhotoGeometry(cloudId, crs, horizontalUnit, verticalUnit, placement)
            }
        };
    }

    // Terrain Vision 0.3.89 fingerprints the source geometry via Python's sorted-key JSON representation.
    private static string PhotoGeometry(string cloudId, string crs, string xy, string z, GridGround placement)
    {
        string ground = placement.PythonGeometry();
        string payload = $"{{\"grid_ground\": {ground}, \"point_clouds\": [[\"{cloudId}\", \"project_units\", \"{crs}\", \"{xy}\", \"{z}\", [1.0, 1.0], \"grid\", {{}}, []]]}}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private static object Dataset(string id, string path, string kind, string directory, string role, string crs,
        string xy, string z, object metadata) => new
    {
        id, role, path = Relative(directory, path), name = Path.GetFileNameWithoutExtension(path), kind, crs,
        horizontal_unit = xy, vertical_unit = z, space = "grid", storage = "reference", coordinate_mode = "project_units",
        metadata
    };

    private static async Task<object> ReadCloudAsync(string path, CancellationToken token)
    {
        byte[] header = new byte[375];
        await using var file = File.OpenRead(path);
        await file.ReadExactlyAsync(header, token).ConfigureAwait(false);
        if (!header.AsSpan(0, 4).SequenceEqual("LASF"u8) || header[24] != 1 || header[25] != 4)
            throw new InvalidDataException("Terrain Vision requires the verified Studio LAS 1.4 header.");
        ulong pointCount = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(247));
        double Axis(int offset) => BinaryPrimitives.ReadDoubleLittleEndian(header.AsSpan(offset));
        double[] min = [Axis(187), Axis(203), Axis(219)], max = [Axis(179), Axis(195), Axis(211)];
        if (pointCount == 0 || min.Zip(max).Any(axis => !double.IsFinite(axis.First) || !double.IsFinite(axis.Second) || axis.First > axis.Second))
            throw new InvalidDataException("The Studio point cloud header has no usable extent.");
        return new { point_count = pointCount, bounds = new[] { min, max }, version = "1.4", point_format = header[104] & 63 };
    }

    private static async Task<object> ReadOrthoAsync(string path, string crs, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        using var audit = await JsonDocument.ParseAsync(file, cancellationToken: token).ConfigureAwait(false);
        var root = audit.RootElement;
        int width = root.GetProperty("width").GetInt32(), height = root.GetProperty("height").GetInt32();
        double[] affine = root.GetProperty("geotransform").EnumerateArray().Select(item => item.GetDouble()).ToArray();
        if (root.GetProperty("horizontalCrs").GetString() != crs || width <= 0 || height <= 0 ||
            affine.Length != 6 || affine.Any(value => !double.IsFinite(value)))
            throw new InvalidDataException("The orthomosaic does not match the verified project grid and raster dimensions.");
        var corners = new[] { (0, 0), (width, 0), (0, height), (width, height) }
            .Select(p => (X: affine[0] + p.Item1 * affine[1] + p.Item2 * affine[2],
                Y: affine[3] + p.Item1 * affine[4] + p.Item2 * affine[5])).ToArray();
        return new { width, height, band_count = 4, driver = "GTiff", pixel_grid = false,
            bounds = new[] { new[] { corners.Min(p => p.X), corners.Min(p => p.Y), 0 },
                new[] { corners.Max(p => p.X), corners.Max(p => p.Y), 0 } } };
    }

    private static string PhotosRoot(string[] paths)
    {
        string? root = Path.GetDirectoryName(paths[0]);
        while (root is not null)
        {
            if (paths.All(path => Path.GetRelativePath(root, path) is var relative && !Path.IsPathRooted(relative) &&
                    relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0] != ".."))
                return root;
            root = Path.GetDirectoryName(root);
        }
        throw new InvalidOperationException("Terrain Vision 0.3.89 requires the original matched photos under one drive or share.");
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
    private static double[] Triple(Pix4dPoint3 point) => [point.X, point.Y, point.Z];

    private static string Unit(LinearUnit unit) => unit switch
    {
        LinearUnit.Meter => "meter", LinearUnit.InternationalFoot => "foot", LinearUnit.UsSurveyFoot => "us_survey_foot",
        _ => throw new InvalidDataException("Terrain Vision requires supported horizontal and vertical units.")
    };

    private static string CompactWkt(string wkt)
    {
        bool quoted = false;
        var text = new StringBuilder(wkt.Length);
        foreach (char character in wkt)
        {
            if (character == '"')
                quoted = !quoted;
            if (quoted || !char.IsWhiteSpace(character))
                text.Append(character);
        }
        return text.ToString();
    }

    private sealed record GridGround(double base_e, double base_n, double base_z, double scale, double rotation,
        double shift_e, double shift_n, double shift_z)
    {
        internal static GridGround FromRegistration(PhotogrammetryGcpSiteTransform fit)
        {
            // Terrain Vision saves the inverse (ground to grid) of Studio's grid to registered mapping.
            var (sine, cosine) = Math.SinCos(fit.RotationDegrees * Math.PI / 180);
            double inverse = 1 / fit.Scale;
            return new(fit.PivotEasting, fit.PivotNorthing, 0, inverse, -fit.RotationDegrees,
                -(cosine * fit.DeltaEast + sine * fit.DeltaNorth) * inverse,
                -(-sine * fit.DeltaEast + cosine * fit.DeltaNorth) * inverse, -fit.DeltaHeight);
        }

        internal string PythonGeometry()
        {
            // JSON numbers used here are read into Python before Terrain Vision serializes its fingerprint.
            static string AsPython(double value)
            {
                string formatted = value.ToString("R", CultureInfo.InvariantCulture).ToLowerInvariant();
                return !formatted.Contains('.') && !formatted.Contains('e') ? formatted + ".0" : formatted;
            }
            return $"{{\"base_e\": {AsPython(base_e)}, \"base_n\": {AsPython(base_n)}, \"base_z\": {AsPython(base_z)}, " +
                $"\"rotation\": {AsPython(rotation)}, \"scale\": {AsPython(scale)}, \"shift_e\": {AsPython(shift_e)}, " +
                $"\"shift_n\": {AsPython(shift_n)}, \"shift_z\": {AsPython(shift_z)}}}";
        }
    }
}
