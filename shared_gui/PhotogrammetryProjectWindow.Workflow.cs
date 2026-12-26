using System.Text.Json;
using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private readonly TreeNode setupNode = new("Project setup");
    private readonly TreeNode intakeNode = new("Import photos");
    private readonly TreeNode optionsNode = new("Processing options");
    private readonly Label workflowNextStep = new()
    {
        Dock = DockStyle.Fill, AutoEllipsis = true, ForeColor = DesktopTheme.SecondaryText,
        TextAlign = ContentAlignment.MiddleLeft, AccessibleName = "Next workflow step"
    };
    private static readonly JsonSerializerOptions WorkflowJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, AllowDuplicateProperties = false
    };

    private void ConfigureWorkflowMenu(TreeView workflow)
    {
        var menu = new ContextMenuStrip();
        workflow.ContextMenuStrip = menu;
        workflow.Disposed += (_, _) => menu.Dispose();
        workflow.NodeMouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Right)
                workflow.SelectedNode = e.Node;
        };
        menu.Opening += (_, e) =>
        {
            if (menu.SourceControl == workflow && Control.MouseButtons != MouseButtons.None &&
                workflow.GetNodeAt(workflow.PointToClient(Cursor.Position)) is { } clicked)
                workflow.SelectedNode = clicked;
            BuildWorkflowMenu(menu, workflow.SelectedNode);
            e.Cancel = menu.Items.Count == 0;
        };
    }

    private void BuildWorkflowMenu(ContextMenuStrip menu, TreeNode? node)
    {
        while (menu.Items.Count > 0)
        {
            var previous = menu.Items[0];
            menu.Items.RemoveAt(0);
            previous.Dispose();
        }
        bool idle = operation is null;
        if (node == setupNode)
        {
            Add("New project", create.Enabled, StartNewProject);
            Add("Open project…", open.Enabled, BrowseProject);
            Add("Project reference…", setProjectReference.Enabled, EditRtkProjectReference);
            Add("Save project", CanConfirmProjectSave, () => _ = ConfirmProjectSaveAsync());
            return;
        }
        if (node == intakeNode)
        {
            Add("Import RTK photos…", importRtkPhotos.Enabled, () => StartImportRtkPhotos());
            return;
        }
        if (node == optionsNode)
        {
            Add("Processing options…", processingOptions.Enabled, () => _ = ShowProcessingOptionsAsync());
            return;
        }
        if (node == groundControlNode)
        {
            Add("Tag or review ground control on map", idle, ShowGroundControlWorkflow);
            bool canShift = CanFitGroundControlSite;
            Add("Fit dataset with single point shift…", idle && canShift, () => _ = FitGroundControlSiteAsync());
            menu.Items[^1].ToolTipText = canShift ? "Review a shift using fitting GCPs. QC checks stay out of the fit." :
                "Run Step 1 and mark an unflagged GCP in at least two registered photos.";
            string? rematchIssue = GroundControlRematchIssue();
            Add("Rematch and optimize using GCPs…", idle && rematchIssue is null,
                () => _ = RematchGroundControlAsync());
            menu.Items[^1].ToolTipText = rematchIssue ?? "Verify the marked control geometry and run the weighted adjustment.";
            return;
        }
        if (node == workDeliverablesNode)
        {
            bool tiled = surfaceStatus?.Step2 is { } dense && PhotogrammetryDeliverables.IsTiled(dense);
            Add("Open current dense cloud in Potree…", idle && HasAppliedShift && initialRuntime is not null && CanOpenSurfaceReview(surfaceStatus?.Step2) && !tiled,
                () => _ = OpenCurrentPotreePreviewAsync());
            if (tiled)
                menu.Items[^1].ToolTipText = "This cloud uses tiles. After applying the shift, open the registered tiles from Results.";
            Add("Create registered Terrain Vision project…", idle && CanCreateTerrainVisionProject,
                () => _ = CreateTerrainVisionProjectAsync());
            if (!HasAppliedShift)
                menu.Items[^1].ToolTipText = ShiftNotice();
            Add("Project info and export history…", idle, () => _ = OpenProjectDeliveryHistoryAsync());
            return;
        }
        int stage = node == initialNode || node?.Parent == initialNode || node?.Parent?.Parent == initialNode ? 1 :
            node == denseNode || node?.Parent == denseNode ? 2 : node == productsNode || node?.Parent == productsNode ? 3 : 0;
        if (stage == 0)
            return;
        bool hasSource = idle && HasVerifiedStep1Photos();
        bool canRun = stage switch { 1 => runInitial.Enabled, 2 => runDense.Enabled, _ => runProducts.Enabled };
        bool canReview = stage switch { 1 => openInitialReview.Enabled, 2 => openDenseReview.Enabled, _ => openProductsReview.Enabled };
        Add($"Run Step {stage}", canRun, () => RunWorkflowStage(stage));
        Add($"View Step {stage} results…", canReview, () => ShowImageryResults(stage));
        if (stage == 1)
        {
            Add("Review cameras…", idle && CanReviewStep1Cameras(), () => _ = ReviewStep1CamerasAsync());
            if (surfaceStatus is { CanAcceptStep1: true, Step1.Receipt.State: OpenSfmStep1State.IncompleteRegistration })
                Add("Accept registered photos…", acceptInitial.Enabled, AcceptInitialForDense);
            if (CanFitGroundControlSite)
                Add("Fit dataset with single point shift…", idle, () => _ = FitGroundControlSiteAsync());
        }
        Add("Processing options…", hasSource, () => _ = ShowProcessingOptionsAsync(stage));
        if (stage == 1)
            Add("Alternate runtime…", idle, ChooseRuntime);
        menu.Items.Add(new ToolStripSeparator());
        Add(processImagery.Text, processImagery.Enabled, () => _ = StartAutomaticProcessingAsync());
        Add("Pause after current step", pauseAfterStep.Enabled, RequestStepBoundaryPause);
        Add("View all results…", viewImageryResults.Enabled, () => ShowImageryResults());

        void Add(string label, bool enabled, Action action)
        {
            var item = new ToolStripMenuItem(label) { Enabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
    }

    private void UpdateWorkflowNextStep(bool idle)
    {
        setupNode.Text = current is not null ? "Project setup · Saved" : "Project setup";
        intakeNode.Text = current?.RtkIntake is not null ? "Import photos · Saved" : "Import photos";
        UpdateGroundControlWorkflow();
        UpdateWorkDeliverables();
        workflowNextStep.Text = !idle ? "Follow the current operation below." :
            current is null ? "Create or open a project." :
            current.CanConfigureRtkReference ? "Next · Import RTK photos" :
            current.RtkIntake is null ? "External camera review" :
            !HasVerifiedStep1Photos() ? "Next · Verify included photos" :
            surfaceReadIssue is not null ? "Next · Verify the project and its results" :
            NextImageryStep(current);
        tooltips.SetToolTip(workflowNextStep, workflowNextStep.Text + " Right-click a step for its commands.");
    }

    private string NextImageryStep(PhotogrammetryProject project)
    {
        try
        {
            if (PlanChanged(project, 1, initialReview?.Receipt.StartedUtc))
                return "Next · Run Step 1 with saved settings";
            if (AutomaticCheckpointBlock(initialReview?.Receipt) is not null)
                return "Next · Review Step 1 results";
            if (surfaceStatus is { CanAcceptStep1: true, Step1.Receipt.State: OpenSfmStep1State.IncompleteRegistration })
                return "Next · Review registered photos for Step 2";
            if (surfaceStatus?.Step1Accepted != true &&
                initialReview?.Receipt.State is not (OpenSfmStep1State.AwaitingCheckpoints or OpenSfmStep1State.CheckpointsPassed))
                return initialRuntime is null ? "Next · Restore the bundled runtime" : "Next · Processing options or Run Step 1";
            if (PlanChanged(project, 2, surfaceStatus?.Step2?.Receipt.StartedUtc) || !CanOpenSurfaceReview(surfaceStatus?.Step2))
                return "Next · Dense options or Run Step 2";
            if (PlanChanged(project, 3, surfaceStatus?.Step3?.Receipt.StartedUtc) || !CanOpenSurfaceReview(surfaceStatus?.Step3))
                return "Next · Ortho options or Run Step 3";
            return HasAppliedShift ? "Next · Step 4 shifted deliverables" : ShiftNotice();
        }
        catch (Exception error) when (IsReviewError(error))
        {
            return "Next · Check the saved stage settings";
        }
    }

    private void RunWorkflowStage(int stage)
    {
        switch (stage)
        {
            case 1: StartInitial(); break;
            case 2: StartDense(); break;
            case 3: StartProducts(); break;
        }
    }

    private async Task<OpenSfmDenseDetailPlanning?> ReadDenseDetailForDialogAsync(PhotogrammetryProject project, CancellationToken token)
    {
        try { return await OpenSfmSurfaceSession.ReadDenseDetailPlanningAsync(project, token); }
        catch (Exception error) when (IsReviewError(error))
        {
            audit.AppendText($"\r\nDense detail estimate unavailable · {error.Message}");
            return null;
        }
    }

    private int? ConfiguredDenseImageSize(PhotogrammetryProject project)
    {
        var settings = DensePlan(project);
        int? cap = resourcePreferences?.MaximumGpuImageDimension;
        if (settings.SourceResolution is not { } resolution)
            return Math.Min(settings.MaximumImageSize, cap ?? settings.MaximumImageSize);
        int longest = project.RtkIntake?.Photos.Where(photo => photo is { Included: true, Metadata: not null })
            .Select(photo => Math.Max(photo.Metadata!.Width, photo.Metadata.Height)).DefaultIfEmpty().Max() ?? 0;
        return longest > 0 ? OpenSfmDenseSettings.SourceRelativeImageSize(resolution, longest, cap) : null;
    }

    private OpenSfmInitialRuntime? CanonicalRuntime()
    {
        if (initialRuntime is not { } runtime)
            return null;
        string build = Path.GetDirectoryName(Path.GetDirectoryName(runtime.PythonExecutable))!;
        var canonical = OpenSfmInitialRuntime.FromBuildDirectory(build, canonicalTrial: true);
        return File.Exists(canonical.EntryPoint) && File.Exists(canonical.WheelPath) &&
            Directory.Exists(canonical.CanonicalTrialPackageDirectory) ? canonical : null;
    }

    private static bool ExactCameraPositionTrialAvailable(OpenSfmInitialRuntime? canonical) => canonical is not null &&
        OpenSfmInitialRuntime.HasExactCameraPositionTrial(Path.GetDirectoryName(Path.GetDirectoryName(canonical.PythonExecutable))!);

    private Step1Plan DefaultStep1Plan() => Step1Plan.Default with
    {
        ExactCameraPositionTrial = ExactCameraPositionTrialAvailable(CanonicalRuntime()),
        CameraProfile = ExactCameraPositionTrialAvailable(CanonicalRuntime())
            ? OpenSfmCameraProfile.AutoRtkFlightBrown : OpenSfmCameraProfile.AdjustedPerspective
    };

    private OpenSfmInitialRuntime ResolveStep1Runtime(Step1Plan plan)
    {
        if (plan.UsesLegacyProcessing())
            throw new InvalidOperationException("Open Processing Options, choose Use standard processing, and save before starting a new Step 1 run.");
        if (!plan.ExactCameraPositionTrial)
            return initialRuntime ?? throw new InvalidOperationException(RuntimeSetupIssue);

        var canonical = CanonicalRuntime();
        if (canonical is null || !ExactCameraPositionTrialAvailable(canonical))
            throw new InvalidOperationException("Extract the complete portable package with the camera position-lock worker, or turn off Lock camera geolocation in Processing Options.");
        return canonical;
    }

    private sealed record Step1Plan(string? Checkpoints, OpenSfmStep1Limits Limits, OpenSfmCameraProfile CameraProfile,
        OpenSfmTiePointProfile TiePointProfile, OpenSfmPnezdCheckpoints? PnezdCheckpoints, bool UseCanonicalTrial,
        bool ExactCameraPositionTrial = false, OpenSfmFeatureResolution? FeatureResolution = null,
        FlightCalibrationSettings? CalibrationProfiles = null)
    {
        internal static Step1Plan Default { get; } = new(null, new(0.08, 0.10), OpenSfmCameraProfile.AdjustedPerspective,
            OpenSfmTiePointProfile.RtkNeighbourPairs, null, false, FeatureResolution: OpenSfmFeatureResolution.Full);

        internal bool UsesLegacyProcessing() => CameraProfile is not (OpenSfmCameraProfile.AdjustedPerspective or OpenSfmCameraProfile.AutoRtkFlightBrown) ||
            !HasStandardMatching() || UseCanonicalTrial;

        internal bool HasStandardMatching() => TiePointProfile is
            OpenSfmTiePointProfile.RtkNeighbourPairs or OpenSfmTiePointProfile.GeometricPairVerification or
            OpenSfmTiePointProfile.RtkNeighbourPairs24Features8000;
    }

    private sealed record StagePlanHeader(int Version, Guid ProjectId, int Stage, DateTimeOffset ModifiedUtc);
    private sealed record SavedStagePlan<T>(StagePlanHeader Header, T Options) where T : class;

    private static string StagePlanPath(PhotogrammetryProject project, int stage) => $"{project.Path}.step{stage}-settings.json";

    private Step1Plan? ReadStage1Plan(PhotogrammetryProject project)
    {
        var options = ReadStagePlan<Step1Plan>(project, 1)?.Options;
        if (options is not null && (options.Limits is null || !Enum.IsDefined(options.CameraProfile) || !Enum.IsDefined(options.TiePointProfile)))
            throw new InvalidDataException("The saved Step 1 settings have invalid checkpoint limits or processing profiles.");
        if (options?.FeatureResolution is { } resolution && !Enum.IsDefined(resolution))
            throw new InvalidDataException("The saved Step 1 feature image resolution is invalid.");
        if (options?.CalibrationProfiles is { } profiles &&
            (string.IsNullOrWhiteSpace(profiles.LibraryDirectory) || !Path.IsPathFullyQualified(profiles.LibraryDirectory) ||
             profiles.Choices is null || profiles.Choices.Any(choice => choice is null || choice.Key is null ||
                 string.IsNullOrWhiteSpace(choice.Flight) || string.IsNullOrWhiteSpace(choice.RevisionId)) ||
             profiles.Choices.Select(choice => (choice.Flight, choice.Key)).Distinct().Count() != profiles.Choices.Length))
            throw new InvalidDataException("The saved Step 1 calibration assignments contain an invalid library location or flight identity.");
        return options;
    }
    private static OpenSfmFeatureResolution FeatureResolutionFor(Step1Plan plan) =>
        plan.FeatureResolution ?? OpenSfmFeatureResolution.Full;
    private OpenSfmDenseSettings? ReadStage2Plan(PhotogrammetryProject project)
    {
        var options = ReadStagePlan<OpenSfmDenseSettings>(project, 2)?.Options;
        if (options?.SourceResolution is { } resolution && !Enum.IsDefined(resolution))
            throw new InvalidDataException("The saved Step 2 depth preset is invalid.");
        return options;
    }
    private OpenSfmDenseSettings DensePlan(PhotogrammetryProject project) => ReadStage2Plan(project) ??
        new OpenSfmDenseSettings(OpenSfmDenseDetailPlanning.DefaultImageSize, MatchOrthoTarget: true,
            SourceResolution: OpenSfmDenseResolution.Moderate);
    private OpenSfmProductSettings? ReadStage3Plan(PhotogrammetryProject project) => ReadStagePlan<OpenSfmProductSettings>(project, 3)?.Options;

    private DateTimeOffset? StagePlanModifiedUtc(PhotogrammetryProject project, int stage) => stage switch
    {
        1 => ReadStagePlan<Step1Plan>(project, 1)?.Header.ModifiedUtc,
        2 => ReadStagePlan<OpenSfmDenseSettings>(project, 2)?.Header.ModifiedUtc,
        3 => ReadStagePlan<OpenSfmProductSettings>(project, 3)?.Header.ModifiedUtc,
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    private static SavedStagePlan<T>? ReadStagePlan<T>(PhotogrammetryProject project, int stage) where T : class
    {
        string path = StagePlanPath(project, stage);
        if (!File.Exists(path))
            return null;
        using var input = File.OpenRead(path);
        if (input.Length > (stage == 1 ? 4 * 1024 * 1024 : 64 * 1024))
            throw new InvalidDataException($"Step {stage} settings are larger than expected.");
        var stored = JsonSerializer.Deserialize<SavedStagePlan<T>>(input, WorkflowJson);
        if (stored is not { Header: { Version: 1 } header, Options: not null } || header.ProjectId != project.Id ||
            header.Stage != stage || header.ModifiedUtc == default)
            throw new InvalidDataException($"Step {stage} settings do not match this project.");
        return stored;
    }

    private static void SaveStagePlan<T>(PhotogrammetryProject project, int stage, T options) where T : class
    {
        if (EqualityComparer<T>.Default.Equals(ReadStagePlan<T>(project, stage)?.Options, options))
            return;
        string path = StagePlanPath(project, stage);
        string staging = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, new SavedStagePlan<T>(new(1, project.Id, stage, DateTimeOffset.UtcNow), options), WorkflowJson);
            File.Move(staging, path, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }
}
