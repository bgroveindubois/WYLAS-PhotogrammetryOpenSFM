using System.Globalization;
using Wylas.Gnss.Core.Drone;
using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow : Form
{
    private string WindowName => standalone ? "WYLAS Photogrammetry" : "WYLAS Photogrammetry Suite";
    private const string ProjectFilter = "WYLAS photogrammetry project|*.pwylas";
    private const string NoCoordinates = "No coordinate profile declared. Review shows image names and dimensions.";

    private readonly ToolTip tooltips = new() { AutoPopDelay = 12000, ShowAlways = true };
    private readonly TabControl ribbon = new()
    {
        Dock = DockStyle.Fill, Padding = new(12, 5), Margin = Padding.Empty, AccessibleName = "Photogrammetry command ribbon"
    };
    private readonly DataGridView cameras = DesktopTheme.ReadOnlyGrid("Calibrated camera images");
    private readonly TextBox audit = DesktopTheme.ReadOnlyText("Source and coordinate audit");
    private readonly TextBox stageDetail = DesktopTheme.ReadOnlyText("Selected workflow step requirements");
    private readonly TabControl imageryViews = new() { Dock = DockStyle.Fill, AccessibleName = "Imagery project views" };
    private readonly TabPage flightMapView = new("Flight map");
    private readonly TabPage inventoryView = new("Camera inventory");
    private readonly Label status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label projectReferenceStatus = new()
    {
        Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
        AccessibleName = "Saved project coordinate system", ForeColor = DesktopTheme.SecondaryText
    };
    private readonly Button create;
    private readonly Button calibrationReview;
    private readonly Button open;
    private readonly Button verify;
    private readonly Button cancel;
    private readonly Button setProjectReference;
    private readonly Button importRtkPhotos;
    private readonly Button importGroundPoints;
    private readonly Button cameraCalibrationLibrary;
    private readonly Button showGroundControl;
    private readonly Button fitGroundControl;
    private readonly Button rematchGroundControl;
    private readonly Button reviewStageTools;
    private readonly Button deliveryHistory;
    private readonly Button processImagery;
    private readonly Button pauseAfterStep = new() { Text = "Pause after step", AutoSize = true, Enabled = false, Visible = false };
    private readonly Button viewImageryResults;
    private readonly Button processingOptions;
    private readonly Button openDeliverables;
    private PhotogrammetryProject? current;
    private IReadOnlyList<Pix4dCameraImage> images = [];
    private IReadOnlyList<RtkIntakePhoto> rtkPhotos = [];
    private IReadOnlyDictionary<RtkIntakePhoto, RtkSourceAudit> rtkAudits = new Dictionary<RtkIntakePhoto, RtkSourceAudit>();
    private CancellationTokenSource? operation;
    private bool closeAfterOperation;
    private bool smokeMode;
    private readonly bool rtkWorkspace;
    private readonly bool standalone;

    internal bool IsWorkspaceBusy => operation is not null;
    internal string? OpenProjectPath => current?.Path;

    public PhotogrammetryProjectWindow(bool rtkWorkspace = false, bool standalone = false)
    {
        this.rtkWorkspace = rtkWorkspace;
        this.standalone = standalone;
        Text = WindowName;
        Icon = DesktopBranding.WindowIcon;
        StartPosition = FormStartPosition.CenterParent;
        Size = new(1160, 750);
        MinimumSize = new(850, 580);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = DesktopTheme.UiFont;
        ForeColor = DesktopTheme.TextColor;
        BackColor = Color.White;

        var project = RibbonPage("Project");
        var files = RibbonGroup(project, "Project file");
        create = RibbonCommand(files, "New project", rtkWorkspace
            ? "Select the project grid, height units and geoid, then save the project. Ctrl+N."
            : "Start a new RTK photo project. Ctrl+N.", StartNewProject);
        open = RibbonCommand(files, "Open project", "Open and verify a .PWYLAS project. Ctrl+O.", BrowseProject);
        var save = RibbonCommand(files, "Save project", "Verify the saved project settings and source references. Ctrl+S.",
            () => _ = ConfirmProjectSaveAsync());
        save.Enabled = CanConfirmProjectSave;
        ProjectSaveAvailabilityChanged += (_, _) => save.Enabled = CanConfirmProjectSave;
        var reference = RibbonGroup(project, "Reference and sources");
        setProjectReference = RibbonCommand(reference, "Project reference…", "Change the saved delivery reference before importing photos.", EditRtkProjectReference);
        verify = RibbonCommand(reference, "Verify sources", "Check fingerprints and metadata of the project's accepted sources.", VerifySource);

        var import = RibbonPage("Import");
        var photoInputs = RibbonGroup(import, "Flight inputs");
        importRtkPhotos = RibbonCommand(photoInputs, "Import RTK photos…", "Review original photos using a separately declared image reference.",
            () => StartImportRtkPhotos());
        calibrationReview = RibbonCommand(photoInputs, "External camera review…", "Reference a PIX4Dmapper calibration export for comparison.", StartCreate);
        var surveyInputs = RibbonGroup(import, "Survey control");
        importGroundPoints = RibbonCommand(surveyInputs, "Import PNEZD / GCPs…", "Import PNEZD CSV ground control in the saved project grid and height reference.",
            ImportGroundControl);

        var processing = RibbonPage("Processing");
        var options = RibbonGroup(processing, "Settings");
        processingOptions = RibbonCommand(options, "Processing options…", "Review camera, dense detail, raster, export and workstation settings.",
            () => _ = ShowProcessingOptionsAsync());
        cameraCalibrationLibrary = RibbonCommand(options, "Camera calibration library…",
            "Review saved lens profiles and set the revision used by each flight.", () => _ = OpenCameraCalibrationLibraryAsync());
        var stages = RibbonGroup(processing, "Individual steps");
        runInitial = RibbonCommand(stages, "Run Step 1", "Calibrate the cameras from the saved settings and verified photos.", StartInitial);
        runDense = RibbonCommand(stages, "Run Step 2", "Build dense geometry from the accepted Step 1 run.", StartDense);
        runProducts = RibbonCommand(stages, "Run Step 3", "Build the DSM and orthomosaic from the accepted dense run.", StartProducts);
        var guided = RibbonGroup(processing, "Guided workflow");
        processImagery = RibbonCommand(guided, "Run Steps 1–3", "Process the next eligible stages using the saved settings.",
            () => _ = StartAutomaticProcessingAsync());
        processImagery.BackColor = Color.FromArgb(226, 244, 241);

        var control = RibbonPage("Ground Control");
        var marks = RibbonGroup(control, "Photo marks");
        showGroundControl = RibbonCommand(marks, "Tag or review GCPs", "Show the ground control points on the flight map to tag their photos.", ShowGroundControlWorkflow);
        var adjustment = RibbonGroup(control, "Adjustment");
        fitGroundControl = RibbonCommand(adjustment, "Preview single point shift…", "Review a site shift using fitting GCPs. QC points stay out of the fit.",
            () => _ = FitGroundControlSiteAsync());
        rematchGroundControl = RibbonCommand(adjustment, "Rematch and optimize…", "Run the weighted camera adjustment using the marked fitting GCPs.",
            () => _ = RematchGroundControlAsync());

        var results = RibbonPage("Results");
        var reviews = RibbonGroup(results, "Reports and review");
        viewImageryResults = RibbonCommand(reviews, "View results", "Open the current stage reviews, PDFs and produced files.", () => ShowImageryResults());
        var reviewMenu = new ContextMenuStrip { ShowItemToolTips = true };
        openInitialReview = ReviewCommand("Open Step 1 report", OpenInitialReview);
        openTerrainVision = ReviewCommand("Open Terrain Vision files", () => _ = OpenTerrainVisionAsync());
        acceptInitial = ReviewCommand("Accept Step 1 for dense review", AcceptInitialForDense);
        reviewMenu.Items.Add(new ToolStripSeparator());
        openDenseReview = ReviewCommand("Open Step 2 report", () => OpenSurfaceReview(2));
        openDenseHistory = ReviewCommand("Open Step 2 run history", () => OpenSurfaceHistory(2));
        acceptDense = ReviewCommand("Accept Step 2 for raster review", AcceptDenseForRasters);
        reviewMenu.Items.Add(new ToolStripSeparator());
        openProductsReview = ReviewCommand("Open Step 3 report", () => OpenSurfaceReview(3));
        openProductsHistory = ReviewCommand("Open Step 3 run history", () => OpenSurfaceHistory(3));
        reviewStageTools = RibbonCommand(reviews, "Stage review tools ▾", "Find stage reports, input acceptance, run history and Terrain Vision camera files.");
        reviewStageTools.Click += (_, _) => reviewMenu.Show(reviewStageTools, new Point(0, reviewStageTools.Height));
        reviewStageTools.Disposed += (_, _) => reviewMenu.Dispose();
        var delivery = RibbonGroup(results, "Deliverables");
        openDeliverables = RibbonCommand(delivery, "Open deliverables", "Open the project deliverable files and tile folders.", () => _ = OpenDeliverablesAsync());
        deliveryHistory = RibbonCommand(delivery, "Project info and export history…", "Browse, review and export a stored product version.",
            () => _ = OpenProjectDeliveryHistoryAsync());
        cancel = new Button { Text = "Cancel operation", AutoSize = true, Visible = false };

        ToolStripMenuItem ReviewCommand(string label, Action action)
        {
            var item = new ToolStripMenuItem(label);
            item.Click += (_, _) => action();
            reviewMenu.Items.Add(item);
            return item;
        }

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new(8) };
        layout.RowStyles.Add(new(SizeType.Absolute, 138));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.Absolute, 32));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Absolute, 25));
        layout.Controls.Add(ribbon, 0, 0);
        layout.Controls.Add(BuildWorkspace(), 0, 1);
        layout.Controls.Add(BuildRunStatus(), 0, 2);
        layout.Controls.Add(BuildProcessingProgress(), 0, 3);
        layout.Controls.Add(projectReferenceStatus, 0, 4);
        Controls.Add(layout);
        FormClosing += (_, e) =>
        {
            if (operation is null)
                return;
            e.Cancel = true;
            closeAfterOperation = true;
            operation.Cancel();
        };
        FindLocalRuntime();
        UpdateCommands();
        status.Text = LoadResourcePreferences() ?? "Create or open a photogrammetry project.";
        projectReferenceStatus.Text = "Project reference: choose a grid and height reference when creating an RTK project.";
        if (standalone)
        {
            AllowDrop = true;
            DragEnter += (_, args) => args.Effect = DropProjectPath(args.Data) is not null && !IsWorkspaceBusy ? DragDropEffects.Copy : DragDropEffects.None;
            DragDrop += async (_, args) =>
            {
                if (!IsWorkspaceBusy && DropProjectPath(args.Data) is { } path)
                    await OpenFromPathAsync(path);
            };
        }
    }

    private static string? DropProjectPath(IDataObject? source) => source?.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths &&
        Path.GetExtension(paths[0]).Equals(PhotogrammetryProjectLayout.ProjectExtension, StringComparison.OrdinalIgnoreCase) ? paths[0] : null;

    private Control BuildRunStatus()
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        row.ColumnStyles.Add(new(SizeType.Percent, 100));
        row.ColumnStyles.Add(new(SizeType.AutoSize));
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        foreach (var button in new[] { pauseAfterStep, cancel })
        {
            button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            button.Margin = new(3, 0, 3, 0);
            actions.Controls.Add(button);
        }
        pauseAfterStep.Click += (_, _) => RequestStepBoundaryPause();
        tooltips.SetToolTip(pauseAfterStep, "Finish and save the running step, then stop before the next one begins.");
        cancel.Click += (_, _) => operation?.Cancel();
        tooltips.SetToolTip(cancel, "Stop the current operation. Saved reviews and verified checkpoints remain available.");
        row.Controls.Add(status, 0, 0);
        row.Controls.Add(actions, 1, 0);
        return row;
    }

    private Control BuildWorkspace()
    {
        var split = new SplitContainer { Dock = DockStyle.Fill, Size = new(1100, 540), SplitterDistance = 270,
            Panel1MinSize = 225, Panel2MinSize = 425, FixedPanel = FixedPanel.Panel1 };
        var workflow = new TreeView { Dock = DockStyle.Fill, HideSelection = false, ShowNodeToolTips = true, AccessibleName = "Project workflow" };
        setupNode.Tag = "Create or open a project and choose its coordinate system, units and height reference.";
        workflow.Nodes.Add(setupNode);
        intakeNode.Tag = "Set the project reference and save the project. Then import original DJI photos using their declared image reference.";
        workflow.Nodes.Add(intakeNode);
        optionsNode.Tag = "Review and save camera settings, dense detail, raster resolution and workstation limits before running.";
        workflow.Nodes.Add(optionsNode);
        workflow.Nodes.Add(initialNode);
        InitializeStep1WorkflowStages();
        workflow.Nodes.AddRange([denseNode, productsNode]);
        InitializeSurfaceWorkflowStages();
        workflow.AfterSelect += (_, e) => stageDetail.Text = e.Node?.Tag as string;
        ConfigureWorkflowMenu(workflow);
        workflow.SelectedNode = setupNode;
        stageDetail.WordWrap = true;
        var explorer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new(3) };
        explorer.RowStyles.Add(new(SizeType.Absolute, 28));
        explorer.RowStyles.Add(new(SizeType.Absolute, 24));
        explorer.RowStyles.Add(new(SizeType.Percent, 100));
        explorer.RowStyles.Add(new(SizeType.Absolute, 98));
        explorer.Controls.Add(DesktopTheme.PaneHeading("Project workflow"), 0, 0);
        explorer.Controls.Add(workflowNextStep, 0, 1);
        explorer.Controls.Add(workflow, 0, 2);
        explorer.Controls.Add(stageDetail, 0, 3);
        split.Panel1.Controls.Add(explorer);

        cameras.VirtualMode = true;
        cameras.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        var name = DesktopTheme.Column("Image", 280);
        cameras.Columns.AddRange(name, DesktopTheme.Column("Width (px)", 90, true), DesktopTheme.Column("Height (px)", 90, true),
            DesktopTheme.Column("Intake decision", 140), DesktopTheme.Column("Flight", 112),
            DesktopTheme.Column("Camera model", 130), DesktopTheme.Column("Exposure UTC", 174),
            DesktopTheme.Column("Longitude (°)", 127, true), DesktopTheme.Column("Latitude (°)", 114, true),
            DesktopTheme.Column("Ellipsoid h (m)", 115, true), DesktopTheme.Column("H σ (m)", 90, true),
            DesktopTheme.Column("Up σ (m)", 90, true), DesktopTheme.Column("Source or exclusion", 430),
            DesktopTheme.Column("Project Easting", 135, true), DesktopTheme.Column("Project Northing", 135, true),
            DesktopTheme.Column("Project Height", 125, true));
        ToggleRtkColumns(false);
        cameras.CellValueNeeded += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.RowIndex < rtkPhotos.Count)
            {
                e.Value = RtkCell(rtkPhotos[e.RowIndex], e.ColumnIndex);
                return;
            }
            if (e.RowIndex < 0 || e.RowIndex >= images.Count)
                return;
            var image = images[e.RowIndex];
            e.Value = e.ColumnIndex switch { 0 => image.ImageName, 1 => image.Width, _ => image.Height };
        };
        var inventory = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new(3) };
        inventory.RowStyles.Add(new(SizeType.Percent, 100));
        inventory.RowStyles.Add(new(SizeType.Absolute, 28));
        inventory.RowStyles.Add(new(SizeType.Percent, 36));
        inventory.Controls.Add(cameras, 0, 0);
        inventory.Controls.Add(DesktopTheme.PaneHeading("Source audit"), 0, 1);
        inventory.Controls.Add(audit, 0, 2);
        inventoryView.Controls.Add(inventory);
        flightMapView.Controls.Add(BuildFlightMap());
        imageryViews.TabPages.AddRange([flightMapView, inventoryView]);
        imageryViews.SelectedTab = inventoryView;

        var content = new Panel { Dock = DockStyle.Fill, Padding = new(5, 3, 3, 3) };
        content.Controls.Add(imageryViews);
        split.Panel2.Controls.Add(content);
        return split;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (operation is null)
        {
            switch (key)
            {
                case Keys.Control | Keys.N: StartNewProject(); return true;
                case Keys.Control | Keys.O: BrowseProject(); return true;
                case Keys.Control | Keys.S when CanConfirmProjectSave: _ = ConfirmProjectSaveAsync(); return true;
            }
        }
        return base.ProcessCmdKey(ref msg, key);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            operation?.Cancel();
            tooltips.Dispose();
        }
        base.Dispose(disposing);
    }

    private void StartCreate()
    {
        using var setup = new CreateDialog();
        if (setup.ShowDialog(this) != DialogResult.OK || setup.ProjectLayout is not { } layout)
            return;
        string cameraPath = setup.CameraPath;
        string? profilePath = setup.CoordinateProfilePath;
        _ = RunAsync("Creating calibration review project…", async token =>
        {
            ProjectCoordinateSettings? reference = null;
            if (profilePath is not null)
            {
                reference = await Task.Run(() =>
                {
                    using var input = File.OpenRead(profilePath);
                    return ProjectCoordinateProfile.ReadFrom(input);
                }, token);
            }
            var project = await PhotogrammetryProject.CreateAsync(layout, cameraPath, reference, token);
            await ReviewAsync(project, token);
        });
    }

    private void StartNewProject()
    {
        if (IsWorkspaceBusy)
            return;
        StartRtkProject();
    }

    internal void BrowseProject()
    {
        if (IsWorkspaceBusy)
            return;
        using var dialog = new OpenFileDialog { Filter = ProjectFilter, Title = "Open photogrammetry project" };
        if (dialog.ShowDialog(TopLevelControl ?? this) == DialogResult.OK)
            _ = OpenFromPathAsync(dialog.FileName);
    }

    internal Task OpenFromPathAsync(string path) => RunAsync("Opening photogrammetry project…", async token =>
    {
        var project = await PhotogrammetryProject.OpenAsync(path, token);
        await ReviewAsync(project, token);
    });

    private void VerifySource()
    {
        if (current is { } project)
            _ = RunAsync("Verifying source files…", token => ReviewAsync(project, token));
    }

    private async Task ReviewAsync(PhotogrammetryProject project, CancellationToken token)
    {
        bool selectFlightMap = project.RtkIntake is not null && (current?.Id != project.Id || current.RtkIntake is null);
        if (current?.Id != project.Id)
            ClearFlightMap();
        current = project;
        SetFlightMapProject(project.Id);
        ResetSurfaceMap();
        initialReview = null;
        ResetProductReviews();
        Text = $"{project.Name} • {WindowName}";
        await ShowProjectReferenceAsync(project, token);
        await RestoreGroundControlAsync(project, token);
        if (project.RtkIntake is { } rtk)
        {
            if (selectFlightMap)
                imageryViews.SelectedTab = flightMapView;
            await ReviewRtkAsync(project, rtk, token);
            return;
        }
        ShowImages([]);
        if (project.IsRtkProject)
        {
            if (groundControl?.Points.Count > 0)
            {
                imageryViews.SelectedTab = flightMapView;
                FitFlightMapIfNeeded();
            }
            status.Text = "RTK project saved. Choose Import RTK photos to add the original JPEGs.";
            audit.Lines = [project.Path, projectReferenceStatus.Text, status.Text];
            return;
        }
        ShowAudit("Verifying source…");
        try
        {
            var verified = await project.InspectSourceAsync(token);
            ShowImages(verified);
            status.Text = $"Verified source · {verified.Count:N0} camera records";
            ShowAudit(status.Text);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ShowAudit("Source verification cancelled.");
            throw;
        }
        catch (Exception error) when (IsReviewError(error))
        {
            ShowAudit($"Source could not be verified. {error.Message}");
            throw;
        }
    }

    private void ShowImages(IReadOnlyList<Pix4dCameraImage> source)
    {
        imageryViews.SelectedTab = inventoryView;
        ClearFlightMap();
        rtkPhotos = [];
        rtkNormalization = null;
        gridCameraPositions = null;
        ToggleRtkColumns(false);
        images = source;
        cameras.RowCount = source.Count;
        cameras.Invalidate();
    }

    private void ToggleRtkColumns(bool visible)
    {
        for (int i = 3; i < cameras.Columns.Count; i++)
            cameras.Columns[i].Visible = visible && (i < 13 || gridCameraPositions is not null);
        cameras.Columns[0].AutoSizeMode = visible ? DataGridViewAutoSizeColumnMode.None : DataGridViewAutoSizeColumnMode.Fill;
    }

    private async Task ReviewRtkAsync(PhotogrammetryProject project, RtkPhotoIntake intake, CancellationToken token)
    {
        images = [];
        rtkPhotos = intake.Photos;
        rtkNormalization = null;
        gridCameraPositions = null;
        rtkAudits = new Dictionary<RtkIntakePhoto, RtkSourceAudit>();
        var (xyUnit, zUnit) = RtkComparisonUnits;
        string xy = PhotoUnits.UnitLabel(xyUnit);
        string z = PhotoUnits.UnitLabel(zUnit);
        cameras.Columns[9].HeaderText = $"Ellipsoid h ({z})";
        cameras.Columns[9].ToolTipText = "Normalized ellipsoid height in project Z units. Project Height uses the saved delivery height reference.";
        cameras.Columns[10].HeaderText = $"H σ ({xy})";
        cameras.Columns[11].HeaderText = $"Up σ ({z})";
        for (int column = 9; column <= 11; column++)
            cameras.Columns[column].DefaultCellStyle.Format = "0.######";
        ToggleRtkColumns(true);
        cameras.RowCount = rtkPhotos.Count;
        cameras.Invalidate();
        var criteria = intake.Criteria;
        audit.Lines =
        [
            project.Path,
            $"Image import reference · {criteria.CoordinateDescription}",
            projectReferenceStatus.Text,
            $"Photo position · {criteria.PositionSourceDescription} · DJI XMP RTK uncertainty",
            $"Coordinate epoch · {criteria.CoordinateEpoch?.ToString(CultureInfo.InvariantCulture) ?? "Undeclared"}",
            $"Source declaration evidence · {criteria.CoordinateEvidence}",
            $"Maximum reported σ · H {LengthIn(criteria.MaximumHorizontalSigmaMetres, xyUnit):0.#########} {xy} · Up {LengthIn(criteria.MaximumVerticalSigmaMetres, zUnit):0.#########} {z}",
            "Source verification in progress…"
        ];
        var results = await project.AuditRtkSourcesAsync(token);
        rtkAudits = results.ToDictionary(result => result.Photo);
        RefreshFlightMap();
        int verified = results.Count(row => row.Issue is null);
        int excluded = intake.Photos.Count - results.Count;
        status.Text = $"Verified {verified:N0} of {results.Count:N0} included · {excluded:N0} excluded";
        audit.Lines = [.. audit.Lines.SkipLast(1), status.Text];
        await ShowImportedCameraCoordinatesAsync(project, intake, token);
        initialReview = await OpenSfmStep1Session.LatestAsync(project, token);
        if (verified != results.Count && initialReview is { } prior)
            initialReview = prior with { Receipt = prior.Receipt with
            {
                State = OpenSfmStep1State.Stale, Issue = "One or more included source photos differ or are unavailable."
            } };
        await RefreshProductReviewsAsync(project, token);
        RestoreStep1MapReview();
        if (HasVerifiedStep1Photos() && surfaceStatus?.Step1 is null)
            status.Text += " · Right-click Step 1 or choose Run Steps 1–3.";
        cameras.Invalidate();
    }

    private static string SurfaceOutputDescription(PhotogrammetryOutputReference? reference)
    {
        if (reference is null)
            return "Automatic local UTM or Step 2 projection · Ellipsoid height (m)";
        string horizontal = reference.HorizontalEpsg is int epsg ? $"EPSG:{epsg} grid" : "Automatic local UTM grid";
        string height = reference.Geoid == ProjectGeoid.Geoid18Navd88 ? "NAVD88 / GEOID18 CONUS" : "Ellipsoid height";
        return $"{horizontal} · {height} ({PhotoUnits.UnitLabel(reference.HeightUnit)})";
    }

    private object? RtkCell(RtkIntakePhoto photo, int column)
    {
        var metadata = photo.Metadata;
        var source = metadata is null ? null : current?.RtkIntake?.Criteria.SourcePosition(metadata);
        rtkAudits.TryGetValue(photo, out var evidence);
        bool verified = evidence is { Issue: null };
        var position = verified ? rtkNormalization?.Positions.GetValueOrDefault(photo.ImageName) : null;
        var grid = verified ? gridCameraPositions?.Positions.GetValueOrDefault(photo.ImageName) : null;
        var (xyUnit, zUnit) = RtkComparisonUnits;
        return column switch
        {
            0 => photo.ImageName,
            1 => metadata?.Width,
            2 => metadata?.Height,
            3 => !photo.Included ? $"Excluded · {metadata?.Fix.ToString() ?? "Unreadable"}" :
                evidence is null ? "Awaiting verification" : evidence.Issue is null ? "Verified · Fixed" : "Source unavailable",
            4 => photo.Flight,
            5 => metadata?.CameraModel,
            6 => metadata?.CaptureUtc?.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
            7 => source?.LongitudeDegrees,
            8 => source?.LatitudeDegrees,
            9 => position is { } normalized ? LengthIn(normalized.EllipsoidHeightMetres, zUnit) : null,
            10 => metadata?.EastSigmaMetres is double east && metadata.NorthSigmaMetres is double north
                ? LengthIn(Math.Sqrt(east * east + north * north), xyUnit) : null,
            11 => metadata?.UpSigmaMetres is double up ? LengthIn(up, zUnit) : null,
            12 => photo.Included ? evidence?.Issue ?? evidence?.VerifiedPath : string.Join(" ", photo.Issues),
            13 => grid?.Easting,
            14 => grid?.Northing,
            15 => grid?.Height,
            _ => null
        };
    }

    private (LinearUnit Xy, LinearUnit Z) RtkComparisonUnits =>
        (activeProjectGrid?.NativeUnit ?? LinearUnit.Meter, current?.OutputReference?.HeightUnit ?? LinearUnit.Meter);

    private static double LengthIn(double metres, LinearUnit unit) =>
        metres / (double)CoordinateUnits.Convert(1m, unit, LinearUnit.Meter);

    private void ShowAudit(string result)
    {
        if (current is not { CameraSource: { } source } project)
            return;
        var lines = new List<string>
        {
            result,
            $"Project         {project.Path}",
            $"Absolute source {source.AbsolutePath}",
            $"Relative source {source.RelativePath ?? "Unavailable"}",
            $"Stored source   {source.ByteLength:N0} bytes · {source.LastWriteUtc:u}",
            $"Stored SHA-256  {source.Sha256}"
        };
        if (project.Coordinates is not { } coordinates)
            lines.Add(NoCoordinates);
        else
        {
            lines.Add($"Coordinate profile {coordinates.ProjectName} (declaration only)");
            if (coordinates.Grid is { } grid)
                lines.Add($"Grid           {FormatReference(grid.Reference)} · XY {grid.HorizontalUnit} · Z {grid.HeightUnit}");
            if (coordinates.Global is { } global)
                lines.Add($"Global         {FormatReference(global.Reference)} · {global.AngleFormat} · Z {global.HeightUnit}");
            lines.Add("The profile is stored separately from the camera export.");
        }
        audit.Lines = [.. lines];
    }

    private static string FormatReference(CoordinateReference reference) =>
        $"{reference.Crs} · {reference.Datum} · Epoch {reference.CoordinateEpoch?.ToString(CultureInfo.InvariantCulture) ?? "Unknown"} · " +
        $"{reference.VerticalReference ?? reference.HeightType.ToString()}";

    private async Task RunAsync(string pending, Func<CancellationToken, Task> action)
    {
        if (operation is not null)
            return;
        EndStep1Progress();
        surfaceProgressRow.Visible = false;
        using var token = new CancellationTokenSource();
        operation = token;
        status.Text = pending;
        UpdateCommands();
        try
        {
            await action(token.Token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            status.Text = "Operation cancelled.";
        }
        catch (Exception error) when (IsReviewError(error))
        {
            status.Text = error.Message;
            if (smokeMode)
                throw;
            if (!closeAfterOperation)
                MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            operation = null;
            FinishStep1Progress();
            UpdateCommands();
            if (closeAfterOperation)
                Close();
        }
    }

    private void UpdateCommands()
    {
        bool idle = operation is null;
        create.Enabled = open.Enabled = calibrationReview.Enabled = idle;
        importRtkPhotos.Enabled = idle && current?.CanConfigureRtkReference == true;
        setProjectReference.Enabled = importRtkPhotos.Enabled && groundControl?.Sources.Count is not > 0 && groundControlIssue is null;
        importGroundPoints.Enabled = CanImportGroundControl;
        processingOptions.Enabled = idle;
        cameraCalibrationLibrary.Enabled = idle && current?.RtkIntake is not null;
        verify.Enabled = idle && current is not null;
        cancel.Enabled = cancel.Visible = !idle;
        UpdateProductCommands(idle);
        UpdateInitialCommands(idle);
        UpdateWorkflowNextStep(idle);
        var automatic = AutomaticProcessingState(idle);
        processImagery.Text = CanContinueImagery ? "Continue processing" : "Run Steps 1–3";
        processImagery.Enabled = automatic.Enabled;
        tooltips.SetToolTip(processImagery, automatic.Message);
        viewImageryResults.Enabled = idle && current?.RtkIntake is not null &&
            (initialReview is not null || surfaceStatus is { Step2: not null } or { Step3: not null });
        reviewStageTools.Enabled = viewImageryResults.Enabled;
        deliveryHistory.Enabled = idle && current?.RtkIntake is not null;
        openDeliverables.Enabled = idle && current is { RtkIntake: not null } project &&
            (CanOpenSurfaceReview(surfaceStatus?.Step2) || CanOpenSurfaceReview(surfaceStatus?.Step3) ||
             groundControl?.SiteRegistration?.MatchesStep1(initialReview) == true ||
             Directory.Exists(PhotogrammetryDeliverables.DirectoryFor(project)));
        ProjectSaveAvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    private static bool IsReviewError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or System.Text.Json.JsonException or TimeoutException or System.ComponentModel.Win32Exception;

    private TableLayoutPanel RibbonPage(string label)
    {
        var page = new TabPage(label) { BackColor = DesktopTheme.PanelColor, Padding = new(5, 4, 5, 3) };
        var groups = new TableLayoutPanel { Dock = DockStyle.Left, RowCount = 1, GrowStyle = TableLayoutPanelGrowStyle.AddColumns };
        groups.RowStyles.Add(new(SizeType.Percent, 100));
        page.Controls.Add(groups);
        ribbon.TabPages.Add(page);
        page.ClientSizeChanged += (_, _) => SizeRibbonPage(groups, page);
        return groups;
    }

    private static void SizeRibbonPage(TableLayoutPanel groups, TabPage page)
    {
        int preferred = page.LogicalToDeviceUnits(216) * Math.Max(1, groups.ColumnCount);
        groups.Width = Math.Min(preferred, Math.Max(0, page.ClientSize.Width - page.Padding.Horizontal));
    }

    private static TableLayoutPanel RibbonGroup(TableLayoutPanel page, string label)
    {
        var group = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, AccessibleName = label,
            Margin = new(1, 0, 5, 0), Padding = new(5, 0, 5, 0), BackColor = Color.FromArgb(235, 242, 247)
        };
        group.ColumnStyles.Add(new(SizeType.Percent, 100));
        group.RowStyles.Add(new(SizeType.Percent, 100));
        group.RowStyles.Add(new(SizeType.AutoSize));
        var buttons = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty,
            GrowStyle = TableLayoutPanelGrowStyle.FixedSize
        };
        buttons.ColumnStyles.Add(new(SizeType.Percent, 100));
        for (int row = 0; row < buttons.RowCount; row++)
            buttons.RowStyles.Add(new(SizeType.Percent, 1));
        group.Controls.Add(buttons, 0, 0);
        group.Controls.Add(new Label
        {
            Text = label, AutoSize = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = DesktopTheme.SecondaryText, Margin = new(0, 1, 0, 1)
        }, 0, 1);
        int column = page.ColumnCount++;
        page.ColumnStyles.Add(new(SizeType.Percent, 1));
        page.Controls.Add(group, column, 0);
        if (page.Parent is TabPage tab)
            SizeRibbonPage(page, tab);
        return buttons;
    }

    private Button RibbonCommand(TableLayoutPanel group, string label, string help, Action? action = null)
    {
        var button = new Button
        {
            Text = label, AccessibleName = label, AccessibleDescription = help, Dock = DockStyle.Fill,
            Margin = new(0, 1, 0, 1), Padding = new(5, 0, 0, 0), TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true, FlatStyle = FlatStyle.Flat, ForeColor = DesktopTheme.TextColor,
            BackColor = Color.White, UseVisualStyleBackColor = false
        };
        button.FlatAppearance.BorderColor = DesktopTheme.RuleColor;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(229, 244, 243);
        tooltips.SetToolTip(button, help);
        if (action is not null)
            button.Click += (_, _) => action();
        group.Controls.Add(button, 0, group.Controls.Count);
        return button;
    }

    internal async Task<bool> RunSmokeAsync(string cameraPath, string outputDirectory, int expectedCount)
    {
        smokeMode = true;
        string output = Directory.CreateDirectory(outputDirectory).FullName;
        var layout = PhotogrammetryProjectLayout.Resolve(output, "Calibration Review Smoke", output);
        var created = await PhotogrammetryProject.CreateAsync(layout, cameraPath);
        await OpenFromPathAsync(created.Path);
        if (!IsHandleCreated || current?.Id != created.Id || cameras.RowCount != expectedCount ||
            !verify.Enabled || !audit.Text.Contains(NoCoordinates, StringComparison.Ordinal))
            return false;
        await ReviewAsync(current!, CancellationToken.None);
        return cameras.RowCount == expectedCount && images.All(image => image.Width > 0 && image.Height > 0);
    }

    internal async Task<bool> RunRtkSmokeAsync(string sourceList, string outputDirectory, int expectedIncluded,
        RtkPhotoCoordinateReference reference = RtkPhotoCoordinateReference.Wgs84)
    {
        smokeMode = true;
        using var wizard = new RtkPhotoIntakeDialog();
        string output = Directory.CreateDirectory(outputDirectory).FullName;
        var layout = PhotogrammetryProjectLayout.Resolve(output, "RTK Intake Smoke", output);
        var paths = (await File.ReadAllLinesAsync(sourceList)).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        const string declaration = "Smoke test declaration using original Matrice 4E training photos";
        var positions = RtkPhotoIntakeDialog.DefaultPositionSourceFor(reference);
        await wizard.LoadSmokeFixtureAsync(layout, paths, new(0.050, 0.100, declaration, null, reference, positions));
        if (wizard.Intake is not { } strict || strict.Photos.Any(photo => photo.Included) || wizard.CanCreate)
            return false;
        await wizard.LoadSmokeFixtureAsync(layout, paths, new(0.130, 0.170, declaration, null, reference, positions));
        var intake = wizard.Intake;
        if (intake is null || wizard.CanCreate)
            return false;
        if (intake.Photos.Count != paths.Length || intake.Photos.Count(photo => photo.Included) != expectedIncluded)
        {
            Console.Error.WriteLine($"Expected {expectedIncluded} included; review included {intake.Photos.Count(photo => photo.Included)}.");
            return false;
        }
        wizard.ConfirmSmokeExclusions();
        if (!wizard.CanCreate)
            return false;
        var created = await PhotogrammetryProject.CreateRtkAsync(layout, intake, wizard.ConfirmExclusions);
        await OpenFromPathAsync(created.Path);
        return IsHandleCreated && current?.Id == created.Id && current.RtkIntake?.Criteria is { } saved &&
            saved.CoordinateReference == reference && saved.PositionSource == positions &&
            cameras.RowCount == paths.Length &&
            rtkAudits.Count == expectedIncluded && rtkAudits.Values.All(row => row.Issue is null) &&
            verify.Enabled;
    }

    internal async Task<bool> RunGeoidReferenceSmokeAsync(string sourceList, string outputDirectory)
    {
        smokeMode = true;
        string output = Directory.CreateDirectory(outputDirectory).FullName;
        var layout = PhotogrammetryProjectLayout.Resolve(output, "GEOID18 Reference Smoke", output);
        var paths = (await File.ReadAllLinesAsync(sourceList)).Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
        var criteria = new RtkIntakeCriteria(0.130, 0.170, "Test-only coordinate epoch declaration using original M4E JPEGs", 2010m,
            RtkPhotoCoordinateReference.Nad83_2011, RtkPhotoPositionSource.ExifGps);
        using var intakeWizard = new RtkPhotoIntakeDialog();
        await intakeWizard.LoadSmokeFixtureAsync(layout, paths, criteria);
        if (intakeWizard.Intake is not { } intake || intake.Photos.All(photo => !photo.Included))
            return false;

        using var reference = new PhotogrammetryOutputReferenceDialog(intake);
        if (!reference.RunSelectionSmoke(this, 6409, heightUnit: null) || reference.OutputReference is not { } selected)
            return false;
        var created = await PhotogrammetryProject.CreateRtkAsync(layout, intake, confirmExclusions: true, outputReference: selected);
        await OpenFromPathAsync(created.Path);
        return IsHandleCreated && current?.Id == created.Id && current.RtkIntake?.Criteria.CoordinateCrs == "EPSG:6319" &&
            current.OutputReference == new PhotogrammetryOutputReference(6409, LinearUnit.InternationalFoot, ProjectGeoid.Geoid18Navd88) &&
            audit.Text.Contains("EPSG:6409 grid · NAVD88 / GEOID18 CONUS (ft)", StringComparison.Ordinal);
    }

    private sealed class CreateDialog : Form
    {
        private readonly TextBox projectName = new() { Dock = DockStyle.Fill, AccessibleName = "Project name" };
        private readonly TextBox folder = PathField("Project folder");
        private readonly TextBox output = PathField("Custom output folder");
        private readonly TextBox camera = PathField("Camera parameter export");
        private readonly TextBox profile = PathField("Coordinate profile");
        private readonly TextBox destination = DesktopTheme.ReadOnlyText("Calculated project path");
        private readonly Button accept = new() { Text = "Create project", AutoSize = true, Enabled = false };

        public PhotogrammetryProjectLayout? ProjectLayout { get; private set; }
        public string CameraPath => camera.Text;
        public string? CoordinateProfilePath => profile.Text.Length == 0 ? null : profile.Text;

        public CreateDialog()
        {
            Text = "New calibration review project";
            StartPosition = FormStartPosition.CenterParent;
            Size = new(760, 412);
            MinimumSize = new(620, 370);
            Font = DesktopTheme.UiFont;
            AutoScaleMode = AutoScaleMode.Dpi;
            var form = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 7, Padding = new(12) };
            form.ColumnStyles.Add(new(SizeType.Absolute, 174));
            form.ColumnStyles.Add(new(SizeType.Percent, 100));
            form.ColumnStyles.Add(new(SizeType.Absolute, 81));
            form.ColumnStyles.Add(new(SizeType.Absolute, 58));
            for (int row = 0; row < 5; row++)
                form.RowStyles.Add(new(SizeType.Absolute, 35));
            form.RowStyles.Add(new(SizeType.Percent, 100));
            form.RowStyles.Add(new(SizeType.AutoSize));
            Controls.Add(form);

            AddRow(0, "Project name", projectName);
            AddRow(1, "WYLAS root or child folder", folder, () => BrowseFolder(folder, "Select a local WYLAS project folder or one of its subfolders."));
            AddRow(2, "Custom output (optional)", output, () => BrowseFolder(output, "Select an existing folder for the new project."), true);
            AddRow(3, "Camera export", camera, () => BrowseFile(camera, "PIX4Dmapper camera parameters|*_calibrated_camera_parameters.txt"));
            AddRow(4, "Coordinate profile (optional)", profile,
                () => BrowseFile(profile, $"WYLAS coordinate profile|*{ProjectCoordinateProfile.FileExtension}"), true);
            AddRow(5, "Project file", destination);
            destination.WordWrap = true;

            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
            var abort = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
            buttons.Controls.AddRange([abort, accept]);
            form.Controls.Add(buttons, 1, 6);
            form.SetColumnSpan(buttons, 3);
            AcceptButton = accept;
            CancelButton = abort;
            accept.Click += (_, _) =>
            {
                if (ProjectLayout is not null)
                    DialogResult = DialogResult.OK;
            };
            foreach (var field in new[] { projectName, folder, output, camera })
                field.TextChanged += (_, _) => Preview();
            Preview();

            void AddRow(int row, string label, TextBox value, Action? browse = null, bool clear = false)
            {
                form.Controls.Add(new Label { Text = label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.TopLeft }, 0, row);
                form.Controls.Add(value, 1, row);
                if (browse is null)
                    form.SetColumnSpan(value, 3);
                else
                {
                    var select = new Button { Text = "Browse…", AutoSize = true, AccessibleName = $"Browse {label}" };
                    select.Click += (_, _) => browse();
                    form.Controls.Add(select, 2, row);
                }
                if (clear)
                {
                    var reset = new Button { Text = "Clear", AutoSize = true, AccessibleName = $"Clear {label}" };
                    reset.Click += (_, _) => value.Clear();
                    form.Controls.Add(reset, 3, row);
                }
            }
        }

        private void Preview()
        {
            ProjectLayout = null;
            string selected = folder.Text.Length > 0 ? folder.Text : output.Text;
            if (string.IsNullOrWhiteSpace(projectName.Text) || selected.Length == 0)
                destination.Text = "Enter a project name and choose a WYLAS folder or a custom output folder.";
            else
            {
                try
                {
                    ProjectLayout = PhotogrammetryProjectLayout.Resolve(selected, projectName.Text.Trim(), output.Text.Length == 0 ? null : output.Text);
                    destination.Text = ProjectLayout.ProjectFilePath;
                }
                catch (Exception error) when (IsReviewError(error))
                {
                    destination.Text = error.Message;
                }
            }
            accept.Enabled = ProjectLayout is not null && camera.Text.Length > 0;
        }

        private void BrowseFolder(TextBox field, string description)
        {
            using var dialog = new FolderBrowserDialog { Description = description, UseDescriptionForTitle = true, ShowNewFolderButton = false };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                field.Text = dialog.SelectedPath;
        }

        private void BrowseFile(TextBox field, string filter)
        {
            using var dialog = new OpenFileDialog { Filter = filter };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                field.Text = dialog.FileName;
        }

        private static TextBox PathField(string name) => new() { Dock = DockStyle.Fill, ReadOnly = true, AccessibleName = name };
    }
}
