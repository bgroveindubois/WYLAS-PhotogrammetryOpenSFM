using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;
using System.Security.Cryptography;
using System.Text.Json;

if (args.Length != 3 || !int.TryParse(args[2], out int last) || last is < 0 or > 3)
    throw new ArgumentException("Specify the app root, generated flight folder and last stage (0–3).");
string engine = Path.GetFullPath(Path.Combine(args[0], "runtime", "opensfm"));
string root = Path.GetFullPath(args[1]);
string folder = Path.Combine(root, "photos");
var inputs = Enumerable.Range(1, 12).Select(n => new RtkPhotoSelection("Synthetic", Path.Combine(folder, $"SYNTHETIC_{n:00}.JPG"))).ToArray();
if (!File.Exists(Path.Combine(root, "synthetic-flight.json")) || inputs.Any(file => !File.Exists(file.Path)))
    throw new InvalidDataException("Generate a complete synthetic test block first.");
using var inventory = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "synthetic-flight.json")));
var hashes = inventory.RootElement.GetProperty("images");
if (!inventory.RootElement.GetProperty("synthetic").GetBoolean() || hashes.EnumerateObject().Count() != inputs.Length)
    throw new InvalidDataException("The synthetic inventory is incomplete.");
foreach (var photo in inputs)
{
    await using var stream = File.OpenRead(photo.Path);
    if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream)) != hashes.GetProperty(Path.GetFileName(photo.Path)).GetString())
        throw new InvalidDataException("A generated image changed after creation.");
}
var intake = await RtkPhotoIntake.ReviewAsync(inputs, new(0.05, 0.10, "Synthetic camera rays and mock uncertainty. No field observations.", null));
if (intake.Photos.Any(photo => !photo.Included))
    throw new InvalidDataException(string.Join(", ", intake.Photos.SelectMany(photo => photo.Issues).Distinct()));
var layout = PhotogrammetryProjectLayout.Resolve(root, "SyntheticCourse", root);
var project = await PhotogrammetryProject.CreateConfiguredRtkAsync(layout, new(32611));
project = await project.AttachRtkIntakeAsync(intake, false);
Console.WriteLine("Intake passed for all twelve generated photos. Project: " + project.Path);
if (last == 0) return;

var worker = OpenSfmInitialRuntime.FromBuildDirectory(engine, canonicalTrial: true);
var budget = new OpenSfmResourceLimits(MaximumCpuThreads: 2);
var progress = new Progress<string>(Console.WriteLine);
var sparse = await OpenSfmStep1Session.RunAsync(project, worker, null, new(0.08, 0.10), progress,
    tiePointProfile: OpenSfmTiePointProfile.RtkNeighbourPairs, resources: budget, exactCameraPositionTrial: true,
    featureResolution: OpenSfmFeatureResolution.Full);
Console.WriteLine($"Step 1: {sparse.Receipt.CameraCount} cameras, {sparse.Receipt.SparsePointCount} points, {sparse.Receipt.MeanReprojectionErrorPixels} px.");
if (sparse.Receipt.State != OpenSfmStep1State.AwaitingCheckpoints || sparse.Receipt.CameraCount != inputs.Length || sparse.Receipt.SparsePointCount <= 0)
    throw new InvalidDataException(sparse.Receipt.Issue ?? "The generated test block failed its registration check.");
if (last == 1) return;
await OpenSfmSurfaceSession.AcceptStep1Async(project, sparse.DirectoryPath);
var dense = await OpenSfmSurfaceSession.RunStep2Async(project, worker,
    new(MaximumImageSize: 640, OutputReference: project.OutputReference, Resources: budget), progress);
await dense.VerifyReviewAsync();
Console.WriteLine("Step 2: " + dense.Receipt.Summary);
if (last == 2) return;
await OpenSfmSurfaceSession.AcceptStep2Async(project, dense.DirectoryPath);
var raster = await OpenSfmSurfaceSession.RunStep3Async(project, worker, new(PixelSizeMetres: 0.2, Resources: budget), progress);
await raster.VerifyReviewAsync();
Console.WriteLine("Step 3: " + raster.Receipt.Summary);
var handoffPath = Path.Combine(root, "SyntheticTerrain.wylas");
if (await PhotogrammetryRegisteredDeliverables.PublishAsync(project, worker) is not null ||
    (await PhotogrammetryProjectDeliveryHistory.VersionsAsync(project)).Any(version => version.ProjectId == project.Id))
    throw new InvalidDataException("A surface was published before the simulated registration.");
try
{
    await TerrainVisionProjectHandoff.CreateAsync(project, handoffPath);
    throw new InvalidDataException("An unregistered handoff escaped the release gate.");
}
catch (InvalidOperationException error) when (error.Message == PhotogrammetryRegisteredDeliverables.PendingShift) { }

// This fictional control derives from the fitted cameras. It exercises the registration gate only.
// It is never an independent checkpoint, a surveyed position or an accuracy measurement.
var centre = (await ProjectCoordinateTools.TransformAsync(4326, 32611, [(-117m, 35m)])).Single();
var mark = new PhotogrammetryGcpPoint("Simulated", centre.East, centre.North, 800m);
var candidates = await PhotogrammetryGcpPhotoCandidates.FindAsync(project, mark);
string source = Path.Combine(root, "synthetic-registration.pnezd");
await File.WriteAllTextAsync(source, FormattableString.Invariant($"Simulated,{mark.Northing},{mark.Easting},{mark.Height},GCP\n"));
var control = await (await PhotogrammetryGroundControl.OpenAsync(project)).ImportPnezdAsync(source);
foreach (var photo in candidates.Candidates.Where(candidate => candidate.Pixel.HasValue).Take(6))
    control = await control.SetMarkAsync(control.Points.Single().Id, photo.ImageName, photo.SourceSha256, photo.Pixel!.Value);
var measurements = await PhotogrammetryGcpSiteRegistration.MeasureAsync(project, control);
control = await control.ApplySiteRegistrationAsync(measurements, new HashSet<PhotogrammetryGroundPointId>());
Console.WriteLine("Synthetic self-projection applied for handoff testing only. No independent control or accuracy assessment.");
await PhotogrammetryRegisteredDeliverables.PublishAsync(project, worker);
var approved = await PhotogrammetryProjectDeliveryHistory.ExportableVersionsAsync(project);
var merged = approved.Single(row => row.Kind == "Dense cloud");
string selectedCopy = Path.Combine(root, "SyntheticRegistered.las");
await PhotogrammetryProjectDeliveryHistory.ExportCopyAsync(project, merged, selectedCopy);
if (!approved.Any(row => row.Kind == "Orthomosaic") || !File.Exists(selectedCopy) ||
    (await PhotogrammetryProjectDeliveryHistory.VersionsAsync(project)).Any(row => row.ProjectId == project.Id && row.Frame == "Grid"))
    throw new InvalidDataException("Registered delivery failed or a raw surface was also issued.");
var handoff = await TerrainVisionProjectHandoff.CreateAsync(project, handoffPath);
if (handoff.MatchedPhotos != inputs.Length || !File.Exists(handoff.CloudPath) || !File.Exists(handoff.OrthoPath))
    throw new InvalidDataException("The course handoff is missing the cloud, ortho or paired cameras.");
Console.WriteLine($"Step 4: {handoff.MatchedPhotos} photos, cloud and orthomosaic. Open {handoff.ProjectPath} in WYLAS Terrain Vision.");
