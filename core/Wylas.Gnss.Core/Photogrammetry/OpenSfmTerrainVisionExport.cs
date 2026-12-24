using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Wylas.Gnss.Core.Drone;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed record OpenSfmTerrainVisionReceipt(string? RelativeDirectory, string? Issue,
    IReadOnlyDictionary<string, string>? Artifacts = null, int? CameraCount = null,
    int? HorizontalEpsg = null, string? HeightUnit = null);

/// <summary>Publishes a revision-bound camera bundle for the existing Terrain Vision project importer.</summary>
public static class OpenSfmTerrainVisionExport
{
    private const string ExportParent = "04_Exports/TerrainVision";
    private const string CameraRelative = "1_initial/params/WYLAS" + Pix4dCalibration.CameraExportSuffix;
    private const string OffsetRelative = "1_initial/params/WYLAS_offset.xyz";
    private const string WktRelative = "1_initial/params/WYLAS_wkt.prj";
    private const string ReportRelative = "1_initial/report/report.xml";
    private const string ManifestRelative = "terrain-vision-export.json";
    private static readonly string[] RequiredFiles = [CameraRelative, OffsetRelative, WktRelative, ReportRelative, ManifestRelative];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal static async Task<OpenSfmTerrainVisionReceipt> CreateAsync(PhotogrammetryProject project,
        string step1Directory, OpenSfmInitialResult reconstruction, CancellationToken token)
    {
        try
        {
            string relative = RelativeDirectory(project, step1Directory);
            string destination = OpenSfmSurfaceSession.OwnedFile(ManagedDirectory(project), relative);
            string engine = OpenSfmSurfaceSession.OwnedFile(step1Directory, "engine");
            if (!string.Equals(engine, reconstruction.RunDirectory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Terrain Vision requires the engine from the current Step 1 revision.");
            if (reconstruction.CalibrationReviewSha256 is not string reviewHash || reconstruction.UnregisteredImages is { Length: > 0 })
                throw new InvalidDataException("Terrain Vision requires a complete Step 1 camera calibration.");

            string reviewPath = OpenSfmSurfaceSession.OwnedFile(engine, OpenSfmCalibrationReview.ArtifactName);
            string modelPath = OpenSfmSurfaceSession.OwnedFile(engine, "reconstruction.json");
            string tracksPath = OpenSfmSurfaceSession.OwnedFile(engine, "tracks.csv");
            await using var source = File.OpenRead(OpenSfmSurfaceSession.OwnedFile(engine, "initial-run.json"));
            using var seal = await JsonDocument.ParseAsync(source, cancellationToken: token).ConfigureAwait(false);
            var artifacts = seal.RootElement.GetProperty("artifacts");
            await using var reviewFile = await VerifyInputAsync(reviewPath, reviewHash, token).ConfigureAwait(false);
            string modelHash = artifacts.GetProperty("reconstruction.json").GetString()!;
            string tracksHash = artifacts.GetProperty("tracks.csv").GetString()!;
            await using var modelFile = await VerifyInputAsync(modelPath, modelHash, token).ConfigureAwait(false);
            await using var tracksFile = await VerifyInputAsync(tracksPath, tracksHash, token).ConfigureAwait(false);
            var review = await JsonSerializer.DeserializeAsync<OpenSfmCalibrationReview.Review>(reviewFile, Json, token).ConfigureAwait(false);
            if (review is null || review.Images.Length != reconstruction.CameraCount || review.UnregisteredImages.Length != 0 ||
                review.CoordinateReferenceSystem != project.RtkIntake?.Criteria.CoordinateCrs ||
                review.CoordinateEpoch != project.RtkIntake.Criteria.CoordinateEpoch)
                throw new InvalidDataException("The calibration review does not match the current camera roster and coordinate reference.");

            int epsg = project.OutputReference?.HorizontalEpsg ?? OpenSfmGridCameraReport.AutomaticEpsg(
                review.EnuOrigin.Longitude, review.EnuOrigin.Latitude, review.CoordinateReferenceSystem == RtkIntakeCriteria.Nad83Crs);
            var grid = await ProjectCoordinateTools.DefinePhotogrammetryOutputAsync(epsg, review.CoordinateReferenceSystem,
                review.Images.Select(row => (row.CalibratedGeographic.Longitude, row.CalibratedGeographic.Latitude)).ToArray(), token)
                .ConfigureAwait(false);
            var result = await OpenSfmTerrainVisionGeometry.BuildAsync(review, modelPath, tracksPath, epsg, grid.NativeUnit, token)
                .ConfigureAwait(false);
            string wkt = await ProjectCoordinateTools.ReadPhotogrammetryWktAsync(grid, token).ConfigureAwait(false);
            string sourceWkt = await ProjectCoordinateTools.ReadCoordinateWktAsync(review.CoordinateReferenceSystem, token).ConfigureAwait(false);
            string unit = UnitName(grid.NativeUnit);
            return await PublishAsync(destination, relative, wkt, sourceWkt, unit, grid, result, project.Id,
                review, reviewHash, modelHash, tracksHash, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or
                                      ArgumentException or JsonException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            return new(null, error.Message);
        }
    }

    public static async Task<string> VerifyAsync(PhotogrammetryProject project, string step1Directory,
        OpenSfmTerrainVisionReceipt receipt, CancellationToken token = default)
    {
        string relative = RelativeDirectory(project, step1Directory);
        if (receipt.Issue is not null || receipt.RelativeDirectory != relative || receipt.Artifacts is not { } hashes ||
            hashes.Count != RequiredFiles.Length || RequiredFiles.Any(name => !hashes.ContainsKey(name)))
            throw new InvalidDataException("No complete Terrain Vision bundle is available for this Step 1 revision.");
        string directory = OpenSfmSurfaceSession.OwnedFile(ManagedDirectory(project), relative);
        foreach (string name in RequiredFiles)
        {
            token.ThrowIfCancellationRequested();
            string digest = await OpenSfmSurfaceSession.HashAsync(OpenSfmSurfaceSession.OwnedFile(directory, name), token)
                .ConfigureAwait(false);
            if (!digest.Equals(hashes[name], StringComparison.Ordinal))
                throw new InvalidDataException($"The Terrain Vision export changed after processing. {name}");
        }
        return directory;
    }

    private static async Task<OpenSfmTerrainVisionReceipt> PublishAsync(string destination, string relative, string wkt,
        string sourceWkt, string unit, ProjectCrs grid, TerrainVisionGeometryResult result, Guid projectId,
        OpenSfmCalibrationReview.Review review, string reviewHash, string modelHash, string tracksHash, CancellationToken token)
    {
        string parent = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(parent);
        string staging = Path.Combine(parent, $".staging-{Guid.NewGuid():N}");
        string cameraPath = OpenSfmSurfaceSession.OwnedFile(staging, CameraRelative);
        string reportPath = OpenSfmSurfaceSession.OwnedFile(staging, ReportRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(cameraPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        try
        {
            await WriteCamerasAsync(cameraPath, result.Cameras, token).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(staging, OffsetRelative), Row(result.Offset) + Environment.NewLine, token)
                .ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(staging, WktRelative), wkt, token).ConfigureAwait(false);
            var xml = new XDocument(new XElement("report", new XAttribute("producer", "WYLAS GNSS Studio"),
                new XElement("coordinateSystem", new XElement("images", new XElement("horizontal", new XAttribute("wkt", sourceWkt))),
                    new XElement("output", new XElement("horizontal", new XAttribute("wkt", wkt), new XAttribute("linearUnits", unit)),
                        new XElement("vertical", new XAttribute("altitudeReference", "constShift"), new XAttribute("geoidHeight", "0"))))));
            await File.WriteAllTextAsync(reportPath, xml.ToString(), token).ConfigureAwait(false);

            var reopened = Pix4dCalibration.Read(cameraPath);
            if (reopened.DeclaredProjectedEpsg != grid.Epsg || reopened.OutputOffset != result.Offset ||
                reopened.ImageNames.Count != result.Cameras.Count || result.Cameras.Any(camera => reopened.GetCamera(camera.Name) != camera.Camera))
                throw new InvalidDataException("Terrain Vision camera parameters did not round-trip after writing.");

            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string name in RequiredFiles.Where(name => name != ManifestRelative))
                hashes.Add(name, await OpenSfmSurfaceSession.HashAsync(Path.Combine(staging, name), token).ConfigureAwait(false));
            var manifest = new
            {
                SchemaVersion = 1, ProjectId = projectId, Step1Revision = Path.GetFileName(destination),
                Source = new { review.CoordinateReferenceSystem, review.CoordinateEpoch, review.EnuOrigin,
                    CalibrationReviewSha256 = reviewHash, ReconstructionSha256 = modelHash, TracksSha256 = tracksHash },
                Frame = new { HorizontalEpsg = grid.Epsg, HorizontalUnit = unit, HeightUnit = unit, HeightReference = "ellipsoid",
                    GeoidOffsetMetres = 0, PixelConvention = review.OriginalImagePixelConvention, OutputOffset = result.Offset },
                CameraCount = result.Cameras.Count, GeometryAudit = result.Audit, Artifacts = hashes
            };
            string manifestPath = Path.Combine(staging, ManifestRelative);
            await using (var stream = new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, manifest, Json, token).ConfigureAwait(false);
            hashes.Add(ManifestRelative, await OpenSfmSurfaceSession.HashAsync(manifestPath, token).ConfigureAwait(false));
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
            return new(relative, null, hashes, result.Cameras.Count, grid.Epsg, unit);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                foreach (string name in RequiredFiles)
                    File.Delete(Path.Combine(staging, name));
                Directory.Delete(Path.GetDirectoryName(cameraPath)!);
                Directory.Delete(Path.GetDirectoryName(reportPath)!);
                Directory.Delete(Path.Combine(staging, "1_initial"));
                Directory.Delete(staging);
            }
        }
    }

    private static async Task WriteCamerasAsync(string path, IReadOnlyList<TerrainVisionCamera> cameras, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(file);
        string[] headers = ["fileName imageWidth imageHeight", "camera matrix K [3x3]", "radial distortion [3x1]",
            "tangential distortion [2x1]", "camera position t [3x1]", "camera rotation R [3x3]", "camera model m = K [R|-Rt] X"];
        foreach (string line in headers)
            await writer.WriteLineAsync(line.AsMemory(), token).ConfigureAwait(false);
        foreach (var entry in cameras)
        {
            var camera = entry.Camera;
            string[] rows = [FormattableString.Invariant($"{entry.Name} {camera.Width} {camera.Height}"), Row(camera.K1), Row(camera.K2),
                "0 0 1", Row(camera.Radial), FormattableString.Invariant($"{camera.P1:R} {camera.P2:R}"), Row(camera.Center),
                Row(camera.R1), Row(camera.R2), Row(camera.R3)];
            foreach (string line in rows)
                await writer.WriteLineAsync(line.AsMemory(), token).ConfigureAwait(false);
        }
    }

    private static string Row(Pix4dPoint3 point) => FormattableString.Invariant($"{point.X:R} {point.Y:R} {point.Z:R}");

    private static async Task<FileStream> VerifyInputAsync(string path, string expected, CancellationToken token)
    {
        var stream = File.OpenRead(path);
        try
        {
            var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
            if (actual != expected)
                throw new InvalidDataException($"A Step 1 input changed before Terrain Vision export. {Path.GetFileName(path)}");
            stream.Position = 0;
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static string ManagedDirectory(PhotogrammetryProject project)
    {
        string path = Path.Combine(Path.GetDirectoryName(project.Path)!, project.Name);
        if (new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Terrain Vision exports require a local project directory with no filesystem link.");
        return path;
    }

    private static string RelativeDirectory(PhotogrammetryProject project, string step1Directory)
    {
        string full = Path.GetFullPath(step1Directory);
        string revision = Path.GetFileName(full);
        string expected = OpenSfmSurfaceSession.OwnedFile(ManagedDirectory(project), $"01_Initial/{revision}");
        if (!revision.StartsWith("step1-", StringComparison.Ordinal) || !full.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The Step 1 revision must belong to the saved photogrammetry project.");
        return $"{ExportParent}/{revision}";
    }

    private static string UnitName(LinearUnit unit) => unit switch
    {
        LinearUnit.Meter => "metre",
        LinearUnit.InternationalFoot => "international foot",
        LinearUnit.UsSurveyFoot => "US survey foot",
        _ => throw new InvalidDataException("This Terrain Vision camera grid uses unsupported units.")
    };
}
