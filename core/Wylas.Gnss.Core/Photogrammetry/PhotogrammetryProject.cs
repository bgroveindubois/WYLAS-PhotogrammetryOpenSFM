using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Drone;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed record PhotogrammetryCameraSource(
    string? RelativePath, string AbsolutePath, long ByteLength, DateTime LastWriteUtc, string Sha256);

/// <summary>A standalone calibration or RTK source review workspace.</summary>
public sealed class PhotogrammetryProject
{
    private const int RtkVersion = 2;
    private const int OutputReferenceVersion = 3;
    private const int ConfiguredRtkVersion = 4;
    private const int MaximumManifestBytes = 32 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        MaxDepth = 12,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public string Path { get; }
    public string Name { get; }
    public Guid Id { get; }
    public DateTimeOffset CreatedUtc { get; }
    /// <summary>The RTK reconstruction reference or optional calibration review declaration.</summary>
    public ProjectCoordinateSettings? Coordinates { get; }
    public PhotogrammetryCameraSource? CameraSource { get; }
    public RtkPhotoIntake? RtkIntake { get; }
    public PhotogrammetryOutputReference? OutputReference { get; }
    public bool IsRtkProject => RtkIntake is not null || manifest.SchemaVersion == ConfiguredRtkVersion;
    public bool CanConfigureRtkReference => manifest.SchemaVersion == ConfiguredRtkVersion && RtkIntake is null;

    private readonly Manifest manifest;
    private readonly byte[] manifestFingerprint;

    private PhotogrammetryProject(string path, Manifest manifest, byte[] payload)
    {
        this.manifest = manifest;
        manifestFingerprint = SHA256.HashData(payload);
        Path = path;
        Name = manifest.Name;
        Id = manifest.Id;
        CreatedUtc = manifest.CreatedUtc;
        Coordinates = manifest.Coordinates;
        CameraSource = manifest.CameraSource;
        OutputReference = manifest.OutputReference;
        if (manifest.Rtk is { } rtk)
            RtkIntake = new(rtk.Criteria, rtk.Photos);
    }

    public static Task<PhotogrammetryProject> CreateAsync(PhotogrammetryProjectLayout layout, string cameraExportPath,
        ProjectCoordinateSettings? coordinates = null, CancellationToken token = default) =>
        Task.Run(() => Create(layout, cameraExportPath, coordinates, token), token);

    public static Task<PhotogrammetryProject> OpenAsync(string projectPath, CancellationToken token = default) =>
        Task.Run(() => Open(projectPath, token), token);

    public Task VerifySavedRevisionAsync(CancellationToken token = default) => Task.Run(() =>
        RequireSavedRevision("The saved photogrammetry project changed. Reopen it to review the current settings.", token), token);

    public static async Task<PhotogrammetryProject> CreateConfiguredRtkAsync(PhotogrammetryProjectLayout layout,
        PhotogrammetryOutputReference outputReference, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        await ValidateConfiguredReferenceAsync(outputReference, token).ConfigureAwait(false);
        string name = System.IO.Path.GetFileNameWithoutExtension(layout.ProjectFilePath);
        var manifest = new Manifest(ConfiguredRtkVersion, Guid.NewGuid(), name, DateTimeOffset.UtcNow,
            null, null, OutputReference: outputReference, Revision: Guid.NewGuid());
        return SaveNew(layout, manifest, token);
    }

    public async Task<PhotogrammetryProject> UpdateConfiguredRtkReferenceAsync(
        PhotogrammetryOutputReference outputReference, CancellationToken token = default)
    {
        if (!CanConfigureRtkReference)
            throw new InvalidOperationException("The project reference can only be edited before importing photos.");
        await ValidateConfiguredReferenceAsync(outputReference, token).ConfigureAwait(false);
        return SaveRevision(manifest with { OutputReference = outputReference, Revision = Guid.NewGuid() }, token);
    }

    public async Task<PhotogrammetryProject> AttachRtkIntakeAsync(RtkPhotoIntake intake, bool confirmExclusions,
        CancellationToken token = default, bool replaceExisting = false)
    {
        if (manifest.SchemaVersion != ConfiguredRtkVersion)
            throw new InvalidOperationException("Open a configured RTK project to import photos into it.");
        if (RtkIntake is not null && !replaceExisting)
            throw new InvalidOperationException("Confirm replacement of the existing photo intake before importing another roster.");
        var rtk = await PrepareRtkAsync(System.IO.Path.GetDirectoryName(Path)!, intake, confirmExclusions,
            OutputReference, token, validateProjectCoordinates: true).ConfigureAwait(false);
        return SaveRevision(manifest with
        {
            Rtk = rtk,
            Coordinates = rtk.Criteria.CoordinateSettings(Name),
            Revision = Guid.NewGuid()
        }, token);
    }

    public static Task<PhotogrammetryProject> CreateRtkAsync(PhotogrammetryProjectLayout layout,
        RtkPhotoIntake intake, bool confirmExclusions, CancellationToken token = default,
        PhotogrammetryOutputReference? outputReference = null) =>
        Task.Run(async () =>
        {
            ArgumentNullException.ThrowIfNull(layout);
            var rtk = await PrepareRtkAsync(layout.OutputDirectory, intake, confirmExclusions, outputReference, token)
                .ConfigureAwait(false);
            string name = System.IO.Path.GetFileNameWithoutExtension(layout.ProjectFilePath);
            var manifest = new Manifest(outputReference is null ? RtkVersion : OutputReferenceVersion,
                Guid.NewGuid(), name, DateTimeOffset.UtcNow, null, rtk.Criteria.CoordinateSettings(name), rtk, outputReference);
            return SaveNew(layout, manifest, token);
        }, token);

    private static async Task ValidateConfiguredReferenceAsync(PhotogrammetryOutputReference outputReference,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(outputReference);
        int epsg = ValidateConfiguredReference(outputReference);
        token.ThrowIfCancellationRequested();
        var (_, geographicCrs) = await ProjectCoordinateTools.DefinePhotogrammetryProjectGridAsync(epsg, token)
            .ConfigureAwait(false);
        if (outputReference.Geoid == ProjectGeoid.Geoid18Navd88 && geographicCrs != RtkIntakeCriteria.Nad83Crs)
            throw new InvalidDataException("NAVD88 / GEOID18 requires a project grid in NAD83(2011).");
    }

    private static int ValidateConfiguredReference(PhotogrammetryOutputReference outputReference)
    {
        outputReference.ValidateSettings();
        return outputReference.HorizontalEpsg ??
            throw new InvalidDataException("Select the project's projected EPSG coordinate system before saving.");
    }

    private static async Task<RtkManifest> PrepareRtkAsync(string projectDirectory, RtkPhotoIntake intake,
        bool confirmExclusions, PhotogrammetryOutputReference? outputReference, CancellationToken token,
        bool validateProjectCoordinates = false)
    {
        ArgumentNullException.ThrowIfNull(intake);
        outputReference?.Validate(intake.Criteria);
        if (!confirmExclusions && intake.Photos.Any(photo => !photo.Included))
            throw new InvalidDataException("Confirm the listed exclusions before importing the RTK photos.");
        var normalization = await intake.NormalizeCameraPositionsAsync(token).ConfigureAwait(false);
        if (validateProjectCoordinates && outputReference is not null)
            await outputReference.TransformCameraPositionsAsync(intake.Criteria, normalization, token).ConfigureAwait(false);
        else if (outputReference?.HorizontalEpsg is int epsg)
        {
            var locations = normalization.Positions.Values.Select(location => (location.LongitudeDegrees, location.LatitudeDegrees))
                .ToArray();
            await ProjectCoordinateTools.DefinePhotogrammetryOutputAsync(epsg, intake.Criteria.CoordinateCrs, locations, token)
                .ConfigureAwait(false);
        }
        var photos = intake.Photos.Select(photo =>
        {
            string relative = System.IO.Path.GetRelativePath(projectDirectory, photo.AbsolutePath);
            return photo with { RelativePath = System.IO.Path.IsPathRooted(relative) ? null : relative };
        }).ToArray();
        foreach (var photo in photos.Where(photo => photo.Included))
        {
            token.ThrowIfCancellationRequested();
            var audit = await RtkPhotoIntake.AuditAsync(photo, projectDirectory, token).ConfigureAwait(false);
            if (audit.Issue is not null)
                throw new InvalidDataException($"Review the source again before importing. {photo.ImageName} · {audit.Issue}");
        }
        return new(intake.Criteria, photos);
    }

    public Task<IReadOnlyList<RtkSourceAudit>> AuditRtkSourcesAsync(CancellationToken token = default) =>
        Task.Run<IReadOnlyList<RtkSourceAudit>>(async () =>
        {
            var intake = RtkIntake ?? throw new InvalidOperationException("Open an RTK intake project to verify its photo sources.");
            var results = new List<RtkSourceAudit>();
            foreach (var photo in intake.Photos.Where(photo => photo.Included))
            {
                token.ThrowIfCancellationRequested();
                results.Add(await RtkPhotoIntake.AuditAsync(photo, System.IO.Path.GetDirectoryName(Path)!, token)
                    .ConfigureAwait(false));
            }
            return results.AsReadOnly();
        }, token);

    public Task<IReadOnlyList<Pix4dCameraImage>> InspectSourceAsync(CancellationToken token = default) =>
        Task.Run(() => InspectSource(token), token);

    private static PhotogrammetryProject Create(PhotogrammetryProjectLayout layout, string cameraExportPath,
        ProjectCoordinateSettings? coordinates, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(layout);
        coordinates?.Validate();
        string source = System.IO.Path.GetFullPath(cameraExportPath);
        var evidence = Pix4dCalibration.InspectCameraExport(source, token);
        string relative = System.IO.Path.GetRelativePath(layout.OutputDirectory, source);
        var cameraSource = new PhotogrammetryCameraSource(
            System.IO.Path.IsPathRooted(relative) ? null : relative, source,
            evidence.Length, evidence.LastWriteUtc, evidence.Sha256);
        var manifest = new Manifest(RtkVersion, Guid.NewGuid(),
            System.IO.Path.GetFileNameWithoutExtension(layout.ProjectFilePath), DateTimeOffset.UtcNow,
            cameraSource, coordinates);
        return SaveNew(layout, manifest, token);
    }

    private static PhotogrammetryProject SaveNew(PhotogrammetryProjectLayout layout, Manifest manifest, CancellationToken token)
    {
        byte[] payload = Serialize(manifest);
        token.ThrowIfCancellationRequested();
        Commit(layout, payload, token);
        return new(layout.ProjectFilePath, manifest, payload);
    }

    private PhotogrammetryProject SaveRevision(Manifest next, CancellationToken token)
    {
        byte[] payload = Serialize(next);
        token.ThrowIfCancellationRequested();
        string directory = System.IO.Path.GetDirectoryName(Path)!;
        string workspace = System.IO.Path.Combine(directory, Name);
        string lockFile = System.IO.Path.Combine(workspace, "00_Project", "rtk-manifest.lock");
        // Keep the lock path stable so all Studio instances serialize their manifest replacements.
        using var projectLock = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        RequireSavedRevision("The saved RTK project changed. Reopen it before saving another revision.", token);
        if (next.OutputReference != OutputReference && File.Exists(PhotogrammetryGroundControl.SidecarForProject(directory, Name)))
            throw new InvalidOperationException("The project reference is locked by imported ground control.");

        string temporary = System.IO.Path.Combine(directory, $".pwylas-{Guid.NewGuid():N}.tmp");
        try
        {
            WritePayload(temporary, payload);
            token.ThrowIfCancellationRequested();
            File.Replace(temporary, Path, destinationBackupFileName: null);
        }
        finally
        {
            TryCleanup(() => File.Delete(temporary));
        }
        return new(Path, next, payload);
    }

    private void RequireSavedRevision(string message, CancellationToken token)
    {
        if (!SHA256.HashData(ReadPayload(Path, token)).AsSpan().SequenceEqual(manifestFingerprint))
            throw new IOException(message);
    }

    private static byte[] Serialize(Manifest manifest)
    {
        Validate(manifest);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        if (payload.Length > MaximumManifestBytes)
            throw new InvalidDataException("The photogrammetry project manifest exceeds 32 MiB.");
        return payload;
    }

    private static void WritePayload(string path, byte[] payload)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(payload);
        output.Flush(flushToDisk: true);
    }

    private static void Commit(PhotogrammetryProjectLayout layout, byte[] payload, CancellationToken token)
    {
        string staging = System.IO.Path.Combine(layout.OutputDirectory, $".pwylas-{Guid.NewGuid():N}");
        string stagedManaged = System.IO.Path.Combine(staging, "managed");
        string stagedManifest = System.IO.Path.Combine(staging, "project");
        string[] names = layout.ManagedSubdirectories.Select(directory => System.IO.Path.GetFileName(directory)).ToArray();
        bool moved = false;
        bool committed = false;
        Directory.CreateDirectory(staging);
        try
        {
            foreach (string name in names)
                Directory.CreateDirectory(System.IO.Path.Combine(stagedManaged, name));
            WritePayload(stagedManifest, payload);

            token.ThrowIfCancellationRequested();
            Directory.Move(stagedManaged, layout.ManagedDirectory);
            moved = true;
            File.Move(stagedManifest, layout.ProjectFilePath);
            committed = true;
        }
        finally
        {
            TryCleanup(() => File.Delete(stagedManifest));
            string managed = moved ? layout.ManagedDirectory : stagedManaged;
            if (!committed)
            {
                foreach (string name in names)
                    TryCleanup(() => Directory.Delete(System.IO.Path.Combine(managed, name)));
                TryCleanup(() => Directory.Delete(managed));
            }
            TryCleanup(() => Directory.Delete(staging));
        }
    }

    private static void TryCleanup(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Preserve the original failure. Only known, empty directories are eligible for cleanup.
        }
    }

    private static PhotogrammetryProject Open(string projectPath, CancellationToken token)
    {
        string path = System.IO.Path.GetFullPath(projectPath);
        if (!System.IO.Path.GetExtension(path).Equals(PhotogrammetryProjectLayout.ProjectExtension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Open a .pwylas photogrammetry project.");
        byte[] payload = ReadPayload(path, token);
        try
        {
            var manifest = JsonSerializer.Deserialize<Manifest>(payload, JsonOptions);
            Validate(manifest);
            return new(path, manifest!, payload);
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            throw new InvalidDataException("The photogrammetry project manifest is invalid.", error);
        }
    }

    private static byte[] ReadPayload(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaximumManifestBytes)
            throw new InvalidDataException("The photogrammetry project manifest exceeds 32 MiB.");
        byte[] payload = new byte[(int)stream.Length];
        stream.ReadExactly(payload);
        token.ThrowIfCancellationRequested();
        return payload;
    }

    private static void Validate(Manifest? manifest)
    {
        if (manifest is null || manifest.SchemaVersion is not (1 or RtkVersion or OutputReferenceVersion or ConfiguredRtkVersion) ||
            manifest.Id == Guid.Empty ||
            manifest.CreatedUtc == default || manifest.CreatedUtc.Offset != TimeSpan.Zero)
            throw new InvalidDataException("Unsupported photogrammetry project version or missing project identity.");
        PhotogrammetryProjectLayout.ValidateProjectName(manifest.Name);
        manifest.Coordinates?.Validate();
        if (manifest.SchemaVersion == ConfiguredRtkVersion)
        {
            if (manifest.OutputReference is null || manifest.CameraSource is not null ||
                manifest.Revision is not Guid revision || revision == Guid.Empty)
                throw new InvalidDataException("The configured RTK project is missing its project reference or revision.");
            ValidateConfiguredReference(manifest.OutputReference);
            if (manifest.Rtk is null)
            {
                if (manifest.Coordinates is not null)
                    throw new InvalidDataException("The RTK project declares photo coordinates without a photo roster.");
                return;
            }
        }
        else if (manifest.Revision is not null)
            throw new InvalidDataException("The project revision requires a configured RTK project.");
        if (manifest.Rtk is { } rtk)
        {
            if (manifest.SchemaVersion < RtkVersion || manifest.CameraSource is not null ||
                (manifest.SchemaVersion >= OutputReferenceVersion) != (manifest.OutputReference is not null))
                throw new InvalidDataException("The project has incompatible source modes.");
            RtkPhotoIntake.ValidateSaved(rtk.Criteria, rtk.Photos);
            manifest.OutputReference?.Validate(rtk.Criteria);
            if (manifest.Coordinates != rtk.Criteria.CoordinateSettings(manifest.Name))
                throw new InvalidDataException("The locked RTK coordinate settings do not match the source declaration.");
            return;
        }
        if (manifest.SchemaVersion == OutputReferenceVersion || manifest.OutputReference is not null)
            throw new InvalidDataException("The delivery reference requires a direct RTK photogrammetry project.");
        var source = manifest.CameraSource;
        if (source is null || string.IsNullOrWhiteSpace(source.AbsolutePath) ||
            !System.IO.Path.IsPathFullyQualified(source.AbsolutePath) || !CameraFile(source.AbsolutePath) ||
            source.ByteLength <= 0 || source.LastWriteUtc.Kind != DateTimeKind.Utc ||
            source.Sha256 is not { Length: 64 } || !source.Sha256.All(Uri.IsHexDigit) ||
            (source.RelativePath is string relative &&
                (System.IO.Path.IsPathRooted(relative) || !CameraFile(relative))))
            throw new InvalidDataException("The project camera source reference is invalid.");
    }

    private static bool CameraFile(string path) =>
        path.IndexOf('\0') < 0 && path.EndsWith(Pix4dCalibration.CameraExportSuffix, StringComparison.OrdinalIgnoreCase);

    private IReadOnlyList<Pix4dCameraImage> InspectSource(CancellationToken token)
    {
        var cameraSource = CameraSource ?? throw new InvalidOperationException("Open a calibration review project to inspect a camera export.");
        if (cameraSource.RelativePath is string relative)
        {
            string path = System.IO.Path.GetFullPath(relative, System.IO.Path.GetDirectoryName(Path)!);
            try
            {
                return VerifyCameraExport(path, cameraSource, token);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                // A relocated project may still be able to reach its original absolute source.
            }
        }
        return VerifyCameraExport(cameraSource.AbsolutePath, cameraSource, token);
    }

    private static IReadOnlyList<Pix4dCameraImage> VerifyCameraExport(string path, PhotogrammetryCameraSource source,
        CancellationToken token)
    {
        var evidence = Pix4dCalibration.InspectCameraExport(path, token);
        if (evidence.Length != source.ByteLength ||
            !evidence.Sha256.Equals(source.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The camera export differs from the source recorded when this project was created.");
        return evidence.Cameras;
    }

    private sealed record Manifest(int SchemaVersion, Guid Id, string Name, DateTimeOffset CreatedUtc,
        PhotogrammetryCameraSource? CameraSource, ProjectCoordinateSettings? Coordinates, RtkManifest? Rtk = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PhotogrammetryOutputReference? OutputReference = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Revision = null);

    private sealed record RtkManifest(RtkIntakeCriteria Criteria, IReadOnlyList<RtkIntakePhoto> Photos);
}
