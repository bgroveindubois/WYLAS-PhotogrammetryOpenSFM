using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed partial record OpenSfmStep1Session
{
    /// <summary>Reads adjustable optics from the verified native run as unapproved calibration candidates.</summary>
    public async Task<IReadOnlyList<OpenSfmCameraCalibrationCandidate>> ReadCameraCalibrationCandidatesAsync(
        PhotogrammetryProject project, CancellationToken token = default)
    {
        if (Receipt.CameraGroupsSha256 is null || Receipt.EngineReceiptSha256 is null ||
            Receipt.PublicFixture || Receipt.ProjectId != project.Id ||
            Receipt.State is not (OpenSfmStep1State.AwaitingCheckpoints or OpenSfmStep1State.CheckpointsPassed or
                OpenSfmStep1State.CheckpointsFailed or OpenSfmStep1State.IncompleteRegistration))
            throw new InvalidDataException("Run Step 1 for this project with adjustable camera optics before capturing a lens candidate.");
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
        if (Receipt.ProjectSha256 != await HashAsync(project.Path, token).ConfigureAwait(false) ||
            !string.Equals(Path.GetDirectoryName(DirectoryPath), SessionParent(project), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Open a current, managed Step 1 run to capture its camera calibration.");

        string engineDirectory = Path.Combine(DirectoryPath, "engine");
        using var engine = await ReadCameraEvidenceAsync(Path.Combine(engineDirectory, "initial-run.json"),
            Receipt.EngineReceiptSha256, token).ConfigureAwait(false);
        var run = engine.RootElement;
        if (run.GetProperty("state").GetString() != "review" || run.GetProperty("projectId").GetGuid() != project.Id ||
            run.GetProperty("cameraGroupsSha256").GetString() != Receipt.CameraGroupsSha256)
            throw new InvalidDataException("The engine did not publish a verified camera group receipt for this project.");
        using var groups = await ReadCameraEvidenceAsync(Path.Combine(engineDirectory, OpenSfmInitialWorker.CameraGroupsArtifactName),
            Receipt.CameraGroupsSha256, token).ConfigureAwait(false);
        var plan = groups.RootElement.Deserialize<OpenSfmInitialWorker.CameraGroupManifest>(Json);
        if (plan is not { SchemaVersion: 1 } || plan.FixedIntrinsics != run.GetProperty("fixedCameraIntrinsics").GetBoolean() ||
            Receipt.FixedCameraIntrinsics is { } recorded && recorded != plan.FixedIntrinsics)
            throw new InvalidDataException("The camera group receipt is not consistent with the native run.");
        if (plan.FixedIntrinsics)
            throw new InvalidOperationException("This Step 1 run held the camera optics fixed. Run with adjustable optics to capture a new estimate.");

        string reconstructionSha = run.GetProperty("artifacts").GetProperty("reconstruction.json").GetString()!;
        using var reconstruction = await ReadCameraEvidenceAsync(Path.Combine(engineDirectory, "reconstruction.json"),
            reconstructionSha, token).ConfigureAwait(false);
        if (reconstruction.RootElement.GetArrayLength() != 1)
            throw new InvalidDataException("Lens capture requires one connected reconstruction.");
        var model = reconstruction.RootElement[0];
        OpenSfmInitialWorker.VerifyGroupRoster(model, plan);
        var models = model.GetProperty("cameras");
        var shots = model.GetProperty("shots");
        var inputHashes = run.GetProperty("files").EnumerateArray().ToDictionary(
            file => file.GetProperty("name").GetString()!, file => file.GetProperty("sha256").GetString()!, StringComparer.Ordinal);
        string engineVersion = $"{run.GetProperty("sourceCommit").GetString()} / {run.GetProperty("wheelSha256").GetString()}";
        string epoch = Receipt.CoordinateEpoch?.ToString(CultureInfo.InvariantCulture) ?? "undeclared";
        string reference = $"{Path.GetFileName(DirectoryPath)} · {Receipt.CoordinateCrs} ellipsoid metres · epoch {epoch}";
        string position = Receipt.PositionSourceDescription ?? "Position source undeclared";
        string adjustment = Receipt.ExactCameraPositionTrial ? "final camera centres held" : "weighted camera positions";
        var candidates = new List<OpenSfmCameraCalibrationCandidate>();
        foreach (var camera in plan.Groups)
        {
            token.ThrowIfCancellationRequested();
            var group = camera.Group;
            int registered = group.ImageNames.Count(image => shots.TryGetProperty(image, out _));
            if (registered < 3 || group.Key is null || !models.TryGetProperty(group.Id, out var native))
                continue;
            var lens = ReadNativeLens(native);
            if (lens is null)
                continue;
            string rosterSha = CameraCalibrationFormat.Hash(group.ImageNames.Select(name => inputHashes[name])
                .Order(StringComparer.Ordinal).ToArray());
            var source = new FlightCameraCalibrationSource("OpenSfM", engineVersion, reconstructionSha, rosterSha,
                reference, $"Flight {group.Flight} · {group.Id} · adjustable optics · {position} · {adjustment} · " +
                $"{Receipt.FittingGcpCount} fitting GCPs");
            var metrics = new FlightCameraCalibrationMetrics(FlightCameraEvidenceKind.TrainingOnly,
                group.ImageNames.Count, registered, EvidenceSha256: reconstructionSha);
            candidates.Add(new(group, lens, source, metrics));
        }
        return candidates.AsReadOnly();
    }

    private static async Task<JsonDocument> ReadCameraEvidenceAsync(string file, string sha256, CancellationToken token)
    {
        await using var stream = File.OpenRead(file);
        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)) != sha256)
            throw new InvalidDataException($"The saved Step 1 evidence changed after processing. {Path.GetFileName(file)}");
        stream.Position = 0;
        return await JsonDocument.ParseAsync(stream, new() { AllowDuplicateProperties = false }, token).ConfigureAwait(false);
    }

    private static FlightCameraLens? ReadNativeLens(JsonElement model)
    {
        double Value(string name) => model.GetProperty(name).GetDouble();
        FlightCameraLens? lens = model.GetProperty("projection_type").GetString() switch
        {
            "perspective" => new(FlightCameraProjection.Perspective, Value("focal"), Value("focal"),
                K1: Value("k1"), K2: Value("k2")),
            "brown" => new(FlightCameraProjection.Brown, Value("focal_x"), Value("focal_y"), Value("c_x"), Value("c_y"),
                Value("k1"), Value("k2"), Value("k3"), Value("p1"), Value("p2")),
            _ => null
        };
        lens?.Validate();
        return lens;
    }
}
