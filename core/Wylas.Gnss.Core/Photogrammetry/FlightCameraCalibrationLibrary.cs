using System.Text.Json;

namespace Wylas.Gnss.Core.Photogrammetry;

/// <summary>An offline library of immutable optics, reviewed approvals and explicit pin history.</summary>
public sealed class FlightCameraCalibrationLibrary
{
    private const string RevisionFormat = "wylas-flight-camera-calibration";
    private const string ApprovalFormat = "wylas-flight-camera-calibration-approval";
    private const string PinFormat = "wylas-flight-camera-calibration-pin";
    private const string RevisionExtension = ".camera-calibration.json";
    private const string ApprovalExtension = ".camera-approval.json";
    private const string PinExtension = ".camera-pin.json";
    private const int SchemaVersion = 1;
    private const int MaximumDocumentBytes = 256 * 1024;

    public FlightCameraCalibrationLibrary(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        DirectoryPath = Path.GetFullPath(directory);
    }

    public string DirectoryPath { get; }

    public FlightCameraCalibrationRevision CaptureCandidate(FlightCameraCalibrationKey key, FlightCameraLens lens,
        FlightCameraCalibrationSource source, FlightCameraCalibrationMetrics metrics, string createdBy, DateTimeOffset createdUtc)
    {
        var payload = new RevisionPayload(key, lens, source, metrics, createdBy, createdUtc).Normalize();
        return SaveRevision(CreateSeal(RevisionFormat, payload));
    }

    /// <summary>Reads the selected revision, including candidates, after verifying its digest.</summary>
    public FlightCameraCalibrationRevision Read(string revisionId)
    {
        string id = CameraCalibrationFormat.Digest(revisionId, nameof(revisionId));
        var seal = ReadSeal<RevisionPayload>(RevisionPath(id), RevisionFormat);
        if (seal.Sha256 != id)
            throw new InvalidDataException("The camera revision file does not match the requested revision digest.");
        return AsRevision(seal);
    }

    public IReadOnlyList<FlightCameraCalibrationEntry> List(FlightCameraCalibrationKey? key = null)
    {
        key = key?.Normalize();
        string directory = StorageDirectory("revisions");
        if (!Directory.Exists(directory))
            return [];

        var results = new List<FlightCameraCalibrationEntry>();
        foreach (string path in Directory.EnumerateFiles(directory, "*" + RevisionExtension))
        {
            string file = Path.GetFileName(path);
            var revision = Read(file[..^RevisionExtension.Length]);
            if (key is null || revision.Key == key)
                results.Add(new(revision, ReadApproval(revision)));
        }
        return results.OrderByDescending(entry => entry.Revision.CreatedUtc)
            .ThenBy(entry => entry.Revision.RevisionId, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Records an operator review against independent validation. Existing approval receipts remain immutable.</summary>
    public FlightCameraCalibrationApproval Approve(string revisionId, string reviewer, string reason, DateTimeOffset reviewedUtc,
        FlightCameraCalibrationMetrics? independentEvidence = null)
    {
        var revision = Read(revisionId);
        var metrics = (independentEvidence ?? revision.Metrics).Normalize();
        metrics.RequireIndependentValidation(revision.Source.PhotoRosterSha256);
        var approval = new FlightCameraCalibrationApproval(revision.RevisionId,
            CameraCalibrationFormat.Text(reviewer, nameof(reviewer)), CameraCalibrationFormat.Text(reason, nameof(reason)),
            CameraCalibrationFormat.Utc(reviewedUtc, nameof(reviewedUtc)), metrics);
        using var lease = WriteLease();
        var existing = ReadApproval(revision);
        if (existing == approval)
            return existing;
        if (existing is not null)
            throw new InvalidOperationException("This revision already has an immutable approval receipt.");

        StorageDirectory("approvals", create: true);
        WriteNew(ApprovalPath(revision.RevisionId), CreateSeal(ApprovalFormat, approval));
        return approval;
    }

    public FlightCameraCalibrationApproval? ReadApproval(string revisionId) => ReadApproval(Read(revisionId));

    /// <summary>Resolves only an explicitly selected, locally approved revision for this exact camera and mode.</summary>
    public FlightCameraCalibrationRevision ResolveApproved(FlightCameraCalibrationKey key, string revisionId)
    {
        var revision = Read(revisionId);
        if (revision.Key != key.Normalize())
            throw new InvalidDataException("The camera serial, model, image mode, or factory calibration does not match the selected revision.");
        var approval = ReadApproval(revision) ??
            throw new InvalidOperationException("The selected camera calibration is a candidate. Review and approve it before use.");
        return revision with { VerifiedApproval = approval };
    }

    /// <summary>Records an optional library preference. Projects resolve their own explicitly selected revision IDs.</summary>
    public FlightCameraCalibrationPin Pin(FlightCameraCalibrationKey key, string revisionId, string reviewer,
        string reason, DateTimeOffset pinnedUtc)
    {
        var revision = ResolveApproved(key, revisionId);
        string operatorName = CameraCalibrationFormat.Text(reviewer, nameof(reviewer));
        string justification = CameraCalibrationFormat.Text(reason, nameof(reason));
        DateTimeOffset timestamp = CameraCalibrationFormat.Utc(pinnedUtc, nameof(pinnedUtc));
        using var lease = WriteLease();
        var previous = ReadPins(revision.Key).LastOrDefault();
        var pin = new FlightCameraCalibrationPin(revision.Key, revision.RevisionId, operatorName, justification, timestamp,
            checked((previous?.Value.Sequence ?? 0) + 1), previous?.Sha256);
        WriteNew(Path.Combine(PinDirectory(revision.Key, create: true), PinName(pin.Sequence)), CreateSeal(PinFormat, pin));
        return pin;
    }

    public FlightCameraCalibrationPin? ReadPin(FlightCameraCalibrationKey key) => ReadPins(key.Normalize()).LastOrDefault()?.Value;

    public IReadOnlyList<FlightCameraCalibrationPin> PinHistory(FlightCameraCalibrationKey key) =>
        ReadPins(key.Normalize()).Select(seal => seal.Value).ToArray();

    /// <summary>Exports immutable optics and provenance. Local approval and preference remain in this library.</summary>
    public void Export(string revisionId, string file)
    {
        var revision = Read(revisionId);
        WriteNew(Path.GetFullPath(file), CreateSeal(RevisionFormat, Payload(revision)));
    }

    /// <summary>Verifies the transfer before admission as a candidate, preserving any existing local review.</summary>
    public FlightCameraCalibrationRevision Import(string file) => SaveRevision(ReadSeal<RevisionPayload>(Path.GetFullPath(file), RevisionFormat));

    internal static bool HasOriginalContent(FlightCameraCalibrationRevision revision) =>
        CameraCalibrationFormat.Hash(Payload(revision)) == revision.RevisionId;

    private static RevisionPayload Payload(FlightCameraCalibrationRevision revision) =>
        new(revision.Key, revision.Lens, revision.Source, revision.Metrics, revision.CreatedBy, revision.CreatedUtc);

    private FlightCameraCalibrationRevision SaveRevision(Sealed<RevisionPayload> seal)
    {
        var revision = AsRevision(seal);
        using var lease = WriteLease();
        StorageDirectory("revisions", create: true);
        string path = RevisionPath(revision.RevisionId);
        if (File.Exists(path))
            return Read(revision.RevisionId);
        WriteNew(path, seal);
        return revision;
    }

    private FlightCameraCalibrationApproval? ReadApproval(FlightCameraCalibrationRevision revision)
    {
        string file = ApprovalPath(revision.RevisionId);
        if (!File.Exists(file))
            return null;

        var approval = ReadSeal<FlightCameraCalibrationApproval>(file, ApprovalFormat).Value;
        if (approval.RevisionId != revision.RevisionId ||
            approval.Reviewer != CameraCalibrationFormat.Text(approval.Reviewer, nameof(approval.Reviewer)) ||
            approval.Reason != CameraCalibrationFormat.Text(approval.Reason, nameof(approval.Reason)) ||
            approval.ReviewedUtc.Offset != TimeSpan.Zero || approval.ReviewedUtc == default ||
            approval.IndependentEvidence.Normalize() != approval.IndependentEvidence)
            throw new InvalidDataException("The camera calibration approval does not match its revision or format.");
        approval.IndependentEvidence.RequireIndependentValidation(revision.Source.PhotoRosterSha256);
        return approval;
    }

    private IReadOnlyList<Sealed<FlightCameraCalibrationPin>> ReadPins(FlightCameraCalibrationKey key)
    {
        string directory = PinDirectory(key);
        if (!Directory.Exists(directory))
            return [];

        var history = new List<Sealed<FlightCameraCalibrationPin>>();
        foreach (string path in Directory.EnumerateFiles(directory, "*" + PinExtension).Order(StringComparer.Ordinal))
        {
            var seal = ReadSeal<FlightCameraCalibrationPin>(path, PinFormat);
            var pin = seal.Value;
            if (pin.Key != key || pin.Sequence != history.Count + 1 || Path.GetFileName(path) != PinName(pin.Sequence) ||
                pin.PreviousPinSha256 != (history.Count == 0 ? null : history[^1].Sha256) ||
                pin.Reviewer != CameraCalibrationFormat.Text(pin.Reviewer, nameof(pin.Reviewer)) ||
                pin.Reason != CameraCalibrationFormat.Text(pin.Reason, nameof(pin.Reason)) ||
                pin.PinnedUtc.Offset != TimeSpan.Zero || pin.PinnedUtc == default)
                throw new InvalidDataException("The camera calibration pin history is incomplete or was changed.");
            ResolveApproved(key, pin.RevisionId);
            history.Add(seal);
        }
        return history;
    }

    private FileStream WriteLease()
    {
        Directory.CreateDirectory(DirectoryPath);
        string file = Path.Combine(DirectoryPath, "camera-library.lock");
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                CheckOrdinaryPath(file);
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException e) when ((e.HResult & 0xFFFF) is 11 or 32 or 33)
            {
                if (timeout.ElapsedMilliseconds >= 500)
                    throw new IOException("The camera library is being updated by another process. Retry the operation.", e);
                Thread.Sleep(15);
            }
        }
    }

    private string StorageDirectory(string name, bool create = false) => CheckedDirectory(Path.Combine(DirectoryPath, name), create);

    private string RevisionPath(string id) => Path.Combine(StorageDirectory("revisions"), id + RevisionExtension);

    private string ApprovalPath(string id) => Path.Combine(StorageDirectory("approvals"), id + ApprovalExtension);

    private string PinDirectory(FlightCameraCalibrationKey key, bool create = false) =>
        CheckedDirectory(Path.Combine(StorageDirectory("pins", create), CameraCalibrationFormat.Hash(key)), create);

    private static string PinName(int sequence) => sequence.ToString("D10", System.Globalization.CultureInfo.InvariantCulture) + PinExtension;

    private static string CheckedDirectory(string path, bool create)
    {
        CheckOrdinaryPath(path);
        if (create)
            Directory.CreateDirectory(path);
        return path;
    }

    private static void CheckOrdinaryPath(string path)
    {
        // The library directory is the operator's chosen location. Keep its owned files and subdirectories there.
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("A camera library file or storage subdirectory is a redirected path.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static FlightCameraCalibrationRevision AsRevision(Sealed<RevisionPayload> seal)
    {
        var payload = seal.Value;
        if (payload.Normalize() != payload || payload.CreatedUtc.Offset != TimeSpan.Zero)
            throw new InvalidDataException("The camera revision is not in its canonical document format.");
        return new(seal.Sha256, payload.Key, payload.Lens, payload.Source, payload.Metrics, payload.CreatedBy, payload.CreatedUtc);
    }

    private static Sealed<T> CreateSeal<T>(string format, T value) =>
        new(format, SchemaVersion, CameraCalibrationFormat.Hash(value), value);

    private static Sealed<T> ReadSeal<T>(string path, string format) where T : class
    {
        CheckOrdinaryPath(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length is <= 0 or > MaximumDocumentBytes)
            throw new InvalidDataException("The camera calibration document is empty or too large.");
        byte[] bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        Sealed<T>? seal;
        try { seal = JsonSerializer.Deserialize<Sealed<T>>(bytes, CameraCalibrationFormat.Json); }
        catch (JsonException exception) { throw new InvalidDataException("The camera calibration document is not valid JSON for this format.", exception); }
        if (seal?.Value is null || seal.Format != format || seal.Version != SchemaVersion ||
            CameraCalibrationFormat.Hash(seal.Value) != seal.Sha256)
            throw new InvalidDataException("The camera calibration document format, version, or digest did not verify.");
        return seal;
    }

    private static void WriteNew<T>(string path, Sealed<T> data)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, ".camera-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, data, CameraCalibrationFormat.Json);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    private sealed record Sealed<T>(string Format, int Version, string Sha256, T Value);

    private sealed record RevisionPayload(FlightCameraCalibrationKey Key, FlightCameraLens Lens, FlightCameraCalibrationSource Source,
        FlightCameraCalibrationMetrics Metrics, string CreatedBy, DateTimeOffset CreatedUtc)
    {
        internal RevisionPayload Normalize()
        {
            Lens.Validate();
            return this with
            {
                Key = Key.Normalize(), Source = Source.Normalize(), Metrics = Metrics.Normalize(),
                CreatedBy = CameraCalibrationFormat.Text(CreatedBy, nameof(CreatedBy)),
                CreatedUtc = CameraCalibrationFormat.Utc(CreatedUtc, nameof(CreatedUtc))
            };
        }
    }
}
