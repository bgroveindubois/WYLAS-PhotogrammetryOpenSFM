using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed record PhotogrammetryDeliveryVersion(string Stamp, Guid ProjectId, string ProjectFile, string SourceRevision,
    string Kind, string Frame, string RelativePath, string Sha256, DateTimeOffset StoredUtc)
{
    public int TileCount { get; init; }
    public bool IsTileSet => TileCount > 0;
}

public sealed record PhotogrammetryDeliveryExport(string Stamp, string Sha256, string Destination, DateTimeOffset ExportedUtc);

public static class PhotogrammetryProjectDeliveryHistory
{
    public const string IndexName = "000_PhotogrammetryProjectInfo.html";
    private const string Marker = "<!-- WYLAS Studio project index v1 -->";
    private const string RegistrationMarker = "<!-- WYLAS Studio registration index v1 -->";
    private const string StateFolder = ".wylas-delivery-history";
    private const int MaximumIndexHistoryBytes = 32 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string FolderFor(PhotogrammetryProject project) => Path.GetDirectoryName(project.Path)!;

    public static async Task<IReadOnlyList<PhotogrammetryDeliveryVersion>> VersionsAsync(PhotogrammetryProject project,
        CancellationToken token = default) => (await LoadAsync(FolderFor(project), token).ConfigureAwait(false)).Versions;

    internal static async Task<IReadOnlyList<SavedDelivery>> ReadProjectDeliveriesAsync(PhotogrammetryProject project, CancellationToken token)
    {
        string parent = FolderFor(project);
        string projectFile = Path.GetFileName(project.Path);
        var history = await LoadAsync(parent, token, MaximumIndexHistoryBytes).ConfigureAwait(false);
        // Receipts have no project identity of their own. A version stamp is unique within this ledger.
        if (history.Versions.Select(item => item.Stamp).Distinct(StringComparer.Ordinal).Count() != history.Versions.Length)
            throw new InvalidDataException("Project delivery history contains duplicate revision stamps.");
        var receipts = history.Exports.Where(item => item.Sha256 is { Length: 64 } && item.Sha256.All(Uri.IsHexDigit))
            .ToLookup(item => (item.Stamp, item.Sha256));
        var deliveries = new List<SavedDelivery>();
        foreach (var version in history.Versions.Reverse().Where(item => item.ProjectId == project.Id &&
            string.Equals(item.ProjectFile, projectFile, StringComparison.OrdinalIgnoreCase)))
        {
            token.ThrowIfCancellationRequested();
            deliveries.Add(new(version, ExistingCanonicalFile(parent, project.Name, version), receipts[(version.Stamp, version.Sha256)]));
        }
        return deliveries;
    }

    internal sealed record SavedDelivery(PhotogrammetryDeliveryVersion Version, string? CanonicalFile,
        IEnumerable<PhotogrammetryDeliveryExport> Exports);

    // Keep legacy ledger rows for traceability. Export requires both the currently reviewed run and its applied transform.
    public static async Task<IReadOnlyList<PhotogrammetryDeliveryVersion>> ExportableVersionsAsync(PhotogrammetryProject project,
        CancellationToken token = default)
    {
        var versions = await VersionsAsync(project, token).ConfigureAwait(false);
        if (!versions.Any(item => item.ProjectId == project.Id && item.Frame is ("Registered Grid" or "Local Site")))
            return [];
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
        var status = await OpenSfmSurfaceSession.StatusAsync(project, token).ConfigureAwait(false);
        var fit = await PhotogrammetryRegisteredDeliverables.CurrentShiftAsync(project, status.Step1, token).ConfigureAwait(false);
        if (fit is null)
            return [];
        return versions.Where(row => IsCurrentDelivery(project, row, fit, status)).ToArray();
    }

    internal static bool IsCurrentDelivery(PhotogrammetryProject project, PhotogrammetryDeliveryVersion row,
        PhotogrammetryGcpSiteAppliedRegistration fit, OpenSfmSurfaceStatus status)
    {
        if (row.ProjectId != project.Id || !Path.GetFileName(project.Path).Equals(row.ProjectFile, StringComparison.OrdinalIgnoreCase) ||
            row.Frame != (fit.IsLocalSite ? "Local Site" : "Registered Grid") || !fit.MatchesStep1(status.Step1))
            return false;
        var products = row.Kind switch
        {
            "Dense cloud" or "Compressed dense cloud" or "Dense cloud tiles" or "Compressed dense cloud tiles" => status.Step2,
            "Orthomosaic" or "DSM" or "Orthomosaic tiles" or "DSM tiles" => status.Step3,
            _ => null
        };
        string? revision = row.Kind == "Calibrated camera centres" && status.Step1?.Receipt.GridCameraCsvSha256 is not null
            ? "Cameras" : products?.Receipt.State == OpenSfmSurfaceState.Review ? Path.GetFileName(products.DirectoryPath) : null;
        return revision is not null && row.SourceRevision == PhotogrammetryRegisteredDeliverables.Lineage(revision, fit);
    }

    // Retain the former API to fail closed for older callers. The unshifted grid is reconstruction input only.
    public static Task PublishGridAsync(PhotogrammetryProject project, OpenSfmSurfaceRun run, CancellationToken token) =>
        Task.FromException(new InvalidOperationException(PhotogrammetryRegisteredDeliverables.PendingShift));

    internal static async Task<PhotogrammetryDeliveryVersion> StoreAsync(PhotogrammetryProject project, string source,
        string sha, string kind, string frame, string revision, CancellationToken token)
    {
        string parent = FolderFor(project);
        await using var indexLock = Lock(parent);
        await RecordProjectAsync(project, token).ConfigureAwait(false);
        var history = await LoadAsync(parent, token).ConfigureAwait(false);
        string extension = Path.GetExtension(source).ToLowerInvariant();
        string bucket = VersionBucket(project.Name, extension, frame);
        string projectFile = Path.GetFileName(project.Path);
        var same = history.Versions.FirstOrDefault(item => item.ProjectId == project.Id && item.Frame == frame && item.Kind == kind &&
            item.SourceRevision == revision && item.Sha256 == sha);
        if (same is not null)
        {
            await VerifyFileAsync(parent, same, token).ConfigureAwait(false);
            return same;
        }
        var existing = history.Versions.FirstOrDefault(item => item.RelativePath.StartsWith(bucket + '/', StringComparison.OrdinalIgnoreCase) &&
            item.Frame == frame && item.Kind == kind && item.Sha256 == sha && Path.GetExtension(item.RelativePath) == extension);
        DateTimeOffset now = DateTimeOffset.Now;
        string day = now.ToString("yyMMdd", CultureInfo.InvariantCulture);
        int sequence = history.Versions.Where(item => item.Stamp.StartsWith(day, StringComparison.Ordinal))
            .Select(item => int.Parse(item.Stamp[6..], CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max();
        string relative, stamp, destination;
        do
        {
            if (++sequence > 999)
                throw new IOException("The project has reached 999 stored revisions today.");
            stamp = day + sequence.ToString("000", CultureInfo.InvariantCulture);
            relative = existing?.RelativePath ?? $"{bucket}/{stamp}{extension}";
            destination = OpenSfmSurfaceSession.OwnedFile(parent, relative);
        } while (existing is null && File.Exists(destination));

        if (existing is null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await CopyVerifiedAsync(source, destination, sha, token).ConfigureAwait(false);
        }
        else
            await VerifyFileAsync(parent, existing, token).ConfigureAwait(false);
        var version = new PhotogrammetryDeliveryVersion(stamp, project.Id, projectFile, revision, kind, frame, relative, sha, now.ToUniversalTime());
        await SaveAsync(parent, history with { Versions = [.. history.Versions, version] }, CancellationToken.None).ConfigureAwait(false);
        return version;
    }

    internal static async Task<PhotogrammetryDeliveryVersion> StoreTileSetAsync(PhotogrammetryProject project,
        IReadOnlyList<PhotogrammetryDeliverables.DeliveryTile> tiles, string kind, string frame, string revision, CancellationToken token)
    {
        var manifest = PhotogrammetryDeliverables.CreateTileManifest(project.Id, revision, tiles);
        string sha = PhotogrammetryDeliverables.TileManifestSha256(manifest);
        string extension = Path.GetExtension(tiles[0].Name);
        if (tiles.Any(tile => Path.GetExtension(tile.Name) != extension))
            throw new InvalidDataException("Store each delivery tile format as a separate version.");
        string parent = FolderFor(project);
        await using var indexLock = Lock(parent);
        await RecordProjectAsync(project, token).ConfigureAwait(false);
        var history = await LoadAsync(parent, token).ConfigureAwait(false);
        string bucket = VersionBucket(project.Name, extension, frame);
        var same = history.Versions.FirstOrDefault(item => item.IsTileSet && item.ProjectId == project.Id && item.Frame == frame &&
            item.Kind == kind && item.SourceRevision == revision && item.Sha256 == sha);
        if (same is not null)
        {
            string directory = OpenSfmSurfaceSession.OwnedFile(parent, same.RelativePath);
            if (!Directory.Exists(directory))
                throw new InvalidDataException($"The stored tile folder for {same.Stamp} is missing.");
            await PhotogrammetryDeliverables.PublishTileFolderAsync(directory, manifest, tiles, token, verifySourceOnRetry: false)
                .ConfigureAwait(false);
            return same;
        }

        DateTimeOffset now = DateTimeOffset.Now;
        string day = now.ToString("yyMMdd", CultureInfo.InvariantCulture);
        int sequence = history.Versions.Where(item => item.Stamp.StartsWith(day, StringComparison.Ordinal))
            .Select(item => int.Parse(item.Stamp[6..], CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max();
        string stamp, relative, destination;
        do
        {
            if (++sequence > 999)
                throw new IOException("The project has reached 999 stored revisions today.");
            stamp = day + sequence.ToString("000", CultureInfo.InvariantCulture);
            relative = $"{bucket}/{stamp}";
            destination = OpenSfmSurfaceSession.OwnedFile(parent, relative);
            string marker = OpenSfmSurfaceSession.OwnedFile(destination, PhotogrammetryDeliverables.TileManifestName);
            // A retry can recover a verified folder promoted immediately before the history write.
            if (File.Exists(marker) && await OpenSfmSurfaceSession.HashAsync(marker, token).ConfigureAwait(false) == sha)
                break;
        } while (Path.Exists(destination));

        await PhotogrammetryDeliverables.PublishTileFolderAsync(destination, manifest, tiles, token).ConfigureAwait(false);
        var version = new PhotogrammetryDeliveryVersion(stamp, project.Id, Path.GetFileName(project.Path), revision,
            kind, frame, relative, sha, now.ToUniversalTime()) { TileCount = tiles.Count };
        await SaveAsync(parent, history with { Versions = [.. history.Versions, version] }, CancellationToken.None).ConfigureAwait(false);
        return version;
    }

    public static async Task ExportCopyAsync(PhotogrammetryProject project, PhotogrammetryDeliveryVersion selected,
        string destination, CancellationToken token = default)
    {
        string parent = FolderFor(project);
        string absolute = Path.GetFullPath(destination);
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
        string workspace = OpenSfmSurfaceSession.OwnedFile(parent, project.Name);
        string controlDirectory = OpenSfmSurfaceSession.OwnedFile(workspace, "00_Project");
        Directory.CreateDirectory(controlDirectory);
        // Stabilize the surface lineage and fitted marks for the entire copy, including large tile sets.
        await using var surfaceLock = new FileStream(Path.Combine(workspace, "surface-processing.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await using var projectLock = new FileStream(Path.Combine(controlDirectory, "rtk-manifest.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!(await ExportableVersionsAsync(project, token).ConfigureAwait(false)).Contains(selected))
            throw new InvalidDataException("Only a current shifted delivery from this project may be exported. Review the GCP registration.");
        await using var indexLock = Lock(parent);
        var history = await LoadAsync(parent, token).ConfigureAwait(false);
        if (!history.Versions.Contains(selected))
            throw new InvalidDataException("Choose a stored deliverable version.");
        string canonical = OpenSfmSurfaceSession.OwnedFile(parent, selected.RelativePath);
        if (selected.IsTileSet)
        {
            var manifest = await PhotogrammetryDeliverables.ReadTileManifestAsync(canonical, selected.Sha256, token).ConfigureAwait(false);
            if (manifest.ProjectId != selected.ProjectId || manifest.Revision != selected.SourceRevision || manifest.Files.Length != selected.TileCount)
                throw new InvalidDataException("The stored tile inventory does not match its history row.");
            var tiles = manifest.Files.Select(file => new PhotogrammetryDeliverables.DeliveryTile(file.Name,
                OpenSfmSurfaceSession.OwnedFile(canonical, file.Name), file.Sha256)).ToArray();
            await PhotogrammetryDeliverables.PublishTileFolderAsync(absolute, manifest, tiles, token, mustBeNew: true).ConfigureAwait(false);
        }
        else
        {
            if (!Path.GetExtension(selected.RelativePath).Equals(Path.GetExtension(absolute), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Keep the selected version's original file extension.");
            await CopyVerifiedAsync(canonical, absolute, selected.Sha256, token).ConfigureAwait(false);
        }
        var log = new PhotogrammetryDeliveryExport(selected.Stamp, selected.Sha256, absolute, DateTimeOffset.UtcNow);
        await SaveAsync(parent, history with { Exports = [.. history.Exports, log] }, CancellationToken.None).ConfigureAwait(false);
    }

    public static async Task<string> IndexAsync(PhotogrammetryProject project, CancellationToken token = default)
    {
        string parent = FolderFor(project);
        await using var indexLock = Lock(parent);
        await RecordProjectAsync(project, token).ConfigureAwait(false);
        return await RenderAsync(parent, await LoadAsync(parent, token).ConfigureAwait(false), token).ConfigureAwait(false);
    }

    public static async Task RecordTerrainVisionAsync(PhotogrammetryProject project, string savedProject,
        string frame, string sourceRevision, CancellationToken token = default)
    {
        string parent = FolderFor(project);
        string destination = Path.GetFullPath(savedProject);
        if (!File.Exists(destination) || !Path.GetExtension(destination).Equals(".wylas", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The Terrain Vision handoff must be a saved .wylas project.");
        await using var indexLock = Lock(parent);
        await RecordProjectAsync(project, token).ConfigureAwait(false);
        var row = new HandoffRecord(Path.GetFileName(project.Path), destination, frame, sourceRevision, DateTimeOffset.UtcNow);
        await AtomicTextAsync(OpenSfmSurfaceSession.OwnedFile(parent, $"{StateFolder}/handoff-{Guid.NewGuid():N}.json"),
            JsonSerializer.Serialize(row, Json), token).ConfigureAwait(false);
        await RenderAsync(parent, await LoadAsync(parent, token).ConfigureAwait(false), token).ConfigureAwait(false);
    }

    /// <summary>Starts a named processing version from the same approved originals and reference.</summary>
    public static async Task<PhotogrammetryProject> CreateProjectVersionAsync(PhotogrammetryProject project,
        CancellationToken token = default)
    {
        var intake = project.RtkIntake ?? throw new InvalidOperationException("Open an RTK imagery project first.");
        string parent = FolderFor(project);
        await using var indexLock = Lock(parent);
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
        var audited = await project.AuditRtkSourcesAsync(token).ConfigureAwait(false);
        if (audited.Any(photo => photo.Issue is not null || photo.VerifiedPath is null))
            throw new InvalidDataException("Reopen and verify the original image sources before starting a project version.");
        var sources = audited.ToDictionary(item => item.Photo.ImageName, item => item.VerifiedPath!, StringComparer.Ordinal);
        var versionIntake = new RtkPhotoIntake(intake.Criteria, intake.Photos.Select(photo => photo.Included
            ? photo with { AbsolutePath = sources[photo.ImageName] } : photo));
        string day = DateTimeOffset.Now.ToString("yyMMdd", CultureInfo.InvariantCulture);
        var history = await LoadAsync(parent, token).ConfigureAwait(false);
        var stamp = 1;
        var baseName = project.Name;
        int suffix = baseName.LastIndexOf('-');
        if (suffix > 0 && baseName.Length - suffix == 10 && baseName.AsSpan(suffix + 1).ToArray().All(char.IsAsciiDigit))
            baseName = baseName[..suffix];
        string name;
        do
        {
            if (stamp > 999)
                throw new IOException("The project family has reached 999 new versions today.");
            name = baseName + "-" + day + (stamp++).ToString("000", CultureInfo.InvariantCulture);
        } while (File.Exists(Path.Combine(parent, name + ".pwylas")) || Directory.Exists(Path.Combine(parent, name)));

        var layout = PhotogrammetryProjectLayout.Resolve(parent, name, parent);
        var copy = await PhotogrammetryProject.CreateRtkAsync(layout, versionIntake, confirmExclusions: true, token,
            project.OutputReference).ConfigureAwait(false);
        await RecordProjectAsync(project, CancellationToken.None).ConfigureAwait(false);
        await RecordProjectAsync(copy, CancellationToken.None, Path.GetFileName(project.Path)).ConfigureAwait(false);
        await RenderAsync(parent, history, CancellationToken.None).ConfigureAwait(false);
        return copy;
    }

    // Registration details are written by the GCP registration publisher and linked into the common project index.
    internal static async Task MergeRegistrationIndexAsync(PhotogrammetryProject project, string html, CancellationToken token)
    {
        string parent = FolderFor(project);
        await using var indexLock = Lock(parent);
        await RecordProjectAsync(project, token).ConfigureAwait(false);
        string path = OpenSfmSurfaceSession.OwnedFile(parent, $"{StateFolder}/registrations.html");
        await AtomicTextAsync(path, html, token).ConfigureAwait(false);
        await RenderAsync(parent, await LoadAsync(parent, token).ConfigureAwait(false), token).ConfigureAwait(false);
    }

    private static FileStream Lock(string parent)
    {
        string directory = OpenSfmSurfaceSession.OwnedFile(parent, StateFolder);
        Directory.CreateDirectory(directory);
        return new(OpenSfmSurfaceSession.OwnedFile(directory, "history.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static async Task<History> LoadAsync(string parent, CancellationToken token, int? maximumBytes = null)
    {
        string path = OpenSfmSurfaceSession.OwnedFile(parent, $"{StateFolder}/history.json");
        if (!File.Exists(path))
            return new([], []);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (maximumBytes is int maximum && stream.Length > maximum)
            throw new InvalidDataException("Project delivery history exceeds the index size limit.");
        var state = await JsonSerializer.DeserializeAsync<History>(stream, Json, token).ConfigureAwait(false);
        if (state is not { Versions: not null, Exports: not null } || state.Versions.Any(item => item is null || !IsStamp(item.Stamp) || item.TileCount < 0) ||
            state.Exports.Any(item => item is null || string.IsNullOrWhiteSpace(item.Destination)))
            throw new InvalidDataException("Project delivery history contains invalid version or export rows.");
        return state;
    }

    private static bool IsStamp(string? value) => value is { Length: 9 } && value.All(char.IsAsciiDigit);

    private static string VersionBucket(string projectName, string extension, string frame) => (extension, frame) switch
    {
        (".las" or ".laz", "Grid" or "Registered Grid") => "000_ProjectLAS",
        (".las" or ".laz", "Local Site") => "001_ProjectLAS_LocalSite",
        (".tif", "Grid" or "Registered Grid") => "000_ProjectOrtho",
        (".tif", "Local Site") => "001_ProjectOrtho_LocalSite",
        (".csv", _) => $"{projectName}/04_Exports/Versioned cameras",
        _ => throw new InvalidDataException("The project history cannot store this delivery format and frame.")
    };

    private static string? ExistingCanonicalFile(string parent, string projectName, PhotogrammetryDeliveryVersion version)
    {
        if (string.IsNullOrWhiteSpace(version.RelativePath))
            return null;
        try
        {
            string name = Path.GetFileName(version.RelativePath);
            if (version.IsTileSet)
            {
                string folder = version.RelativePath.Split('/')[0];
                if (name != version.Stamp || version.RelativePath != $"{folder}/{name}" || folder is not
                    ("000_ProjectLAS" or "000_ProjectOrtho" or "001_ProjectLAS_LocalSite" or "001_ProjectOrtho_LocalSite"))
                    return null;
                string marker = OpenSfmSurfaceSession.OwnedFile(parent, $"{version.RelativePath}/{PhotogrammetryDeliverables.TileManifestName}");
                return File.Exists(marker) ? marker : null;
            }
            string bucket = VersionBucket(projectName, Path.GetExtension(name).ToLowerInvariant(), version.Frame);
            if (!IsStamp(Path.GetFileNameWithoutExtension(name)) || version.RelativePath != $"{bucket}/{name}")
                return null;
            string path = OpenSfmSurfaceSession.OwnedFile(parent, version.RelativePath);
            return File.Exists(path) ? path : null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static async Task SaveAsync(string parent, History history, CancellationToken token)
    {
        await AtomicTextAsync(OpenSfmSurfaceSession.OwnedFile(parent, $"{StateFolder}/history.json"), JsonSerializer.Serialize(history, Json), token)
            .ConfigureAwait(false);
        await RenderAsync(parent, history, token).ConfigureAwait(false);
    }

    private static async Task RecordProjectAsync(PhotogrammetryProject project, CancellationToken token, string? previousVersion = null)
    {
        var criteria = project.RtkIntake?.Criteria;
        var output = project.OutputReference;
        string path = OpenSfmSurfaceSession.OwnedFile(FolderFor(project), $"{StateFolder}/project-{project.Id:N}.json");
        if (previousVersion is null && File.Exists(path))
            previousVersion = JsonSerializer.Deserialize<ProjectRecord>(await File.ReadAllTextAsync(path, token).ConfigureAwait(false), Json)?.PreviousVersion;
        var row = new ProjectRecord(Path.GetFileName(project.Path), project.Name, project.CreatedUtc,
            criteria?.CoordinateDescription, criteria?.CoordinateEpoch, criteria?.PositionSourceDescription,
            criteria?.MaximumHorizontalSigmaMetres, criteria?.MaximumVerticalSigmaMetres,
            output?.HorizontalEpsg, output?.HeightUnit.ToString(), output?.Geoid.ToString(), project.RtkIntake?.Photos.Count(photo => photo.Included), previousVersion);
        await AtomicTextAsync(path, JsonSerializer.Serialize(row, Json), token).ConfigureAwait(false);
    }

    private static async Task<string> RenderAsync(string parent, History history, CancellationToken token)
    {
        string path = OpenSfmSurfaceSession.OwnedFile(parent, IndexName);
        if (File.Exists(path))
        {
            using var original = File.OpenText(path);
            if (await original.ReadLineAsync(token).ConfigureAwait(false) is not (Marker or RegistrationMarker))
                throw new IOException($"{IndexName} already exists and Studio did not generate it. The project history remains saved.");
        }
        var html = new StringBuilder(Marker + "\n<!doctype html><html lang='en'><meta charset='utf-8'><title>Photogrammetry Project Info</title>" +
            "<meta http-equiv='Content-Security-Policy' content=\"default-src 'none'; style-src 'unsafe-inline'\">" +
            "<style>body{max-width:84rem;margin:2rem auto;padding:0 1rem;color:#181818;font:16px system-ui,sans-serif}table{border-collapse:collapse}th,td{border:1px solid #aaa;padding:.4rem;text-align:left}</style>" +
            "<h1>Photogrammetry Project Info</h1><h2>Projects</h2><ul>");
        foreach (string file in Directory.EnumerateFiles(parent).Select(Path.GetFileName).OfType<string>().Where(name =>
            (Path.GetExtension(name).Equals(".pwylas", StringComparison.OrdinalIgnoreCase) ||
             Path.GetExtension(name).Equals(".gwylas", StringComparison.OrdinalIgnoreCase) ||
             Path.GetExtension(name).Equals(".wylas", StringComparison.OrdinalIgnoreCase))).Order(StringComparer.OrdinalIgnoreCase))
            html.Append($"<li><a href='{Link(file)}'>{Escape(file)}</a></li>");
        html.Append("</ul><h2>Stored deliverable versions</h2><table><tr><th>Revision</th><th>Stored UTC</th><th>Project</th><th>Frame</th><th>Product</th><th>Processing revision</th><th>Stored file</th></tr>");
        foreach (var entry in history.Versions.Reverse())
        {
            if (entry.Frame == "Grid")
            {
                html.Append($"<tr><td>{entry.Stamp}</td><td>{entry.StoredUtc:u}</td><td>{Escape(entry.ProjectFile)}</td>" +
                    $"<td>Grid · archived</td><td>{Escape(entry.Kind)}</td><td>{Escape(entry.SourceRevision)}</td><td>Unshifted · export disabled</td></tr>");
                continue;
            }
            html.Append($"<tr><td>{entry.Stamp}</td><td>{entry.StoredUtc:u}</td><td>{Escape(entry.ProjectFile)}</td><td>{Escape(entry.Frame)}</td>" +
                $"<td>{Escape(entry.Kind)}</td><td>{Escape(entry.SourceRevision)}</td><td><a href='{Link(entry.RelativePath)}{(entry.IsTileSet ? "/" : "")}' title='{Escape(entry.Sha256)}'>{Escape(entry.RelativePath)}</a>" +
                (entry.IsTileSet ? $" · {entry.TileCount} tiles · <a href='{Link(entry.RelativePath)}/{PhotogrammetryDeliverables.TileManifestName}'>Tile inventory</a>" : "") + "</td></tr>");
        }
        html.Append("</table><h2>Exported copies</h2><table><tr><th>Revision</th><th>Exported UTC</th><th>Filename</th><th>Destination</th></tr>");
        foreach (var export in history.Exports.Reverse())
            html.Append($"<tr><td>{Escape(export.Stamp)}</td><td>{export.ExportedUtc:u}</td><td>{Escape(Path.GetFileName(export.Destination))}</td><td>{Escape(export.Destination)}</td></tr>");
        html.Append("</table>");
        html.Append("<h2>Project setup and photo intake</h2>");
        string stateDirectory = OpenSfmSurfaceSession.OwnedFile(parent, StateFolder);
        foreach (string handoff in Directory.EnumerateFiles(stateDirectory, "handoff-*.json").Order(StringComparer.OrdinalIgnoreCase))
        {
            var row = JsonSerializer.Deserialize<HandoffRecord>(await File.ReadAllTextAsync(handoff, token).ConfigureAwait(false), Json);
            if (row is null || !Path.IsPathFullyQualified(row.Destination))
                continue;
            html.Append($"<p>Terrain Vision <a href='{Escape(new Uri(row.Destination).AbsoluteUri)}'>{Escape(Path.GetFileName(row.Destination))}</a>" +
                $" · {Escape(row.ProjectFile)} · {Escape(row.Frame)} · {Escape(row.SourceRevision)} · {row.CreatedUtc:u}</p>");
        }
        foreach (string definition in Directory.EnumerateFiles(stateDirectory, "project-*.json").Order(StringComparer.OrdinalIgnoreCase))
        {
            var row = JsonSerializer.Deserialize<ProjectRecord>(await File.ReadAllTextAsync(definition, token).ConfigureAwait(false), Json);
            if (row is null)
                continue;
            html.Append($"<h3><a href='{Link(row.ProjectFile)}'>{Escape(row.ProjectName)}</a></h3><p>Created {row.CreatedUtc:u}<br>" +
                $"Grid EPSG {row.Epsg} · elevation {Escape(row.HeightUnit ?? "Unspecified")} · {Escape(row.Geoid ?? "Unspecified")}<br>" +
                $"Photo reference {Escape(row.PhotoReference ?? "Not set")} · epoch {row.PhotoEpoch} · {Escape(row.PositionSource ?? "Not set")}<br>" +
                $"Admitted photos {row.Photos} · reported limits H {row.HorizontalLimitMetres} m · Up {row.VerticalLimitMetres} m</p>");
            if (row.PreviousVersion is { } previous)
                html.Append($"<p>Previous version <a href='{Link(previous)}'>{Escape(previous)}</a></p>");
        }
        string registration = OpenSfmSurfaceSession.OwnedFile(parent, $"{StateFolder}/registrations.html");
        if (File.Exists(registration))
        {
            string fragment = await File.ReadAllTextAsync(registration, token).ConfigureAwait(false);
            int first = fragment.IndexOf("<h2>GCP site registrations</h2>", StringComparison.Ordinal);
            int end = fragment.LastIndexOf("</html>", StringComparison.Ordinal);
            if (fragment.StartsWith(RegistrationMarker, StringComparison.Ordinal) && first >= 0 && end > first)
                html.Append(fragment.AsSpan(first, end - first));
        }
        html.Append("</html>");
        await AtomicTextAsync(path, html.ToString(), token).ConfigureAwait(false);
        return path;
    }

    private static async Task VerifyFileAsync(string parent, PhotogrammetryDeliveryVersion version, CancellationToken token)
    {
        if (await OpenSfmSurfaceSession.HashAsync(OpenSfmSurfaceSession.OwnedFile(parent, version.RelativePath), token)
            .ConfigureAwait(false) != version.Sha256)
            throw new InvalidDataException($"The stored version {version.Stamp} was modified after publication.");
    }

    private static async Task CopyVerifiedAsync(string source, string destination, string sha, CancellationToken token)
    {
        if (File.Exists(destination))
            throw new IOException("Choose a new filename. Studio keeps existing delivery copies intact.");
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".wylas-copy-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await input.CopyToAsync(output, token).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            if (await OpenSfmSurfaceSession.HashAsync(temporary, token).ConfigureAwait(false) != sha)
                throw new InvalidDataException("Delivery bytes did not match their verified fingerprint.");
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
        }
        finally { File.Delete(temporary); }
    }

    private static async Task AtomicTextAsync(string path, string text, CancellationToken token)
    {
        string temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temp, text, token).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static string Escape(string text) => WebUtility.HtmlEncode(text);
    private static string Link(string path) => string.Join('/', path.Split('/', '\\').Select(Uri.EscapeDataString));
    private sealed record ProjectRecord(string ProjectFile, string ProjectName, DateTimeOffset CreatedUtc, string? PhotoReference,
        decimal? PhotoEpoch, string? PositionSource, double? HorizontalLimitMetres, double? VerticalLimitMetres, int? Epsg,
        string? HeightUnit, string? Geoid, int? Photos, string? PreviousVersion);
    private sealed record HandoffRecord(string ProjectFile, string Destination, string Frame, string SourceRevision, DateTimeOffset CreatedUtc);
    private sealed record History(PhotogrammetryDeliveryVersion[] Versions, PhotogrammetryDeliveryExport[] Exports);
}
