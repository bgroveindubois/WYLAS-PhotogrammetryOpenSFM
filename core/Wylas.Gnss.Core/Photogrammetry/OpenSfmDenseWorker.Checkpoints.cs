using System.Security.Cryptography;
using System.Text.Json;

namespace Wylas.Gnss.Core.Photogrammetry;

public static partial class OpenSfmDenseWorker
{
    internal const string DepthProofPath = "engine-logs/depth-checkpoint.json";
    private const string DepthReviewPath = "engine-logs/dense-depth-validation.json";
    private const string DepthDirectory = "undistorted/depthmaps/";
    private const string CleanDepthSuffix = ".clean.npz";
    private const int MaximumCheckpointBytes = 24 * 1024 * 1024;
    private static readonly string[] RequiredDepthInputs =
    [
        "undistorted/reconstruction.json", "undistorted/tracks.csv", "undistorted/undistorted_shot_ids.json",
        "undistorted/clusters.json", "undistorted/clusters_points.json", "undistorted/cluster_bboxes.json",
        "undistorted/depth_ranges.json", "undistorted/neighbors_all.json", "undistorted/neighbors_best.json",
        DepthReviewPath
    ];

    internal sealed record DepthCheckpointLineage(Guid ProjectId, string ProjectSha256, string SparseRevision,
        string SparseReviewSha256, string? SparseSelectionSha256 = null);

    internal sealed record DepthCheckpointIdentity(DepthCheckpointLineage Lineage, string SparseEngineSha256,
        string RuntimeWheelSha256, string AdapterSha256, string SettingsSha256, string ConfigSha256);

    private sealed record DepthCheckpoint(int Version, DepthCheckpointIdentity Identity, Dictionary<string, string> Artifacts);

    internal static string DepthCheckpointSettingsSha256(OpenSfmDenseSettings settings)
    {
        // The staged config is fingerprinted separately and includes CPU worker count and the effective image size.
        var computation = new
        {
            // Cloud packaging is selected after the reusable cleaned depths have been produced.
            Settings = settings with { Resources = null, MergeCloudTiles = true },
            GpuDepthJobsPerDevice = settings.Resources?.GpuDepthJobsPerDevice
        };
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(computation, Json)));
    }

    internal static async Task<string?> TryRestorePreviousDepthCheckpointAsync(OpenSfmSurfaceRun? previous, string run,
        DepthCheckpointIdentity identity, IReadOnlySet<string> registered, IProgress<string>? progress, CancellationToken token)
    {
        if (previous?.Receipt is not { Stage: 2, State: OpenSfmSurfaceState.Failed or OpenSfmSurfaceState.Cancelled or
                OpenSfmSurfaceState.Interrupted } surface || surface.ProjectId != identity.Lineage.ProjectId ||
            surface.ProjectSha256 != identity.Lineage.ProjectSha256 || surface.UpstreamRevision != identity.Lineage.SparseRevision ||
            surface.UpstreamReviewSha256 != identity.Lineage.SparseReviewSha256 ||
            surface.UpstreamSelectionSha256 != identity.Lineage.SparseSelectionSha256 ||
            surface.UpstreamEngineSha256 != identity.SparseEngineSha256)
            return null;

        try
        {
            if ((File.GetAttributes(previous.DirectoryPath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The previous dense attempt must be a physical revision folder.");
            string source = Path.Combine(previous.DirectoryPath, "engine");
            using var marker = File.OpenRead(OpenSfmSurfaceSession.OwnedFile(previous.DirectoryPath, "engine/active-run.lock"));
            string receipt = OpenSfmSurfaceSession.OwnedFile(previous.DirectoryPath, "engine/" + ReceiptName);
            var worker = await ReadDepthCheckpointJsonAsync<RunReceipt>(receipt, token).ConfigureAwait(false);
            if (worker is not
                {
                    Schema: 1, State: "failed" or "cancelled" or "running" or "review", DepthCheckpointSha256: string hash,
                    Stages: not null
                } || worker.SparseEngineReceiptSha256 != identity.SparseEngineSha256 ||
                worker.RuntimeWheelSha256 != identity.RuntimeWheelSha256 || worker.AdapterSha256 != identity.AdapterSha256 ||
                !worker.Stages.Any(stage => stage.Stage == "dense_depth_validation" && stage.ExitCode == 0))
                return null;

            progress?.Report("Verifying the previous cleaned-depth checkpoint");
            if (!await TryRestoreDepthCheckpointAsync(source, run, hash, identity, registered, progress, token).ConfigureAwait(false))
                return null;
            string revision = Path.GetFileName(previous.DirectoryPath);
            progress?.Report($"Resuming Step 2 from verified cleaned depths in {revision}");
            return revision;
        }
        catch (Exception error) when (InvalidDepthCheckpoint(error))
        {
            progress?.Report("The previous cleaned-depth checkpoint is unavailable. Rebuilding depth maps.");
            return null;
        }
    }

    internal static async Task<string?> SaveDepthCheckpointAsync(string run, DepthCheckpointIdentity identity,
        IReadOnlySet<string> registered, IProgress<string>? progress, CancellationToken token)
    {
        try
        {
            if (await HashFileAsync(StageFile(run, "config.yaml"), token).ConfigureAwait(false) != identity.ConfigSha256)
                throw new InvalidDataException("The dense engine configuration changed before checkpointing.");
            string[] shots = ReadFullCleanDepthRoster(run, registered);
            var paths = Directory.EnumerateFiles(StageFile(run, "undistorted"), "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
                })
                .Select(path => Path.GetRelativePath(run, path).Replace('\\', '/'))
                .Where(path => !path.StartsWith(DepthDirectory, StringComparison.Ordinal) ||
                    path.EndsWith(CleanDepthSuffix, StringComparison.Ordinal))
                .Append(DepthReviewPath);
            var artifacts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string relative in paths.Order(StringComparer.Ordinal))
                artifacts.Add(relative, await HashFileAsync(StageFile(run, relative), token).ConfigureAwait(false));
            ValidateDepthCheckpointArtifacts(artifacts, shots);

            string file = StageFile(run, DepthProofPath);
            byte[] proof = JsonSerializer.SerializeToUtf8Bytes(new DepthCheckpoint(1, identity, artifacts), Json);
            if (proof.Length > MaximumCheckpointBytes)
                throw new InvalidDataException("The cleaned-depth checkpoint exceeds the supported manifest size.");
            string pending = file + ".tmp";
            await File.WriteAllBytesAsync(pending, proof, token).ConfigureAwait(false);
            File.Move(pending, file);
            return Convert.ToHexStringLower(SHA256.HashData(proof));
        }
        catch (Exception error) when (InvalidDepthCheckpoint(error))
        {
            progress?.Report("A full cleaned-depth checkpoint is unavailable. Continuing with fusion.");
            return null;
        }
    }

    internal static async Task<bool> TryRestoreDepthCheckpointAsync(string source, string run, string expectedHash,
        DepthCheckpointIdentity identity, IReadOnlySet<string> registered, IProgress<string>? progress, CancellationToken token)
    {
        string staging = Path.Combine(run, $".depth-checkpoint-{Guid.NewGuid():N}");
        try
        {
            await using var proof = await OpenVerifiedSourceAsync(source, DepthProofPath, expectedHash, token).ConfigureAwait(false);
            var checkpoint = await ReadDepthCheckpointJsonAsync<DepthCheckpoint>(proof, token).ConfigureAwait(false);
            if (checkpoint is not { Version: 1, Artifacts: not null } || checkpoint.Identity != identity)
                return false;

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (relative, hash) in checkpoint.Artifacts)
            {
                if ((relative != DepthReviewPath && !relative.StartsWith("undistorted/", StringComparison.Ordinal)) ||
                    (relative.StartsWith(DepthDirectory, StringComparison.Ordinal) && !relative.EndsWith(CleanDepthSuffix, StringComparison.Ordinal)) ||
                    hash is not { Length: 64 } || !hash.All(char.IsAsciiHexDigitLower) || !paths.Add(relative))
                    throw new InvalidDataException("The cleaned-depth checkpoint contains an unexpected artifact.");
                await CopyVerifiedAsync(source, staging, relative, hash, token).ConfigureAwait(false);
            }
            ValidateDepthCheckpointArtifacts(checkpoint.Artifacts, ReadFullCleanDepthRoster(staging, registered));
            token.ThrowIfCancellationRequested();
            Directory.Move(StageFile(staging, "undistorted"), StageFile(run, "undistorted"));
            return true;
        }
        catch (Exception error) when (InvalidDepthCheckpoint(error))
        {
            progress?.Report("The saved cleaned-depth checkpoint could not be verified. Rebuilding depth maps.");
            return false;
        }
        finally
        {
            if (IsWithin(staging, run) && Directory.Exists(staging) &&
                (File.GetAttributes(staging) & FileAttributes.ReparsePoint) == 0)
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    progress?.Report("The temporary checkpoint copy could not be removed.");
                }
            }
        }
    }

    private static string[] ReadFullCleanDepthRoster(string run, IReadOnlySet<string> registered)
    {
        VerifyUndistortedRoster(run, registered);
        var shots = ReadModelShotNames(StageFile(run, "undistorted/reconstruction.json"));
        using var file = File.OpenRead(StageFile(run, DepthReviewPath));
        using var validation = JsonDocument.Parse(file, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var evidence = validation.RootElement;
        var rows = evidence.GetProperty("validDepthViews");
        if (shots.Count < 2 || evidence.GetProperty("undistortedViews").GetInt32() != shots.Count ||
            rows.GetArrayLength() != shots.Count || !shots.SetEquals(rows.EnumerateArray().Select(row =>
            {
                long pixels = row.GetProperty("pixels").GetInt64();
                long valid = row.GetProperty("validPixels").GetInt64();
                if (valid <= 0 || valid > pixels)
                    throw new InvalidDataException("A cleaned depth view lacks validated positive depth.");
                return row.GetProperty("shot").GetString()!;
            })))
            throw new InvalidDataException("The cleaned-depth review does not account for every undistorted view.");
        return [.. shots];
    }

    private static void ValidateDepthCheckpointArtifacts(Dictionary<string, string> artifacts, string[] shots)
    {
        var maps = artifacts.Keys.Where(name => name.StartsWith(DepthDirectory, StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        if (RequiredDepthInputs.Any(path => !artifacts.ContainsKey(path)) ||
            !maps.SetEquals(shots.Select(shot => DepthDirectory + shot + CleanDepthSuffix)) ||
            shots.Any(shot => !artifacts.ContainsKey("undistorted/images/" + shot)))
            throw new InvalidDataException("The checkpoint is missing cleaned depth or reconstruction inputs.");
    }

    private static async Task<T> ReadDepthCheckpointJsonAsync<T>(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return await ReadDepthCheckpointJsonAsync<T>(stream, token).ConfigureAwait(false);
    }

    private static async Task<T> ReadDepthCheckpointJsonAsync<T>(Stream stream, CancellationToken token)
    {
        if (stream.Length is <= 0 or > MaximumCheckpointBytes)
            throw new InvalidDataException("The cleaned-depth checkpoint record has an invalid size.");
        return await JsonSerializer.DeserializeAsync<T>(stream, Json, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("The cleaned-depth checkpoint record is missing.");
    }

    private static bool InvalidDepthCheckpoint(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or InvalidOperationException or KeyNotFoundException or FormatException;
}
