using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private readonly Button runInitial;
    private readonly ToolStripMenuItem openInitialReview;
    private readonly ToolStripMenuItem openTerrainVision;
    private readonly TreeNode initialNode = new("Step 1 · Initial processing");
    private OpenSfmInitialRuntime? initialRuntime;
    private string? runtimeDiscoveryIssue;
    private OpenSfmStep1Session? initialReview;
    private bool initialRunning;

    private static string PortableBuildDirectory => OpenSfmInitialRuntime.PortableBuildDirectory(AppContext.BaseDirectory);

    private string RuntimeSetupIssue => runtimeDiscoveryIssue ??
        "The OpenSfM worker for this revision is unavailable. Extract the complete portable package, or choose Alternate runtime for a separate verified build.";

    private void FindLocalRuntime()
    {
        var discovered = OpenSfmInitialRuntime.Discover(AppContext.BaseDirectory,
            Environment.GetEnvironmentVariable("WYLAS_OPENSFM_BUILD"));
        initialRuntime = discovered.Runtime;
        runtimeDiscoveryIssue = discovered.Issue;
    }

    internal async Task<bool> RunPortableStackSmokeAsync(string outputDirectory)
    {
        string root = PortableBuildDirectory;
        var bundledWorker = OpenSfmInitialRuntime.FromBuildDirectory(root);
        if (initialRuntime != bundledWorker)
            throw new InvalidOperationException("Studio did not discover the OpenSfM worker beside its executable.");
        if (OpenSfmInitialRuntime.DiscoverSelectedBuild(Path.Combine(root, "built-compat"), AppContext.BaseDirectory).Runtime != bundledWorker)
            throw new InvalidOperationException("Studio did not recognize the complete build from the selected wheel folder.");
        await OpenSfmInitialWorker.VerifyRuntimeAsync(bundledWorker);

        var canonical = OpenSfmInitialRuntime.FromBuildDirectory(root, canonicalTrial: true);
        bool hasCanonical = Directory.Exists(Path.Combine(root, "determinism-v2"));
        if (hasCanonical)
            await OpenSfmInitialWorker.VerifyRuntimeAsync(canonical);

        var arizonaWest = await ProjectCoordinateTools.DefinePhotogrammetryOutputAsync(6409, "EPSG:6319");
        var source = new GlobalCoordinateConvention(new("EPSG:6319", "NAD83(2011)", 2010m, CoordinateHeightType.Ellipsoidal, null),
            GeographicAngleFormat.DecimalDegrees, LinearUnit.Meter);
        var height = await ProjectCoordinateTools.ConvertGeoid18HeightsAsync(new(source, LinearUnit.Meter,
            [new("NOAA GEOID18 sample", -80, 40, 100m)]));
        string grid = Path.Combine(root, "runtime", "Library", "share", "proj", ProjectCoordinateTools.Geoid18ConusGridName);
        if (arizonaWest.NativeUnit != LinearUnit.InternationalFoot || Math.Abs(height.Points.Single().OutputHeight - 133.203m) >= 0.001m ||
            !height.Pipeline.Contains($"\"{grid.Replace('\\', '/')}\"", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The relocated stack did not reproduce the Arizona West definition and NOAA sample using its own GDAL and GEOID18 grid.");

        string output = Directory.CreateDirectory(outputDirectory).FullName;
        await using var receipt = new FileStream(Path.Combine(output, "portable-stack-smoke.json"), FileMode.CreateNew, FileAccess.Write);
        await JsonSerializer.SerializeAsync(receipt, new { OpenSfm = bundledWorker, CanonicalVerified = hasCanonical, ArizonaWest = arizonaWest, Height = height },
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
        return true;
    }

    private void ChooseRuntime()
    {
        using var picker = new FolderBrowserDialog
        {
            Description = "Select the private OpenSfM v1.0 Windows compatibility build folder",
            UseDescriptionForTitle = true, ShowNewFolderButton = false
        };
        if (picker.ShowDialog(this) != DialogResult.OK)
            return;
        _ = RunAsync("Verifying the private OpenSfM worker…", async token =>
        {
            var selection = OpenSfmInitialRuntime.DiscoverSelectedBuild(picker.SelectedPath, AppContext.BaseDirectory);
            var candidate = selection.Runtime ?? throw new InvalidOperationException(selection.Issue ?? RuntimeSetupIssue);
            initialRuntime = await OpenSfmInitialWorker.VerifyRuntimeAsync(candidate, token);
            runtimeDiscoveryIssue = null;
            status.Text = "The private OpenSfM build passed its fingerprint check.";
        });
    }

    private bool HasVerifiedStep1Photos() => current?.RtkIntake is { } rtk &&
        rtk.Photos.Count(photo => photo.Included) >= 3 &&
        rtk.Photos.Where(photo => photo.Included).All(photo =>
            rtkAudits.TryGetValue(photo, out var auditResult) && auditResult is { Issue: null, VerifiedPath: not null });

    private void UpdateInitialCommands(bool idle)
    {
        runInitial.Enabled = idle && initialRuntime is not null && HasVerifiedStep1Photos();
        openInitialReview.Enabled = idle && initialReview?.Receipt is { ReportSha256: not null,
            State: not (OpenSfmStep1State.Stale or OpenSfmStep1State.Running) };
        openTerrainVision.Enabled = idle && HasVerifiedStep1Photos() && initialReview?.HasTerrainVisionExport == true;
        string detail = initialRunning ? "The sparse worker is running. The workflow and flight map update as observations arrive." :
            initialReview?.Receipt is { } receipt ? InitialStatus(receipt) :
            initialRuntime is null ? RuntimeSetupIssue :
            !HasVerifiedStep1Photos() ? "Open an RTK project with at least three verified, included photographs." :
            "Ready. Run Step 1 with accurate geolocation and geometrically verified tie points. Right-click for processing options.";
        bool acceptedForDense = surfaceStatus?.Step1Accepted == true && HasVerifiedStep1Photos() &&
            initialReview?.Receipt.State is OpenSfmStep1State.AwaitingCheckpoints or OpenSfmStep1State.CheckpointsPassed or
                OpenSfmStep1State.CheckpointsFailed or OpenSfmStep1State.IncompleteRegistration;
        if (!initialRunning && acceptedForDense)
            detail += " Accepted for dense review.";
        initialNode.Text = initialRunning ? "Step 1 · Running" : acceptedForDense ? "Step 1 · Accepted for dense review" :
            initialReview?.Receipt is { } latest ? $"Step 1 · {InitialCaption(latest.State)}" :
            runInitial.Enabled ? "Step 1 · Ready" : "Step 1 · Initial processing";
        initialNode.Tag = detail;
        if (initialNode.IsSelected)
            stageDetail.Text = detail;
    }

    private void StartInitial() => _ = RunStep1Async();

    private Task RunStep1Async()
    {
        if (current is not { RtkIntake: not null } project || !runInitial.Enabled)
            return Task.CompletedTask;
        return ProcessInitialAsync(async (progress, token) =>
        {
            var plan = ReadStage1Plan(project) ?? DefaultStep1Plan();
            var selectedRuntime = ResolveStep1Runtime(plan);
            Action<PhotogrammetryProcessingEvidence>? processingEvidence = null;
            return await OpenSfmStep1Session.RunAsync(project, selectedRuntime, plan.Checkpoints, plan.Limits, progress, token,
                plan.CameraProfile, plan.TiePointProfile, plan.PnezdCheckpoints, resources: ActiveResourceLimits,
                stageProgress: BeginStep1Progress(plan.ExactCameraPositionTrial), workProgress: ObserveStep1Work(),
                exactCameraPositionTrial: plan.ExactCameraPositionTrial, processingEvidence: processingEvidence,
                featureResolution: FeatureResolutionFor(plan), cameraGroups: ResolveCalibrationProfiles(plan));
        });
    }

    internal async Task<bool> RunDirectStep1SmokeAsync(string projectPath, string outputDirectory, bool allPairs = false,
        bool exactCameraPositionTrial = false, OpenSfmTiePointProfile? matching = null)
    {
        smokeMode = true;
        await OpenFromPathAsync(projectPath);
        if (!IsHandleCreated || !runInitial.Enabled || current is not { } project || ReadStage1Plan(project) is not null ||
            surfaceStatus is not { Step1: null, Step2: null, Step3: null })
            return false;
        var included = rtkPhotos.Where(photo => photo.Included).ToArray();
        if (imageryViews.SelectedTab != flightMapView || FlightMapPhotoCount < included.Length ||
            included.Any(photo => FlightMapPhotoState(photo.ImageName) != FlightPhotoMapState.Waiting) ||
            !VerifyFlightMapOfflineRenderForSmoke())
            return false;
        var profile = matching ?? (allPairs ? OpenSfmTiePointProfile.GeometricPairVerification : DefaultStep1Plan().TiePointProfile);
        bool expectCameraLock = DefaultStep1Plan().ExactCameraPositionTrial;
        if (exactCameraPositionTrial && !expectCameraLock)
            return false;
        if (allPairs || exactCameraPositionTrial || matching.HasValue)
        {
            using (var setup = await CreateProcessingOptionsAsync(project, 1, CancellationToken.None))
            {
                var editor = setup.Initial;
                if (editor is null || editor.Plan.UsesLegacyProcessing() || !editor.SelectMatchingForSmoke(profile) ||
                    editor.Plan.ExactCameraPositionTrial != expectCameraLock)
                    return false;
                SaveProcessingOptions(project, setup, ResourcePreferencesPath());
            }
            await project.VerifySavedRevisionAsync();
            await OpenFromPathAsync(projectPath);
            using var options = await CreateProcessingOptionsAsync(current, 1, CancellationToken.None);
            var saved = ReadStage1Plan(project) ?? DefaultStep1Plan();
            if (saved.TiePointProfile != profile || saved.ExactCameraPositionTrial != expectCameraLock ||
                options.Initial?.Plan != saved || initialReview is not null)
                return false;
        }
        await RunStep1Async();
        WriteStep1ProgressSmokeTrace(outputDirectory);
        return Step1ProgressReachedReview && surfaceStatus is { Step2: null, Step3: null } && runDense.Enabled &&
            initialReview is { Receipt: { CameraProfile: OpenSfmCameraProfile.AdjustedPerspective or OpenSfmCameraProfile.AutoRtkFlightBrown,
                State: OpenSfmStep1State.AwaitingCheckpoints, WithheldInputsSupplied: false } } review &&
            review.Receipt.TiePointProfile == profile && review.Receipt.ExactCameraPositionTrial == expectCameraLock &&
            (step1ExactCameraPositionNode.Parent == initialNode) == expectCameraLock &&
            File.Exists(await review.VerifyReviewAsync()) &&
            step1MapSmokeTrace.Any(transition => transition.State == FlightPhotoMapState.Reading) &&
            step1MapSmokeTrace.Any(transition => transition.State == FlightPhotoMapState.Features) &&
            step1WorkSmokeTrace.Any(update => update.Phase == OpenSfmStep1WorkPhase.GlobalCalibration && update.ImageName is null) &&
            included.All(photo => FlightMapPhotoState(photo.ImageName) == FlightPhotoMapState.Registered) &&
            VerifyFlightMapOfflineRenderForSmoke(Path.Combine(outputDirectory, "flight-map-review.png"));
    }

    private Task ProcessInitialAsync(Func<IProgress<string>, CancellationToken, Task<OpenSfmStep1Session>> process) =>
        RunAsync("Preparing Step 1…", async token =>
        {
            initialRunning = true;
            UpdateInitialCommands(idle: false);
            var progress = new Progress<string>(message =>
            {
                if (initialRunning)
                    status.Text = message;
            });
            try { initialReview = await process(progress, token); }
            catch
            {
                initialReview = current is { } project ? await OpenSfmStep1Session.LatestAsync(project) : null;
                throw;
            }
            finally
            {
                initialRunning = false;
                if (current is { } active && !closeAfterOperation)
                    await RefreshProductReviewsAsync(active, CancellationToken.None);
            }
            status.Text = InitialStatus(initialReview.Receipt);
            ApplyStep1MapRegistration();
            audit.Lines = [.. audit.Lines, "", status.Text, initialReview.DirectoryPath];
        });

    private void OpenInitialReview()
    {
        if (initialReview is not { } review || current is not { } project)
            return;
        var report = Step1ReportLink(project, review, initialRuntime);
        _ = RunAsync("Preparing the Step 1 report…", async token =>
        {
            string path = await report.Resolve(token);
            token.ThrowIfCancellationRequested();
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
                status.Text = InitialStatus(review.Receipt);
            }
            catch (Win32Exception error)
            {
                throw new IOException($"Windows could not open the Step 1 {report.Caption}.", error);
            }
        });
    }

    private Task OpenTerrainVisionAsync()
    {
        if (current is not { } project || initialReview is not { HasTerrainVisionExport: true } selected)
            return Task.CompletedTask;
        return RunAsync("Verifying the Terrain Vision camera files…", async token =>
        {
            var review = await OpenSfmStep1Session.LatestAsync(project, token);
            if (review is null || !string.Equals(selected.DirectoryPath, review.DirectoryPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The Step 1 revision changed. Reopen the project to review its current Terrain Vision files.");
            string path = await review.VerifyTerrainVisionExportAsync(project, token);
            if (!smokeMode)
            {
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
                catch (Win32Exception error) { throw new IOException("Windows could not open the Terrain Vision export folder.", error); }
            }
            status.Text = "Terrain Vision camera files verified.";
            audit.AppendText($"\r\n\r\nTerrain Vision export\r\n{path}");
        });
    }

    internal async Task<bool> RunTerrainVisionExportSmokeAsync(string projectPath)
    {
        smokeMode = true;
        await OpenFromPathAsync(projectPath);
        if (!IsHandleCreated || !openTerrainVision.Enabled || initialReview?.HasTerrainVisionExport != true)
            return false;
        await OpenTerrainVisionAsync();
        return status.Text == "Terrain Vision camera files verified." &&
            audit.Text.Contains("Terrain Vision export", StringComparison.Ordinal);
    }

    private static string InitialCaption(OpenSfmStep1State state) => state switch
    {
        OpenSfmStep1State.AwaitingCheckpoints => "Awaiting checkpoints",
        OpenSfmStep1State.IncompleteRegistration => "Incomplete camera registration",
        OpenSfmStep1State.CheckpointsPassed => "Checkpoint limits met",
        OpenSfmStep1State.CheckpointsFailed => "Checkpoint limits missed",
        OpenSfmStep1State.Stale => "Project changed",
        OpenSfmStep1State.Running => "Run incomplete",
        _ => state.ToString()
    };

    private static string InitialStatus(OpenSfmStep1Receipt receipt)
    {
        string coverage = receipt.ExpectedCameraCount > 0
            ? $"{receipt.CameraCount:N0} of {receipt.ExpectedCameraCount:N0} cameras"
            : $"{receipt.CameraCount:N0} cameras";
        string summary = $"{InitialCaption(receipt.State)} · {coverage} · {receipt.SparsePointCount:N0} sparse points";
        if (receipt.FlightLensStatus is { } flightFit) summary += " · " + flightFit;
        if (receipt.CameraProfile == OpenSfmCameraProfile.DjiFactoryBrownFixedTrial)
            summary += " · Fixed DJI Brown trial";
        if (receipt.CameraProfile == OpenSfmCameraProfile.DjiFactoryBrownAdjustedTrial)
            summary += " · Adjusted DJI Brown trial";
        if (receipt.CanonicalOrderingTrial && !receipt.ExactCameraPositionTrial)
            summary += " · Canonical ordering trial";
        if (receipt.ExactCameraPositionTrial)
            summary += " · Camera geolocation locked";
        if (receipt.FeatureResolution is { } resolution)
            summary += $" · {FeatureResolutionLabel(resolution)} features";
        if (receipt.CheckpointResults is { } rows)
            summary += $" · {rows.Count(row => row.HorizontalErrorMetres is not null):N0} of {receipt.CheckpointCount:N0} checkpoints scored";
        if (receipt.CheckpointConversion is not null)
            summary += " · NAVD88 checkpoints compared in the solver’s ellipsoid reference";
        if (receipt.TerrainVision is { Issue: string exportIssue })
            summary += $" · {exportIssue}";
        else if (receipt.TerrainVision is { RelativeDirectory: not null })
            summary += " · Terrain Vision camera files ready";
        return receipt.Issue is null ? summary : $"{summary} · {receipt.Issue}";
    }

    private static string FeatureResolutionLabel(OpenSfmFeatureResolution resolution) => resolution switch
    {
        OpenSfmFeatureResolution.Full => "Full resolution",
        OpenSfmFeatureResolution.Half => "Half resolution",
        _ => "Legacy 1,024 px"
    };

    internal async Task<bool> RunPublicStep1SmokeAsync(string build, string fixture, string checkpoints, string output,
        OpenSfmFeatureResolution? featureResolution = null)
    {
        smokeMode = true;
        var runtime = OpenSfmInitialRuntime.FromBuildDirectory(build);
        await ProcessInitialAsync((progress, token) => OpenSfmStep1Session.RunPublicFixtureAsync(output, fixture,
            runtime, checkpoints, new(0.08, 0.10), progress, token, featureResolution: featureResolution));
        return IsHandleCreated && initialReview?.Receipt is { PublicFixture: true, CameraCount: 3,
            CheckpointCount: 1, CheckpointResults: [{ Status: "scored", HorizontalErrorMetres: not null, ResidualUpMetres: not null }],
            State: OpenSfmStep1State.CheckpointsPassed or OpenSfmStep1State.CheckpointsFailed } receipt &&
            (featureResolution is not null || receipt.State == OpenSfmStep1State.CheckpointsFailed) &&
            receipt.FeatureResolution == featureResolution &&
            openInitialReview.Enabled && !runDense.Enabled && !runProducts.Enabled &&
            File.Exists(await initialReview.VerifyReviewAsync());
    }

    internal async Task<bool> RunRtkStep1SmokeAsync(string build, string photoList, string output,
        OpenSfmCameraProfile profile = OpenSfmCameraProfile.AdjustedPerspective,
        OpenSfmTiePointProfile tiePoints = OpenSfmTiePointProfile.GeometricPairVerification, bool canonicalTrial = false,
        RtkPhotoCoordinateReference reference = RtkPhotoCoordinateReference.Wgs84, string? checkpoints = null)
    {
        smokeMode = true;
        var runtime = OpenSfmInitialRuntime.FromBuildDirectory(build, canonicalTrial);
        initialRuntime = runtime;
        string root = Directory.CreateDirectory(output).FullName;
        string[] paths = await File.ReadAllLinesAsync(photoList);
        var selections = paths.Select(path => new RtkPhotoSelection("Training flight", path));
        var positions = RtkPhotoIntakeDialog.DefaultPositionSourceFor(reference);
        var intake = await Task.Run(() => RtkPhotoIntake.ReviewAsync(selections,
            new(0.130, 0.170, "Declared ellipsoid coordinates of the original DJI training photos", null, reference, positions)));
        var layout = PhotogrammetryProjectLayout.Resolve(root, "Step 1 RTK smoke", root);
        var project = await PhotogrammetryProject.CreateRtkAsync(layout, intake, confirmExclusions: false);
        await OpenFromPathAsync(project.Path);
        if (!runInitial.Enabled)
            return false;
        await ProcessInitialAsync((progress, token) =>
            OpenSfmStep1Session.RunAsync(project, runtime, checkpoints, new(0.08, 0.10), progress, token, profile, tiePoints));
        await OpenFromPathAsync(project.Path);
        if (initialReview?.Receipt is not { PublicFixture: false } receipt)
            return false;
        bool reviewed = receipt.State == OpenSfmStep1State.IncompleteRegistration || (checkpoints is null
            ? receipt.State == OpenSfmStep1State.AwaitingCheckpoints
            : receipt.State is OpenSfmStep1State.CheckpointsPassed or OpenSfmStep1State.CheckpointsFailed);
        return IsHandleCreated && reviewed && current?.RtkIntake?.Criteria is { } saved &&
            saved.CoordinateReference == reference && saved.PositionSource == positions &&
            receipt.CoordinateCrs == intake.Criteria.CoordinateCrs && receipt.GeographicCameraCsvSha256 is not null &&
            receipt.ExpectedCameraCount == paths.Length && receipt.CameraCount > 0 &&
            receipt.CameraCount + (receipt.UnregisteredImages?.Count() ?? 0) == paths.Length && receipt.SparsePointCount > 0 &&
            receipt.CameraProfile == profile && receipt.TiePointProfile == tiePoints &&
            (checkpoints is null || (receipt.CheckpointCount > 0 && receipt.CheckpointResults?.Length == receipt.CheckpointCount)) &&
            receipt.CanonicalOrderingTrial == canonicalTrial &&
            receipt.Calibration is not null && File.Exists(await initialReview.VerifyReviewAsync()) && openInitialReview.Enabled &&
            !runDense.Enabled && !runProducts.Enabled &&
            processingOptions.Enabled;
    }

    private sealed class Step1SettingsDialog : Form
    {
        private const int LimitDecimalPlaces = 6;
        private readonly TableLayoutPanel editor;
        private readonly FlowLayoutPanel standaloneActions;
        private readonly TextBox checkpoints = new() { ReadOnly = true, Dock = DockStyle.Fill, AccessibleName = "Withheld checkpoint file" };
        private readonly NumericUpDown horizontal;
        private readonly NumericUpDown up;
        private readonly LinearUnit horizontalUnit;
        private readonly LinearUnit heightUnit;
        private readonly OpenSfmStep1Limits openedLimits;
        private readonly decimal initialHorizontal;
        private readonly decimal initialUp;
        private readonly ComboBox tiePointFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList,
            AccessibleName = "Geometrically verified tie point profile", Dock = DockStyle.Fill };
        private readonly Label matchingHelp = new() { Dock = DockStyle.Fill, AutoSize = true,
            ForeColor = DesktopTheme.SecondaryText, AccessibleName = "Step 1 matching explanation" };
        private readonly Label geolocation = new() { Dock = DockStyle.Fill, AutoSize = true, AccessibleName = "Camera geolocation mode" };
        private readonly CheckBox lockCameraGeolocation = new() { Text = "Lock camera geolocation", AutoSize = true };
        private readonly bool cameraLockAvailable;
        private readonly Panel legacyNotice = new() { Dock = DockStyle.Fill, AutoSize = true };
        private readonly ComboBox featureResolution = new()
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Width = 270, AccessibleName = "Step 1 feature image resolution"
        };
        private static readonly OpenSfmFeatureResolution[] FeatureResolutions =
            [OpenSfmFeatureResolution.Full, OpenSfmFeatureResolution.Half, OpenSfmFeatureResolution.Legacy1024];
        private static readonly OpenSfmTiePointProfile[] MatchingProfiles =
            [OpenSfmTiePointProfile.RtkNeighbourPairs, OpenSfmTiePointProfile.GeometricPairVerification,
                OpenSfmTiePointProfile.RtkNeighbourPairs24Features8000];
        private Step1Plan? legacyPlan;
        private readonly FlightCalibrationSettings? calibrationProfiles;
        private readonly CheckBox brownAuto = new() { Text = "Full Brown · estimate a new lens per flight with RTK locked", AutoSize = true };

        public string? Checkpoints => checkpoints.Text.Length == 0 || PnezdCheckpoints is not null ? null : checkpoints.Text;
        public OpenSfmPnezdCheckpoints? PnezdCheckpoints { get; private set; }
        public OpenSfmStep1Limits Limits => new(
            horizontal.Value == initialHorizontal ? openedLimits.HorizontalUsSurveyFeet : ToUsSurveyFeet(horizontal.Value, horizontalUnit),
            up.Value == initialUp ? openedLimits.UpUsSurveyFeet : ToUsSurveyFeet(up.Value, heightUnit));
        public OpenSfmTiePointProfile TiePointProfile => legacyPlan is { } saved && !saved.HasStandardMatching()
            ? saved.TiePointProfile : tiePointFilter.SelectedIndex >= 0
                ? MatchingProfiles[tiePointFilter.SelectedIndex] : Step1Plan.Default.TiePointProfile;
        public Step1Plan Plan => (legacyPlan ?? Step1Plan.Default) with
        {
            Checkpoints = Checkpoints,
            Limits = Limits,
            TiePointProfile = TiePointProfile,
            PnezdCheckpoints = PnezdCheckpoints,
            ExactCameraPositionTrial = lockCameraGeolocation.Checked,
            CameraProfile = legacyPlan?.CameraProfile ?? (brownAuto.Checked && brownAuto.Enabled
                ? OpenSfmCameraProfile.AutoRtkFlightBrown : OpenSfmCameraProfile.AdjustedPerspective),
            FeatureResolution = FeatureResolutions[featureResolution.SelectedIndex],
            CalibrationProfiles = calibrationProfiles
        };
        internal bool EditorValid => tiePointFilter.SelectedIndex >= 0 &&
            Limits is { HorizontalUsSurveyFeet: > 0 and <= 1000, UpUsSurveyFeet: > 0 and <= 1000 };
        internal event EventHandler? EditorChanged;

        internal Control DetachEditor()
        {
            AcceptButton = null;
            CancelButton = null;
            standaloneActions.Visible = false;
            Controls.Remove(editor);
            return editor;
        }

        public Step1SettingsDialog(RtkIntakeCriteria criteria, PhotogrammetryOutputReference? outputReference,
            LinearUnit horizontalUnit, LinearUnit heightUnit, Step1Plan? definition, bool cameraLockAvailable,
            int[]? sourceImageLongEdges = null)
        {
            this.horizontalUnit = horizontalUnit;
            this.heightUnit = heightUnit;
            this.cameraLockAvailable = cameraLockAvailable;
            legacyPlan = definition?.UsesLegacyProcessing() == true ? definition : null;
            calibrationProfiles = definition?.CalibrationProfiles;
            lockCameraGeolocation.Checked = definition?.ExactCameraPositionTrial ?? cameraLockAvailable;
            brownAuto.Checked = definition?.CameraProfile == OpenSfmCameraProfile.AutoRtkFlightBrown ||
                definition is null && cameraLockAvailable;
            openedLimits = definition?.Limits ?? Step1Plan.Default.Limits;
            string horizontalCaption = $"Horizontal limit ({PhotoUnits.UnitLabel(horizontalUnit)})";
            string upCaption = $"Absolute Up limit ({PhotoUnits.UnitLabel(heightUnit)})";
            horizontal = Limit(horizontalCaption, openedLimits.HorizontalUsSurveyFeet, horizontalUnit);
            up = Limit(upCaption, openedLimits.UpUsSurveyFeet, heightUnit);
            initialHorizontal = horizontal.Value;
            initialUp = up.Value;
            Text = "Step 1 processing options";
            ClientSize = new(690, 385);
            Font = DesktopTheme.UiFont;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            var layout = editor = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new(12), ColumnCount = 2 };
            layout.ColumnStyles.Add(new(SizeType.Absolute, 164));
            layout.ColumnStyles.Add(new(SizeType.Percent, 100));
            var files = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, AutoSize = true };
            files.ColumnStyles.Add(new(SizeType.Percent, 100));
            files.ColumnStyles.Add(new(SizeType.AutoSize));
            files.ColumnStyles.Add(new(SizeType.AutoSize));
            files.ColumnStyles.Add(new(SizeType.AutoSize));
            var browse = new Button { Text = "JSON…", AutoSize = true };
            bool withGeoid = criteria.CoordinateReference == RtkPhotoCoordinateReference.Nad83_2011 && criteria.CoordinateEpoch == 2010m;
            var pnezd = new Button { Text = "GEOID18 PNEZD…", AutoSize = true, Enabled = withGeoid,
                AccessibleName = "Add withheld NAD83(2011) NAVD88 PNEZD checkpoints" };
            var clear = new Button { Text = "Clear", AutoSize = true };
            files.Controls.Add(checkpoints, 0, 0);
            files.Controls.Add(browse, 1, 0);
            files.Controls.Add(pnezd, 2, 0);
            files.Controls.Add(clear, 3, 0);
            Add("Withheld checkpoints", files, 0);
            Add(horizontalCaption, horizontal, 1);
            Add(upCaption, up, 2);
            Add("Camera geolocation", geolocation, 3);
            var lockOptions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown };
            lockOptions.Controls.Add(lockCameraGeolocation);
            lockOptions.Controls.Add(brownAuto);
            brownAuto.CheckedChanged += (_, _) => EditorChanged?.Invoke(this, EventArgs.Empty);
            lockOptions.Controls.Add(new Label { AutoSize = true, MaximumSize = new(497, 0), ForeColor = DesktopTheme.SecondaryText,
                Text = "At least 12 verified wide originals per flight and sensor. Approved lenses take priority. Review the Step 1 lens report." });
            lockOptions.Controls.Add(new Label
            {
                AutoSize = true, ForeColor = DesktopTheme.SecondaryText, MaximumSize = new(530, 0),
                Text = cameraLockAvailable
                    ? "Holds imported East, North and Up in the final Step 1 adjustment. Camera orientation can still adjust."
                    : "Camera locking requires the complete portable package with the position-lock worker."
            });
            layout.Controls.Add(lockOptions, 1, 4);
            tiePointFilter.Items.AddRange(["RTK neighbours · 12", "Broader GPS search", "RTK neighbours · 24, higher keypoint target"]);
            var profile = definition is { } defined && defined.HasStandardMatching() ? defined.TiePointProfile : Step1Plan.Default.TiePointProfile;
            tiePointFilter.SelectedIndex = Array.IndexOf(MatchingProfiles, profile);
            Add("Tie points", tiePointFilter, 5);
            layout.Controls.Add(matchingHelp, 1, 6);
            int nextRow = 7;
            featureResolution.Items.AddRange(["Full · original image size (default)", "Half · 2× downsample", "Legacy · 1,024 px long edge"]);
            featureResolution.SelectedIndex = Array.IndexOf(FeatureResolutions, FeatureResolutionFor(definition ?? Step1Plan.Default));
            var resolutionControls = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown };
            resolutionControls.Controls.Add(featureResolution);
            var featureSize = new Label { AutoSize = true, MaximumSize = new(505, 0), ForeColor = DesktopTheme.SecondaryText };
            resolutionControls.Controls.Add(featureSize);
            featureResolution.SelectedIndexChanged += (_, _) =>
            {
                UpdateFeatureSize();
                EditorChanged?.Invoke(this, EventArgs.Empty);
            };
            UpdateFeatureSize();
            Add("Feature image resolution", resolutionControls, nextRow++);

            void UpdateFeatureSize()
            {
                if (sourceImageLongEdges is not { Length: > 0 } sizes || featureResolution.SelectedIndex < 0)
                {
                    featureSize.Text = "Half scales each source image by 2× for feature detection. Legacy repeats the original 1,024 px cap.";
                    return;
                }
                int minimum = sizes.Min(), maximum = sizes.Max();
                var selected = FeatureResolutions[featureResolution.SelectedIndex];
                int Output(int size) => selected switch
                {
                    OpenSfmFeatureResolution.Half => Math.Max(3, size / 2),
                    OpenSfmFeatureResolution.Legacy1024 => Math.Min(1024, size),
                    _ => size
                };
                static string Length(int min, int max) => min == max ? $"{max:N0}" : $"{min:N0}–{max:N0}";
                featureSize.Text = $"Source long edge {Length(minimum, maximum)} px → feature input {Length(Output(minimum), Output(maximum))} px.";
            }
            var legacyDetails = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown };
            legacyDetails.Controls.Add(new Label
            {
                Text = "This project has saved settings from an earlier build.\r\nUse standard processing and save before starting a new Step 1 run.",
                AutoSize = true, ForeColor = DesktopTheme.SecondaryText, MaximumSize = new(560, 0)
            });
            var standard = new Button { Text = "Use standard processing", AutoSize = true };
            standard.Click += (_, _) => SwitchToStandardProcessing();
            legacyDetails.Controls.Add(standard);
            legacyNotice.Controls.Add(legacyDetails);
            layout.Controls.Add(legacyNotice, 0, nextRow++);
            layout.SetColumnSpan(legacyNotice, 2);
            var description = new Label
            {
                Dock = DockStyle.Fill, AutoSize = true, Padding = new(0, 6, 0, 6),
                Text = $"The camera solve uses {criteria.CoordinateCrs} latitude and longitude with ellipsoid heights in metres. " +
                    (withGeoid ? "Use GEOID18 PNEZD for withheld NAVD88 control with optional original-image marks. " :
                        "GEOID18 PNEZD requires NAD83(2011) image coordinates at epoch 2010.0. ") +
                    "The limits flag camera shifts for the dense-input review. The same tolerances score any supplied independent checkpoints after reconstruction."
            };
            layout.Controls.Add(description, 0, nextRow++);
            layout.SetColumnSpan(description, 2);
            var start = new Button { Text = "Save settings", AutoSize = true, DialogResult = DialogResult.OK };
            var close = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
            var actions = standaloneActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            actions.Controls.AddRange([start, close]);
            layout.Controls.Add(actions, 1, nextRow);
            Controls.Add(layout);
            AcceptButton = start;
            CancelButton = close;
            clear.Click += (_, _) =>
            {
                PnezdCheckpoints = null;
                checkpoints.Clear();
                EditorChanged?.Invoke(this, EventArgs.Empty);
            };
            browse.Click += (_, _) =>
            {
                using var picker = new OpenFileDialog { Filter = "Withheld checkpoints JSON|*.json" };
                if (picker.ShowDialog(layout.FindForm() ?? this) == DialogResult.OK)
                {
                    PnezdCheckpoints = null;
                    checkpoints.Text = picker.FileName;
                    EditorChanged?.Invoke(this, EventArgs.Empty);
                }
            };
            pnezd.Click += (_, _) =>
            {
                using var picker = new ProjectedCheckpointDialog(outputReference, horizontalUnit, PnezdCheckpoints);
                if (picker.ShowDialog(layout.FindForm() ?? this) == DialogResult.OK && picker.Source is { } selection)
                {
                    PnezdCheckpoints = selection;
                    checkpoints.Text = selection.PnezdPath;
                    EditorChanged?.Invoke(this, EventArgs.Empty);
                }
            };
            if (definition is { } saved)
            {
                PnezdCheckpoints = saved.PnezdCheckpoints;
                checkpoints.Text = saved.PnezdCheckpoints?.PnezdPath ?? saved.Checkpoints ?? "";
            }
            horizontal.ValueChanged += (_, _) => EditorChanged?.Invoke(this, EventArgs.Empty);
            up.ValueChanged += (_, _) => EditorChanged?.Invoke(this, EventArgs.Empty);
            UpdateCameraOptions();
            lockCameraGeolocation.CheckedChanged += (_, _) =>
            {
                UpdateCameraOptions();
                EditorChanged?.Invoke(this, EventArgs.Empty);
            };
            tiePointFilter.SelectedIndexChanged += (_, _) =>
            {
                UpdateMatchingHelp();
                EditorChanged?.Invoke(this, EventArgs.Empty);
            };
            void Add(string caption, Control field, int row)
            {
                layout.Controls.Add(new Label { Text = caption, AutoSize = true, Padding = new(0, 6, 0, 0) }, 0, row);
                layout.Controls.Add(field, 1, row);
            }
        }

        private void SwitchToStandardProcessing()
        {
            legacyPlan = null;
            // Rejoin the new-plan optics only on explicit migration, retaining the saved position lock.
            brownAuto.Checked = lockCameraGeolocation.Checked && cameraLockAvailable &&
                calibrationProfiles is not { Choices.Length: > 0 };
            UpdateCameraOptions();
            EditorChanged?.Invoke(this, EventArgs.Empty);
        }

        private void UpdateCameraOptions()
        {
            string? savedProfile = legacyPlan switch
            {
                { CameraProfile: OpenSfmCameraProfile.DjiFactoryBrownFixedTrial } => "Saved fixed DJI Brown calibration",
                { CameraProfile: OpenSfmCameraProfile.DjiFactoryBrownAdjustedTrial } => "Saved adjusted DJI Brown calibration",
                { UseCanonicalTrial: true } => "Saved alternate solver ordering",
                not null => "Saved alternate matching profile",
                _ => null
            };
            geolocation.Text = savedProfile ?? (lockCameraGeolocation.Checked
                ? "Accurate RTK geolocation · On. Camera positions locked in the final adjustment."
                : "Accurate RTK geolocation · On. Uses reported East, North and Up uncertainty.");
            legacyNotice.Visible = legacyPlan is not null;
            tiePointFilter.Enabled = legacyPlan?.HasStandardMatching() != false;
            lockCameraGeolocation.Enabled = cameraLockAvailable || lockCameraGeolocation.Checked;
            brownAuto.Enabled = legacyPlan is null && lockCameraGeolocation.Checked && cameraLockAvailable &&
                calibrationProfiles is not { Choices.Length: > 0 };
            UpdateMatchingHelp();
        }

        internal bool SelectMatchingForSmoke(OpenSfmTiePointProfile profile)
        {
            tiePointFilter.SelectedIndex = Array.IndexOf(MatchingProfiles, profile);
            return TiePointProfile == profile;
        }

        internal bool SelectFeatureResolutionForSmoke(OpenSfmFeatureResolution resolution)
        {
            if (featureResolution is null)
                return false;
            featureResolution.SelectedIndex = Array.IndexOf(FeatureResolutions, resolution);
            return Plan.FeatureResolution == resolution;
        }

        private void UpdateMatchingHelp() => matchingHelp.Text = TiePointProfile switch
        {
            OpenSfmTiePointProfile.RtkNeighbourPairs => $"Proposes up to 12 nearby photos within {MatchingRadius} of each image and verifies pair geometry.",
            OpenSfmTiePointProfile.RtkNeighbourPairs24Features8000 => $"Proposes up to 24 nearby photos within {MatchingRadius} of each image and verifies pair geometry. Targets 8,000 keypoints per photo before descriptor orientation.",
            OpenSfmTiePointProfile.TighterPairVerificationTrial => "Uses the broader GPS search with a tighter geometric inlier threshold.",
            OpenSfmTiePointProfile.ThreeVerifiedViewsTrial => "Uses the broader GPS search and keeps tracks supported by at least three verified views.",
            _ => $"Tests all eligible pairs within {MatchingRadius} and verifies pair geometry. Use when overlapping photos fall beyond the nearest 12."
        };

        private string MatchingRadius => $"{CoordinateUnits.Convert(150m, LinearUnit.Meter, horizontalUnit):0.###} {PhotoUnits.UnitLabel(horizontalUnit)}";

        internal bool VerifyMatchingChoicesForSmoke()
        {
            int original = tiePointFilter.SelectedIndex;
            bool MatchesHelp() => matchingHelp.Text.Contains(MatchingRadius, StringComparison.Ordinal) &&
                matchingHelp.Text.Contains("verifies pair geometry", StringComparison.Ordinal);
            try
            {
                if (TiePointProfile != Step1Plan.Default.TiePointProfile || !MatchesHelp() ||
                    tiePointFilter.Items.Count != 3 || !geolocation.Text.Contains("Accurate RTK geolocation · On", StringComparison.Ordinal))
                    return false;
                tiePointFilter.SelectedIndex = 2;
                if (TiePointProfile != OpenSfmTiePointProfile.RtkNeighbourPairs24Features8000 || !MatchesHelp() ||
                    !matchingHelp.Text.Contains("8,000 keypoints", StringComparison.Ordinal))
                    return false;
                tiePointFilter.SelectedIndex = 1;
                return TiePointProfile == OpenSfmTiePointProfile.GeometricPairVerification &&
                    tiePointFilter.SelectedItem is "Broader GPS search" && MatchesHelp();
            }
            finally { tiePointFilter.SelectedIndex = original; }
        }

        private static double ToUsSurveyFeet(decimal value, LinearUnit unit) =>
            (double)CoordinateUnits.Convert(value, unit, LinearUnit.UsSurveyFoot);

        private static NumericUpDown Limit(string name, double surveyFeet, LinearUnit unit)
        {
            decimal maximum = CoordinateUnits.Convert(1000m, LinearUnit.UsSurveyFoot, unit);
            decimal displayed = CoordinateUnits.Convert((decimal)surveyFeet, LinearUnit.UsSurveyFoot, unit);
            return new NumericUpDown
            {
                AccessibleName = name, DecimalPlaces = LimitDecimalPlaces, Minimum = 0, Maximum = maximum,
                Increment = Math.Round(CoordinateUnits.Convert(0.005m, LinearUnit.UsSurveyFoot, unit), LimitDecimalPlaces),
                Value = Math.Min(Math.Round(displayed, LimitDecimalPlaces), maximum), Width = 115
            };
        }
    }
}
