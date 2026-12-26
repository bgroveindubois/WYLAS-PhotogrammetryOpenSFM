using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wylas.Gnss.Core.Photogrammetry;

/// <summary>Publishes site-registered copies from verified delivery-frame products without repeating reconstruction.</summary>
public static class PhotogrammetryRegisteredDeliverables
{
    private const string IndexName = "000_PhotogrammetryProjectInfo.html";
    private const string IndexMarker = "<!-- WYLAS Studio registration index v1 -->";
    private const string ReceiptName = "registered-deliverables.json";
    private const string FitName = "site-registration.json";
    private const string Worker = "Wylas.Gnss.Core.Photogrammetry.OpenSfmRegisteredProducts.py";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public static string DirectoryFor(PhotogrammetryProject project, PhotogrammetryGcpSiteAppliedRegistration registration) =>
        OpenSfmSurfaceSession.OwnedFile(Path.GetDirectoryName(project.Path)!,
            $"{project.Name}/Deliverables/{(registration.IsLocalSite ? "Local Site" : "Registered Grid")}/{registration.Id:N}");

    public const string PendingShift = "Deliverables pending · Apply a single-point shift or site registration to the current Step 1 calibration. Unshifted surfaces stay in the processing workspace.";
    public const string StaleShift = "Deliverables on hold · The calibration, fitted marks or QC flags changed. Review and apply the shift again.";

    public static bool HasCurrentShift(PhotogrammetryGroundControl? control, OpenSfmStep1Session? calibration)
    {
        if (control?.SiteRegistration is not { } registration || !registration.MatchesStep1(calibration))
            return false;
        // A saved fit remains valuable evidence after edits, but cannot authorize a fresh export with changed inputs.
        var marks = control.Marks.ToLookup(mark => mark.PointId);
        var checks = control.QcFlaggedPoints.ToHashSet();
        return registration.Fit.IncludedCount > 0 && registration.Fit.Residuals.Where(row => row.Included).All(row =>
            !checks.Contains(row.Point.PointId) &&
            row.Point.Evidence.SequenceEqual(marks[row.Point.PointId].OrderBy(mark => mark.ImageName, StringComparer.Ordinal)));
    }

    internal static async Task<PhotogrammetryGcpSiteAppliedRegistration?> CurrentShiftAsync(PhotogrammetryProject project,
        OpenSfmStep1Session? calibration, CancellationToken token)
    {
        if (calibration is null || project.OutputReference?.HorizontalEpsg is null)
            return null;
        var control = await PhotogrammetryGroundControl.OpenAsync(project, token).ConfigureAwait(false);
        return HasCurrentShift(control, calibration) ? control.SiteRegistration : null;
    }

    internal static string Lineage(string revision, PhotogrammetryGcpSiteAppliedRegistration registration) =>
        $"{revision} / {registration.Id:N}";

    public static async Task<string?> PublishAsync(PhotogrammetryProject project, OpenSfmInitialRuntime? runtime,
        CancellationToken token = default)
    {
        if (project.OutputReference?.HorizontalEpsg is not int epsg)
            return null;
        var control = await PhotogrammetryGroundControl.OpenAsync(project, token).ConfigureAwait(false);
        if (control.SiteRegistration is not { } registration)
            return null;

        string parent = Path.GetDirectoryName(project.Path)!;
        string workspace = OpenSfmSurfaceSession.OwnedFile(parent, project.Name);
        string lockPath = OpenSfmSurfaceSession.OwnedFile(workspace, "surface-processing.lock");
        await using var workLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
        var surfaces = await OpenSfmSurfaceSession.StatusAsync(project, token).ConfigureAwait(false);
        if (surfaces.Step1 is not { } step1 || !HasCurrentShift(control, step1))
            return null;

        control.RequireCurrent(token);
        string directory = DirectoryFor(project, registration);
        var available = new List<(string Directory, Product[] Products, bool IsTiled)>();
        if (step1.Receipt.GridCameraCsvSha256 is string cameraHash)
        {
            available.Add(("Cameras", [new("Camera centres.csv", "cameras",
                OpenSfmSurfaceSession.OwnedFile(step1.DirectoryPath, $"engine/{OpenSfmCalibrationReview.GridCameraCsvArtifactName}"), cameraHash,
                "Calibrated camera centres")], false));
        }
        foreach (var run in new[] { surfaces.Step2, surfaces.Step3 })
        {
            if (run?.Receipt is not { State: OpenSfmSurfaceState.Review })
                continue;
            var verifiedRun = await PhotogrammetryDeliverables.VerifyCurrentAsync(project, run.Receipt.Stage, run, token).ConfigureAwait(false);
            var set = PhotogrammetryDeliverables.GetSurfaceProducts(verifiedRun);
            available.Add((Path.GetFileName(verifiedRun.DirectoryPath), SurfaceInputs(verifiedRun, set), set.IsTiled));
        }

        var published = new List<string>();
        // Record the fit even when no derived products are available or a worker fails.
        await WriteIndexAsync(project, registration, epsg, published, token, preservePublished: true).ConfigureAwait(false);
        if (available.Count == 0)
            return null;
        Directory.CreateDirectory(directory);
        string fitPath = OpenSfmSurfaceSession.OwnedFile(directory, FitName);
        string fitJson = JsonSerializer.Serialize(registration, Json);
        if (File.Exists(fitPath))
        {
            if (!string.Equals(await File.ReadAllTextAsync(fitPath, token).ConfigureAwait(false), fitJson, StringComparison.Ordinal))
                throw new InvalidDataException("The published registration evidence has changed.");
        }
        else
            await WriteAtomicallyAsync(fitPath, fitJson, token).ConfigureAwait(false);
        published.Add(Path.GetRelativePath(parent, fitPath));
        OpenSfmInitialRuntime? verified = null;
        foreach (var (revision, products, isTiled) in available)
        {
            string destination = OpenSfmSurfaceSession.OwnedFile(directory, revision);
            if (!Directory.Exists(destination))
            {
                if (runtime is null)
                    throw new InvalidOperationException("The site registration was saved. Restore the bundled worker to publish its products.");
                verified ??= await OpenSfmInitialWorker.VerifyRuntimeAsync(runtime, token).ConfigureAwait(false);
                await PublishRevisionAsync(project, registration, products, destination, verified, token).ConfigureAwait(false);
            }
            var result = await VerifyPublishedAsync(destination, registration.Id, products, token).ConfigureAwait(false);
            control.RequireCurrent(token);
            var definitions = products.ToDictionary(item => item.Name, StringComparer.Ordinal);
            string frame = registration.IsLocalSite ? "Local Site" : "Registered Grid";
            string lineage = Lineage(revision, registration);
            if (isTiled)
            {
                foreach (var set in result.Products.GroupBy(product => definitions[product.Name].HistoryKind, StringComparer.Ordinal))
                {
                    var tiles = set.Select(product => new PhotogrammetryDeliverables.DeliveryTile(product.Name,
                        OpenSfmSurfaceSession.OwnedFile(destination, product.Name), product.OutputSha256)).ToArray();
                    var stored = await PhotogrammetryProjectDeliveryHistory.StoreTileSetAsync(project, tiles, set.Key + " tiles",
                        frame, lineage, token).ConfigureAwait(false);
                    published.Add($"{stored.RelativePath}/{PhotogrammetryDeliverables.TileManifestName}");
                }
            }
            else
                foreach (var product in result.Products)
                {
                    var stored = await PhotogrammetryProjectDeliveryHistory.StoreAsync(project,
                        OpenSfmSurfaceSession.OwnedFile(destination, product.Name), product.OutputSha256,
                        definitions[product.Name].HistoryKind, frame, lineage, token).ConfigureAwait(false);
                    published.Add(stored.RelativePath);
                }
            await WriteIndexAsync(project, registration, epsg, published, token).ConfigureAwait(false);
        }
        control.RequireCurrent(token);
        return directory;
    }

    internal static async Task VerifySurfaceAsync(string directory, OpenSfmSurfaceRun run,
        PhotogrammetryGcpSiteAppliedRegistration registration, CancellationToken token)
    {
        string fit = OpenSfmSurfaceSession.OwnedFile(Path.GetDirectoryName(directory)!, FitName);
        if (await File.ReadAllTextAsync(fit, token).ConfigureAwait(false) != JsonSerializer.Serialize(registration, Json))
            throw new InvalidDataException("The published registration evidence has changed.");
        await VerifyPublishedAsync(directory, registration.Id, SurfaceInputs(run, PhotogrammetryDeliverables.GetSurfaceProducts(run)), token)
            .ConfigureAwait(false);
    }

    private static Product[] SurfaceInputs(OpenSfmSurfaceRun run, PhotogrammetryDeliverables.SurfaceProducts set)
    {
        var products = set.Files.ToDictionary(file => file.Name, StringComparer.Ordinal);
        return set.Files.Select(file =>
        {
            string kind = file.Kind switch { "DSM" => "dsm", "Orthomosaic" => "ortho", _ => "cloud" };
            // Use the matching sealed LAS for both encodings so their registered coordinates share the same source.
            var source = Path.GetExtension(file.Name) == ".laz" ? products[Path.ChangeExtension(file.Name, ".las")] : file;
            return new Product(file.Name, kind, OpenSfmSurfaceSession.OwnedFile(run.DirectoryPath, source.RelativePath),
                source.Sha256, file.Kind);
        }).ToArray();
    }

    private static async Task PublishRevisionAsync(PhotogrammetryProject project, PhotogrammetryGcpSiteAppliedRegistration registration,
        Product[] products, string destination, OpenSfmInitialRuntime runtime, CancellationToken token)
    {
        string staging = Path.Combine(Path.GetDirectoryName(destination)!, $".site-staging-{Guid.NewGuid():N}");
        string logs = Path.Combine(staging, "engine-logs");
        Directory.CreateDirectory(logs);
        var inputs = new List<FileStream>();
        try
        {
            foreach (var item in products.DistinctBy(item => item.Source))
            {
                var input = new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.Read);
                inputs.Add(input);
                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token).ConfigureAwait(false)) != item.Sha256)
                    throw new InvalidDataException($"The source {item.Name} changed after verification.");
            }
            string script = Path.Combine(staging, "apply-registration.py");
            await using (var resource = typeof(PhotogrammetryRegisteredDeliverables).Assembly.GetManifestResourceStream(Worker)
                ?? throw new InvalidOperationException("The installed registration adapter is missing."))
            await using (var output = new FileStream(script, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await resource.CopyToAsync(output, token).ConfigureAwait(false);

            var fit = registration.Transform;
            string spec = Path.Combine(staging, "registration-input.json");
            var request = new
            {
                LocalSite = registration.IsLocalSite, RegistrationId = registration.Id.ToString("N"),
                Pivot = new[] { fit.PivotEasting, fit.PivotNorthing }, Delta = new[] { fit.DeltaEast, fit.DeltaNorth, fit.DeltaHeight },
                fit.Scale, fit.RotationDegrees,
                Products = products.Select(product => new { product.Source, Target = Path.Combine(staging, product.Name), product.Kind })
            };
            await File.WriteAllTextAsync(spec, JsonSerializer.Serialize(request, Json), token).ConfigureAwait(false);
            await OpenSfmInitialWorker.RunProcessAsync(runtime, staging, "register_products", ["-s", "-B", script, spec], token,
                timeoutOverride: Timeout.InfiniteTimeSpan).ConfigureAwait(false);
            var files = new List<RegisteredProduct>();
            foreach (var product in products)
                files.Add(new(product.Name, product.Sha256,
                    await OpenSfmSurfaceSession.HashAsync(Path.Combine(staging, product.Name), token).ConfigureAwait(false)));
            var receipt = new Publication(registration.Id, Path.GetFileName(destination), DateTimeOffset.UtcNow, files.ToArray(),
                await OpenSfmSurfaceSession.HashAsync(script, token).ConfigureAwait(false));
            await File.WriteAllTextAsync(Path.Combine(staging, ReceiptName), JsonSerializer.Serialize(receipt, Json), token).ConfigureAwait(false);
            await project.VerifySavedRevisionAsync(token).ConfigureAwait(false);
            var control = await PhotogrammetryGroundControl.OpenAsync(project, token).ConfigureAwait(false);
            if (control.SiteRegistration?.Id != registration.Id || !HasCurrentShift(control, await OpenSfmStep1Session.LatestAsync(project, token).ConfigureAwait(false)))
                throw new InvalidDataException("The saved registration changed during publication.");
            token.ThrowIfCancellationRequested();
            File.Delete(script);
            File.Delete(spec);
            Directory.Move(staging, destination);
        }
        catch (Exception error) when (File.Exists(Path.Combine(logs, "register_products.stderr.txt")) && error is not OperationCanceledException)
        {
            using var reader = File.OpenText(Path.Combine(logs, "register_products.stderr.txt"));
            var diagnostic = (await reader.ReadToEndAsync(token).ConfigureAwait(false)).Trim();
            if (diagnostic.Length > 1500)
                diagnostic = diagnostic[^1500..];
            throw new InvalidDataException($"Registration publication failed. {diagnostic}", error);
        }
        finally
        {
            foreach (var stream in inputs)
                await stream.DisposeAsync().ConfigureAwait(false);
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static async Task<Publication> VerifyPublishedAsync(string directory, Guid id, Product[] products, CancellationToken token)
    {
        string record = OpenSfmSurfaceSession.OwnedFile(directory, ReceiptName);
        if (!File.Exists(record) || new FileInfo(record).Length > Math.Clamp(512L * products.Length, 16_384L, 32L * 1024 * 1024))
            throw new InvalidDataException("The registered product directory has no valid ownership record.");
        var published = JsonSerializer.Deserialize<Publication>(await File.ReadAllTextAsync(record, token).ConfigureAwait(false), Json);
        if (published?.RegistrationId != id || published.SourceRevision != Path.GetFileName(directory) ||
            published.Products.Length != products.Length)
            throw new InvalidDataException("The registered products do not match their source revision.");
        var indexed = new Dictionary<string, RegisteredProduct>(StringComparer.Ordinal);
        foreach (var product in published.Products)
            if (!indexed.TryAdd(product.Name, product))
                throw new InvalidDataException("The registered products contain a duplicate filename.");
        foreach (var expected in products)
        {
            if (!indexed.TryGetValue(expected.Name, out var match) || match.SourceSha256 != expected.Sha256 || await OpenSfmSurfaceSession.HashAsync(
                    OpenSfmSurfaceSession.OwnedFile(directory, expected.Name), token).ConfigureAwait(false) != match.OutputSha256)
                throw new InvalidDataException($"The registered {expected.Name} copy has changed.");
        }
        return published;
    }

    private static async Task WriteIndexAsync(PhotogrammetryProject project, PhotogrammetryGcpSiteAppliedRegistration registration,
        int epsg, List<string> files, CancellationToken token, bool preservePublished = false)
    {
        string parent = Path.GetDirectoryName(project.Path)!;
        string indexData = OpenSfmSurfaceSession.OwnedFile(parent, ".wylas-registration-index");
        Directory.CreateDirectory(indexData);
        await using var indexLock = new FileStream(Path.Combine(indexData, "index.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var entry = new IndexEntry(project.Name, Path.GetFileName(project.Path), epsg, project.OutputReference!.Geoid.ToString(),
            registration, files.ToArray());
        string entryPath = OpenSfmSurfaceSession.OwnedFile(indexData, $"{project.Id:N}.json");
        if (preservePublished && File.Exists(entryPath) && JsonSerializer.Deserialize<IndexEntry>(
                await File.ReadAllTextAsync(entryPath, token).ConfigureAwait(false), Json) is { } previous &&
            previous.Registration.Id == registration.Id)
            entry = entry with { Files = previous.Files };
        await WriteAtomicallyAsync(entryPath, JsonSerializer.Serialize(entry, Json), token).ConfigureAwait(false);
        var page = new StringBuilder(IndexMarker + "\n<!doctype html><html lang='en'><meta charset='utf-8'><title>Photogrammetry Project Info</title>" +
            "<style>body{font:16px system-ui,sans-serif;max-width:75rem;margin:2rem auto;padding:0 1rem;color:#181818}section{border-top:1px solid #777;margin-top:2rem}table{border-collapse:collapse}th,td{border:1px solid #bbb;padding:.4rem;text-align:left}</style>" +
            "<h1>Photogrammetry Project Info</h1><h2>GCP site registrations</h2>");
        foreach (string path in Directory.EnumerateFiles(indexData, "*.json").Order(StringComparer.Ordinal))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _) || new FileInfo(path).Length > 32 * 1024 * 1024)
                continue;
            var row = JsonSerializer.Deserialize<IndexEntry>(await File.ReadAllTextAsync(path, token).ConfigureAwait(false), Json);
            if (row is not null)
                AppendEntry(page, row);
        }
        page.Append("</html>");
        await PhotogrammetryProjectDeliveryHistory.MergeRegistrationIndexAsync(project, page.ToString(), token).ConfigureAwait(false);
    }

    private static void AppendEntry(StringBuilder page, IndexEntry entry)
    {
        static string Encode(string content) => WebUtility.HtmlEncode(content);
        static string Number(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);
        static string Link(string path) => string.Join('/', path.Split('/', '\\').Select(Uri.EscapeDataString));
        var reg = entry.Registration;
        var fit = reg.Transform;
        page.Append($"<section><h3>{Encode(entry.ProjectName)} · {(reg.IsLocalSite ? "Local Site" : "Registered Grid")}</h3>" +
            $"<p><a href='{Link(entry.ProjectFile)}'>{Encode(entry.ProjectFile)}</a> · {reg.AppliedUtc:u}<br>" +
            $"Source EPSG:{entry.Epsg} · {reg.HorizontalUnit} XY · {reg.HeightUnit} elevation · {Encode(entry.Geoid)}<br>" +
            $"Step 1 {Encode(reg.Step1Revision)} · Registration {reg.Id:N}</p>" +
            $"<p>Pivot E {Number(fit.PivotEasting)} · N {Number(fit.PivotNorthing)}<br>" +
            $"Shift N {Number(fit.DeltaNorth)} · E {Number(fit.DeltaEast)} · Elevation {Number(fit.DeltaHeight)}<br>" +
            $"Horizontal scale {Number(fit.Scale)} · Rotation {Number(fit.RotationDegrees)}° · {reg.Fit.IncludedCount} fitted GCPs</p>");
        page.Append("<p>Residuals describe fit to the selected GCPs. Evaluate independent checkpoints separately.</p>");
        page.Append("<table><thead><tr><th>GCP</th><th>Marks</th><th>Fit</th><th>North</th><th>East</th><th>Elevation</th></tr></thead><tbody>");
        foreach (var row in reg.Fit.Residuals)
        {
            page.Append($"<tr><td>{Encode(row.Point.PointId.Name)}</td><td>{row.Point.Marks}</td>" +
                $"<td>{Encode(row.Included ? "Included" : row.Point.Issue ?? "Excluded")}</td>");
            if (row.Residual is { } value)
                page.Append($"<td>{Number(value.Y)}</td><td>{Number(value.X)}</td><td>{Number(value.Z)}</td></tr>");
            else
                page.Append("<td colspan='3'>Unscored</td></tr>");
        }
        page.Append("</tbody></table>");
        if (entry.Files.Length == 0)
            page.Append("<p>Registered products have not been published.</p>");
        else
        {
            page.Append("<ul>");
            foreach (string file in entry.Files)
                page.Append($"<li><a href='{Link(file)}'>{Encode(Path.GetFileName(file))}</a></li>");
            page.Append("</ul>");
        }
        page.Append("</section>");
    }

    private static async Task WriteAtomicallyAsync(string path, string text, CancellationToken token)
    {
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, text, token).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private sealed record Product(string Name, string Kind, string Source, string Sha256, string HistoryKind);
    private sealed record RegisteredProduct(string Name, string SourceSha256, string OutputSha256);
    private sealed record Publication(Guid RegistrationId, string SourceRevision, DateTimeOffset PublishedUtc,
        RegisteredProduct[] Products, string WorkerSha256);
    private sealed record IndexEntry(string ProjectName, string ProjectFile, int Epsg, string Geoid,
        PhotogrammetryGcpSiteAppliedRegistration Registration, string[] Files);
}
