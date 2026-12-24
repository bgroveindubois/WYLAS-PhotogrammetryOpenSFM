using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wylas.Gnss.Core.Photogrammetry;

/// <summary>Publishes accessible copies of the current verified surface products.</summary>
public static class PhotogrammetryDeliverables
{
    private const int BufferBytes = 1024 * 1024;
    internal const string TileManifestName = "tile-set.json";
    private const string CloudTiles = "engine/undistorted/depthmaps/las-tiles/";
    private const string DsmTiles = "engine/products/dsm-tiles/";
    private const string OrthoTiles = "engine/products/ortho-tiles/";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        WriteIndented = true
    };

    public static string DirectoryFor(PhotogrammetryProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return Path.Combine(Path.GetDirectoryName(project.Path)!, project.Name, "Deliverables");
    }

    public static bool IsTiled(OpenSfmSurfaceRun run) => run.Receipt.Artifacts?.Keys.Any(path =>
        path.StartsWith(CloudTiles, StringComparison.Ordinal) || path.StartsWith(DsmTiles, StringComparison.Ordinal) ||
        path.StartsWith(OrthoTiles, StringComparison.Ordinal)) == true;

    /// <summary>Returns the current publication file or tile folder when present.</summary>
    public static async Task<string?> PublishedPathAsync(PhotogrammetryProject project, int stage,
        CancellationToken token = default)
    {
        var current = await FindSurfaceAsync(project, stage, token).ConfigureAwait(false);
        if (current?.Receipt.State != OpenSfmSurfaceState.Review)
            return null;
        if (IsTiled(current))
            return await PublishedTilePathAsync(project, current, token).ConfigureAwait(false);
        if (await PublishedRevisionAsync(project, stage, token).ConfigureAwait(false) != Path.GetFileName(current.DirectoryPath))
            return null;
        return OpenSfmSurfaceSession.OwnedFile(DirectoryFor(project), ProductForStage(stage).FileName);
    }

    /// <summary>Reads the existing merged publication's source revision from its ownership journal.</summary>
    public static async Task<string?> PublishedRevisionAsync(PhotogrammetryProject project, int stage, CancellationToken token = default)
    {
        var (fileName, _) = ProductForStage(stage);
        string directory = DirectoryFor(project);
        string parent = Path.GetDirectoryName(project.Path)!;
        string target = OpenSfmSurfaceSession.OwnedFile(parent, $"{project.Name}/Deliverables/{fileName}");
        if (!File.Exists(target))
            return null;
        var state = await ReadStateAsync(StatePath(directory, fileName), project.Id, token).ConfigureAwait(false);
        return state.Pending is null ? state.Published?.Revision : null;
    }

    public static async Task<string> PublishAsync(PhotogrammetryProject project, int stage, OpenSfmSurfaceRun exactRun,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(exactRun);
        var (fileName, artifact) = ProductForStage(stage);
        string projectDirectory = Path.GetDirectoryName(project.Path)!;
        string directory = OpenSfmSurfaceSession.OwnedFile(projectDirectory, $"{project.Name}/Deliverables");
        string lockPath = OpenSfmSurfaceSession.OwnedFile(projectDirectory, $"{project.Name}/surface-processing.lock");
        token.ThrowIfCancellationRequested();
        await using var projectLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
        var current = await VerifyCurrentAsync(project, stage, exactRun, token).ConfigureAwait(false);
        var products = GetSurfaceProducts(current);
        Directory.CreateDirectory(directory);
        async Task VerifyCurrentRevision(CancellationToken ct)
        {
            await project.VerifySavedRevisionAsync(ct).ConfigureAwait(false);
            await RequireCurrentAsync(project, stage, current, ct).ConfigureAwait(false);
        }

        if (products.IsTiled)
        {
            var files = TileFiles(current, products);
            string destination = TileDestination(project, current);
            await PublishTileFolderAsync(destination, CreateTileManifest(project.Id, Path.GetFileName(current.DirectoryPath),
                files, current.Receipt.ReportSha256), files, token, VerifyCurrentRevision).ConfigureAwait(false);
            return destination;
        }

        string source = OpenSfmSurfaceSession.OwnedFile(current.DirectoryPath, artifact);
        var origin = new Origin(Path.GetFileName(current.DirectoryPath), current.Receipt.ReportSha256!,
            current.Receipt.Artifacts![artifact]);
        return await PublishCopyAsync(directory, fileName, source, project.Id, origin, VerifyCurrentRevision, token).ConfigureAwait(false);
    }

    internal static async Task<OpenSfmSurfaceRun> VerifyCurrentAsync(PhotogrammetryProject project, int stage,
        OpenSfmSurfaceRun exactRun, CancellationToken token)
    {
        var current = await RequireCurrentAsync(project, stage, exactRun, token).ConfigureAwait(false);
        string projectDirectory = Path.GetDirectoryName(project.Path)!;
        string reportRelative = Path.GetRelativePath(projectDirectory,
            Path.Combine(current.DirectoryPath, OpenSfmSurfaceSession.ReportName));
        string engineRelative = Path.GetRelativePath(projectDirectory,
            OpenSfmSurfaceSession.OwnedFile(current.DirectoryPath, current.Receipt.EngineReceiptRelativePath!));
        if (await OpenSfmSurfaceSession.HashAsync(OpenSfmSurfaceSession.OwnedFile(projectDirectory, reportRelative), token)
                .ConfigureAwait(false) != current.Receipt.ReportSha256 ||
            await OpenSfmSurfaceSession.HashAsync(OpenSfmSurfaceSession.OwnedFile(projectDirectory, engineRelative), token)
                .ConfigureAwait(false) != current.Receipt.Artifacts![current.Receipt.EngineReceiptRelativePath!])
            throw new InvalidDataException("The surface review changed after processing. Open the current verified review again.");

        return current;
    }

    private static (string FileName, string Artifact) ProductForStage(int stage) => stage switch
    {
        2 => ("Dense.las", "engine/undistorted/depthmaps/fused.las"),
        3 => ("Orthomosaic.tif", "engine/products/ortho.tif"),
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    private static async Task<OpenSfmSurfaceRun?> FindSurfaceAsync(PhotogrammetryProject project, int stage, CancellationToken token)
    {
        _ = ProductForStage(stage);
        var status = await OpenSfmSurfaceSession.StatusAsync(project, token).ConfigureAwait(false);
        return stage == 2 ? status.Step2 : status.Step3;
    }

    private static async Task<OpenSfmSurfaceRun> RequireCurrentAsync(PhotogrammetryProject project, int stage,
        OpenSfmSurfaceRun expected, CancellationToken token)
    {
        var current = await FindSurfaceAsync(project, stage, token).ConfigureAwait(false);
        if (current?.Receipt is not { State: OpenSfmSurfaceState.Review, ReportSha256: { } reportHash,
                EngineReceiptRelativePath: { } engineReceipt, Artifacts: { } artifacts } ||
            !string.Equals(Path.GetFullPath(current.DirectoryPath), Path.GetFullPath(expected.DirectoryPath), StringComparison.OrdinalIgnoreCase) ||
            current.Receipt.ProjectId != project.Id || expected.Receipt.ProjectId != project.Id || expected.Receipt.Stage != stage ||
            reportHash != expected.Receipt.ReportSha256 || engineReceipt != expected.Receipt.EngineReceiptRelativePath ||
            !artifacts.TryGetValue(engineReceipt, out string? engineSha) || expected.Receipt.Artifacts?.GetValueOrDefault(engineReceipt) != engineSha ||
            !GetSurfaceProducts(current).Files.SequenceEqual(GetSurfaceProducts(expected).Files))
            throw new InvalidDataException($"Open the current verified Step {stage} review before publishing its deliverable.");
        return current;
    }

    internal static SurfaceProducts GetSurfaceProducts(OpenSfmSurfaceRun run)
    {
        if (run.Receipt.Artifacts is not { } artifacts)
            throw new InvalidDataException("The surface receipt does not list verified products.");
        var files = new List<SurfaceProduct>();
        bool tiled = IsTiled(run);
        if (run.Receipt.Stage == 2)
        {
            const string las = "engine/undistorted/depthmaps/fused.las";
            const string laz = "engine/undistorted/depthmaps/fused.laz";
            if (tiled)
            {
                if (artifacts.ContainsKey(las) || artifacts.ContainsKey(laz) ||
                    artifacts.Keys.Any(path => path.StartsWith(DsmTiles, StringComparison.Ordinal) || path.StartsWith(OrthoTiles, StringComparison.Ordinal)))
                    throw new InvalidDataException("The dense receipt combines incompatible deliverable modes.");
                string[] names = TileNames(CloudTiles, @"\Afused_batch_[0-9]{4,}\.la[sz]\z");
                var lasNames = names.Where(name => Path.GetExtension(name) == ".las").ToHashSet(StringComparer.Ordinal);
                var lazNames = names.Where(name => Path.GetExtension(name) == ".laz").ToArray();
                if (lasNames.Count == 0 || lazNames.Length > 0 && (lazNames.Length != lasNames.Count ||
                    lazNames.Any(name => !lasNames.Contains(Path.ChangeExtension(name, ".las")))))
                    throw new InvalidDataException("The dense receipt does not contain a complete LAS tile set and matching optional LAZ tiles.");
                foreach (string name in names)
                    Add(CloudTiles + name, name, Path.GetExtension(name) == ".laz" ? "Compressed dense cloud" : "Dense cloud");
            }
            else
            {
                Add(las, "Dense.las", "Dense cloud");
                if (artifacts.ContainsKey(laz))
                    Add(laz, "Dense.laz", "Compressed dense cloud");
            }
        }
        else if (run.Receipt.Stage == 3)
        {
            const string dsm = "engine/products/dsm.tif";
            const string ortho = "engine/products/ortho.tif";
            if (tiled)
            {
                if (artifacts.ContainsKey(dsm) || artifacts.ContainsKey(ortho) ||
                    artifacts.Keys.Any(path => path.StartsWith(CloudTiles, StringComparison.Ordinal)))
                    throw new InvalidDataException("The raster receipt combines incompatible deliverable modes.");
                const string pattern = @"\Atile-[0-9]{4,}\.tif\z";
                string[] names = TileNames(DsmTiles, pattern);
                if (names.Length == 0 || !names.SequenceEqual(TileNames(OrthoTiles, pattern), StringComparer.Ordinal))
                    throw new InvalidDataException("The raster receipt does not contain matching DSM and orthomosaic tiles.");
                foreach (string name in names)
                {
                    Add(DsmTiles + name, "DSM-" + name, "DSM");
                    Add(OrthoTiles + name, "Orthomosaic-" + name, "Orthomosaic");
                }
            }
            else
            {
                Add(ortho, "Orthomosaic.tif", "Orthomosaic");
                Add(dsm, "DSM.tif", "DSM");
            }
        }
        else
            throw new ArgumentOutOfRangeException(nameof(run), "Only dense and raster surface products can be published.");
        return new(tiled, files.ToArray());

        string[] TileNames(string prefix, string pattern)
        {
            var names = artifacts.Keys.Where(path => path.StartsWith(prefix, StringComparison.Ordinal))
                .Select(path => path[prefix.Length..]).Order(StringComparer.Ordinal).ToArray();
            if (names.Any(name => !Regex.IsMatch(name, pattern, RegexOptions.CultureInvariant)))
                throw new InvalidDataException("A tile filename in the verified surface receipt is invalid.");
            return names;
        }

        void Add(string relativePath, string name, string kind)
        {
            if (!artifacts.TryGetValue(relativePath, out string? sha) || !IsSha256(sha))
                throw new InvalidDataException($"The verified surface receipt has no valid {kind} fingerprint.");
            files.Add(new(relativePath, name, kind, sha));
        }
    }

    private static string TileDestination(PhotogrammetryProject project, OpenSfmSurfaceRun run)
    {
        string folder = run.Receipt.Stage == 2 ? "Dense Tiles" : "Raster Tiles";
        return OpenSfmSurfaceSession.OwnedFile(Path.GetDirectoryName(project.Path)!,
            $"{project.Name}/Deliverables/{folder}/{Path.GetFileName(run.DirectoryPath)}");
    }

    private static async Task<string?> PublishedTilePathAsync(PhotogrammetryProject project, OpenSfmSurfaceRun run, CancellationToken token)
    {
        string destination = TileDestination(project, run);
        string marker = OpenSfmSurfaceSession.OwnedFile(destination, TileManifestName);
        if (!File.Exists(marker))
            return null;
        var files = TileFiles(run, GetSurfaceProducts(run));
        var manifest = CreateTileManifest(project.Id, Path.GetFileName(run.DirectoryPath), files, run.Receipt.ReportSha256);
        return await OpenSfmSurfaceSession.HashAsync(marker, token).ConfigureAwait(false) == TileManifestSha256(manifest) &&
            HasPublishedTileFiles(destination, manifest) ? destination : null;
    }

    private static bool HasPublishedTileFiles(string directory, TileManifest manifest)
    {
        var names = manifest.Files.Select(file => file.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.All(name => File.Exists(OpenSfmSurfaceSession.OwnedFile(directory, name))) &&
            Directory.EnumerateFiles(directory).Where(path => Path.GetExtension(path).ToLowerInvariant() is ".las" or ".laz" or ".tif")
                .All(path => names.Contains(Path.GetFileName(path)));
    }

    private static DeliveryTile[] TileFiles(OpenSfmSurfaceRun run, SurfaceProducts products) => products.Files.Select(file =>
        new DeliveryTile(file.Name, OpenSfmSurfaceSession.OwnedFile(run.DirectoryPath, file.RelativePath), file.Sha256)).ToArray();

    internal static TileManifest CreateTileManifest(Guid projectId, string revision, IReadOnlyList<DeliveryTile> files,
        string? reviewSha256 = null)
    {
        var manifest = new TileManifest(1, projectId, revision, reviewSha256, files.OrderBy(file => file.Name, StringComparer.Ordinal)
            .Select(file => new TileEntry(file.Name, file.Sha256)).ToArray());
        ValidateTileManifest(manifest);
        return manifest;
    }

    private static void ValidateTileManifest(TileManifest manifest)
    {
        if (manifest.SchemaVersion != 1 || manifest.ProjectId == Guid.Empty || string.IsNullOrWhiteSpace(manifest.Revision) ||
            manifest.ReviewSha256 is not null && !IsSha256(manifest.ReviewSha256) || manifest.Files is not { Length: > 0 } ||
            manifest.Files.Any(file => file is null || !IsTileName(file.Name) || !IsSha256(file.Sha256)) ||
            manifest.Files.Select(file => file.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.Files.Length)
            throw new InvalidDataException("The deliverable tile inventory is invalid.");

        static bool IsTileName(string? name) => name is not null &&
            Regex.IsMatch(name, @"\A(?:fused_batch_[0-9]{4,}\.la[sz]|(?:Orthomosaic-|DSM-)?tile-[0-9]{4,}\.tif)\z", RegexOptions.CultureInvariant);
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    internal static string TileManifestSha256(TileManifest manifest) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(manifest, Json)));

    internal static async Task<TileManifest> ReadTileManifestAsync(string directory, string expectedSha256, CancellationToken token)
    {
        string marker = OpenSfmSurfaceSession.OwnedFile(directory, TileManifestName);
        await using var input = OpenRead(marker, FileShare.Read);
        if (input.Length is 0 or > 32 * 1024 * 1024 ||
            Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token).ConfigureAwait(false)) != expectedSha256)
            throw new InvalidDataException("The published tile inventory changed after verification.");
        input.Position = 0;
        var manifest = await JsonSerializer.DeserializeAsync<TileManifest>(input, Json, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("The published tile inventory is missing.");
        ValidateTileManifest(manifest);
        return manifest;
    }

    internal static async Task PublishTileFolderAsync(string destination, TileManifest manifest, IReadOnlyList<DeliveryTile> files,
        CancellationToken token, Func<CancellationToken, Task>? verifyCurrent = null, bool mustBeNew = false,
        bool verifySourceOnRetry = true)
    {
        token.ThrowIfCancellationRequested();
        if (!files.OrderBy(file => file.Name, StringComparer.Ordinal).Select(file => new TileEntry(file.Name, file.Sha256))
            .SequenceEqual(manifest.Files))
            throw new InvalidDataException("The delivery tile sources do not match their inventory.");
        if (Path.Exists(destination))
        {
            if (mustBeNew || !Directory.Exists(destination) ||
                !File.Exists(OpenSfmSurfaceSession.OwnedFile(destination, TileManifestName)))
                throw new IOException("Choose a new tile folder. Studio keeps existing delivery copies intact.");
            await ReadTileManifestAsync(destination, TileManifestSha256(manifest), token).ConfigureAwait(false);
            if (!HasPublishedTileFiles(destination, manifest))
                throw new InvalidDataException("The published tile folder contains missing or unverified products.");
            foreach (var file in files)
            {
                string published = OpenSfmSurfaceSession.OwnedFile(destination, file.Name);
                if (await OpenSfmSurfaceSession.HashAsync(published, token).ConfigureAwait(false) != file.Sha256 ||
                    verifySourceOnRetry && await OpenSfmSurfaceSession.HashAsync(file.Source, token).ConfigureAwait(false) != file.Sha256)
                    throw new InvalidDataException($"The published or source tile {file.Name} changed after verification.");
            }
            if (verifyCurrent is not null)
                await verifyCurrent(token).ConfigureAwait(false);
            return;
        }

        string parent = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(parent);
        string staging = OpenSfmSurfaceSession.OwnedFile(parent, $".wylas-tiles-{Guid.NewGuid():N}.tmp");
        Directory.CreateDirectory(staging);
        var staged = new List<string>();
        try
        {
            foreach (var file in files)
            {
                string target = OpenSfmSurfaceSession.OwnedFile(staging, file.Name);
                staged.Add(target);
                await using var input = OpenRead(file.Source, FileShare.Read);
                if (input.Length == 0)
                    throw new InvalidDataException($"The verified source tile {file.Name} is empty.");
                if (AvailableBytes(parent) is long available && available < input.Length)
                    throw new IOException($"Deliverables needs more space to publish {file.Name}.");
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    BufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (await CopyAndHashAsync(input, output, token).ConfigureAwait(false) != file.Sha256)
                    throw new InvalidDataException($"The source tile {file.Name} changed after verification.");
                output.Flush(flushToDisk: true);
            }
            string marker = OpenSfmSurfaceSession.OwnedFile(staging, TileManifestName);
            staged.Add(marker);
            using (var output = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, manifest, Json);
                output.Flush(flushToDisk: true);
            }
            if (verifyCurrent is not null)
                await verifyCurrent(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                foreach (string file in staged)
                    TryDelete(file);
                try { Directory.Delete(staging); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal sealed record SurfaceProduct(string RelativePath, string Name, string Kind, string Sha256);
    internal sealed record SurfaceProducts(bool IsTiled, SurfaceProduct[] Files);
    internal sealed record DeliveryTile(string Name, string Source, string Sha256);
    internal sealed record TileEntry(string Name, string Sha256);
    internal sealed record TileManifest(int SchemaVersion, Guid ProjectId, string Revision, string? ReviewSha256, TileEntry[] Files);

    internal static async Task<string> PublishCopyAsync(string directory, string fileName, string source, Guid projectId,
        Origin origin, Func<CancellationToken, Task> verifyCurrent, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string target = OpenSfmSurfaceSession.OwnedFile(directory, fileName);
        string statePath = StatePath(directory, fileName);
        State state = await ReadStateAsync(statePath, projectId, token).ConfigureAwait(false);
        await using var previous = File.Exists(target)
            ? OpenRead(target, FileShare.Read | FileShare.Delete) : null;
        Origin? owned = null;
        if (previous is not null)
        {
            // Hold the read lease until publication to deny concurrent content edits to this copy.
            string found = Convert.ToHexStringLower(await SHA256.HashDataAsync(previous, token).ConfigureAwait(false));
            owned = state.Pending?.Sha256 == found ? state.Pending : state.Published?.Sha256 == found ? state.Published : null;
            if (owned is null)
                throw new IOException($"Move or rename {fileName} in Deliverables before publishing. Studio could not verify it as its own copy.");
        }

        await using var input = OpenRead(source, FileShare.Read);
        if (input.Length == 0)
            throw new InvalidDataException("The verified surface product is empty.");
        if (owned?.Sha256 == origin.Sha256)
        {
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token).ConfigureAwait(false)) != origin.Sha256)
                throw new InvalidDataException("The surface product changed after processing.");
            await verifyCurrent(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (state.Published != origin || state.Pending is not null)
                WriteState(statePath, new(1, projectId, origin, null));
            return target;
        }

        if (AvailableBytes(directory) is long available && available < input.Length)
            throw new IOException($"Deliverables needs at least {input.Length:N0} bytes of free space to publish {fileName}.");
        string temp = Path.Combine(directory, $".wylas-delivery-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                BufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                string copied = await CopyAndHashAsync(input, output, token).ConfigureAwait(false);
                if (copied != origin.Sha256)
                    throw new InvalidDataException("The surface product changed after processing.");
                output.Flush(flushToDisk: true);
            }

            await verifyCurrent(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // The small journal recognizes either known byte identity if interrupted during promotion.
            WriteState(statePath, new(1, projectId, owned, origin));
            if (previous is null)
                File.Move(temp, target);
            else
                File.Replace(temp, target, destinationBackupFileName: null);
            WriteState(statePath, new(1, projectId, origin, null));
            return target;
        }
        finally { TryDelete(temp); }
    }

    private static string StatePath(string directory, string fileName) =>
        OpenSfmSurfaceSession.OwnedFile(directory, $".wylas-{fileName}.json");

    private static FileStream OpenRead(string path, FileShare sharing) => new(path, FileMode.Open, FileAccess.Read,
        sharing, BufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<string> CopyAndHashAsync(Stream source, Stream target, CancellationToken token)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            int bytes;
            while ((bytes = await source.ReadAsync(buffer.AsMemory(0, BufferBytes), token).ConfigureAwait(false)) != 0)
            {
                digest.AppendData(buffer, 0, bytes);
                await target.WriteAsync(buffer.AsMemory(0, bytes), token).ConfigureAwait(false);
            }
            return Convert.ToHexStringLower(digest.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static async Task<State> ReadStateAsync(string path, Guid projectId, CancellationToken token)
    {
        if (!File.Exists(path))
            return new(1, projectId, null, null);
        try
        {
            await using var input = OpenRead(path, FileShare.Read);
            if (input.Length is 0 or > 16 * 1024)
                throw new InvalidDataException("The Deliverables ownership record has an invalid size.");
            var state = await JsonSerializer.DeserializeAsync<State>(input, Json, token).ConfigureAwait(false);
            if (state is not { SchemaVersion: 1 } || state.ProjectId != projectId ||
                !Valid(state.Published) || !Valid(state.Pending) || state.Published is null && state.Pending is null)
                throw new InvalidDataException("The Deliverables ownership record does not belong to this project or is invalid.");
            return state;
        }
        catch (JsonException error) { throw new InvalidDataException("The Deliverables ownership record is invalid.", error); }

        static bool Valid(Origin? entry) => entry is null ||
            !string.IsNullOrWhiteSpace(entry.Revision) && Digest(entry.ReviewSha256) && Digest(entry.Sha256);

        static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    }

    private static void WriteState(string path, State value)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, value, Json);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { TryDelete(temp); }
    }

    private static long? AvailableBytes(string directory)
    {
        try { return new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace; }
        catch (Exception error) when (error is ArgumentException or UnauthorizedAccessException or IOException) { return null; }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal sealed record Origin(string Revision, string ReviewSha256, string Sha256);
    private sealed record State(int SchemaVersion, Guid ProjectId, Origin? Published, Origin? Pending);
}
