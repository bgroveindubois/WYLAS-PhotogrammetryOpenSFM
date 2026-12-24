using System.Globalization;
using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed partial class RtkPhotoIntakeDialog : Form
{
    private readonly TextBox projectName = Field("Project name");
    private readonly TextBox projectFolder = Field("Project location", readOnly: true);
    private readonly CheckBox customFolder = new() { Text = "Use selected folder as the output location", AutoSize = true };
    private readonly TextBox flightName = Field("Flight name");
    private readonly ListBox sourceBatches = new() { AccessibleName = "Selected flight sources", Dock = DockStyle.Fill, HorizontalScrollbar = true };
    private readonly TextBox horizontal = Field("Maximum reported horizontal sigma");
    private readonly TextBox vertical = Field("Maximum reported vertical sigma");
    private readonly Label horizontalUnitLabel = InlineLabel("Horizontal σ");
    private readonly Label verticalUnitLabel = InlineLabel("Vertical σ");
    private readonly TextBox epoch = Field("Declared coordinate epoch, optional");
    private readonly TextBox evidence = Field("Source CRS and ellipsoid-height evidence");
    private readonly TextBox referenceSummary = Field("Source geographic reference", readOnly: true);
    private readonly ComboBox positionSource = new()
    {
        AccessibleName = "Numeric camera position source", Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList,
        DisplayMember = nameof(PositionChoice.Description)
    };
    private readonly CheckBox confirmCoordinates = new()
    {
        Text = "Confirm the image CRS, height reference, units and coordinate epoch shown above", AutoSize = true
    };
    private readonly CheckBox exclusions = new() { Text = "Confirm all listed exclusions", AutoSize = true, Enabled = false };
    private readonly Label status = new() { AutoEllipsis = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly DataGridView roster = DesktopTheme.ReadOnlyGrid("RTK intake review");
    private readonly TabControl intakePages = new() { Dock = DockStyle.Fill, AccessibleName = "RTK intake steps" };
    private readonly TabPage setupPage = new("Setup");
    private readonly TabPage sourceReviewPage = new("Source review");
    private readonly Panel setupViewport = new() { Dock = DockStyle.Fill, AutoScroll = true };
    private readonly Button review = new() { Text = "Review JPEGs", AutoSize = true, Enabled = false };
    private readonly Button create = new() { Text = "Choose output reference…", AutoSize = true, Enabled = false };
    private readonly Button stop = new() { Text = "Cancel", AutoSize = true };
    private readonly List<SourceBatch> batches = [];
    private readonly PhotogrammetryProject? configuredProject;
    private RtkPhotoNormalization? normalization;
    private string? coordinateIssue;
    private CancellationTokenSource? inspection;
    private bool closeAfterInspection;
    private readonly TableLayoutPanel setup;

    public PhotogrammetryProjectLayout? ProjectLayout { get; private set; }
    public RtkPhotoIntake? Intake { get; private set; }
    public PhotogrammetryOutputReference? OutputReference { get; private set; }
    public bool ConfirmExclusions => exclusions.Checked;
    internal bool CanCreate => create.Enabled;

    public RtkPhotoIntakeDialog(PhotogrammetryProject? configuredProject = null, bool initialWgs84 = false,
        ProjectCrs? resolvedProjectGrid = null)
    {
        this.configuredProject = configuredProject;
        InitializeProjectDisplayUnits(resolvedProjectGrid);
        Text = configuredProject is null ? "New RTK photogrammetry project" : "Import RTK photographs";
        Icon = DesktopBranding.WindowIcon;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new(1060, 700);
        MinimumSize = new(840, 410);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = DesktopTheme.UiFont;
        ForeColor = DesktopTheme.TextColor;
        BackColor = Color.White;

        setup = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, RowCount = 12, Margin = Padding.Empty, Padding = new(8)
        };
        setup.ColumnStyles.Add(new(SizeType.Absolute, 146));
        setup.ColumnStyles.Add(new(SizeType.Percent, 100));
        for (int row = 0; row < setup.RowCount; row++)
            setup.RowStyles.Add(new(row == 6 ? SizeType.Absolute : SizeType.AutoSize, row == 6 ? 54f : 0f));

        AddSetup(0, "Project name", projectName);
        var folderPicker = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = Padding.Empty };
        folderPicker.ColumnStyles.Add(new(SizeType.Percent, 100));
        folderPicker.ColumnStyles.Add(new(SizeType.AutoSize));
        folderPicker.Controls.Add(projectFolder, 0, 0);
        if (configuredProject is null)
            folderPicker.Controls.Add(Command("Browse…", BrowseProjectFolder), 1, 0);
        AddSetup(1, "Project folder", folderPicker);
        if (configuredProject is null)
            setup.Controls.Add(customFolder, 1, 2);
        AddSetup(3, "Flight label", flightName);
        AddSetup(4, "Original photographs", new Label
        {
            Text = "Add original DJI Matrice 4E JPEGs. Folder intake includes subfolders. Photos stay in place.",
            AutoSize = true, Padding = new(1, 5, 0, 0)
        });
        var sourceActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty };
        sourceActions.Controls.AddRange([
            Command("Add JPEGs…", AddFiles), Command("Add folder…", AddFolder),
            Command("Rename selected flight", RenameFlight), Command("Remove selected", RemoveBatch)
        ]);
        setup.Controls.Add(sourceActions, 1, 5);
        AddSetup(6, "Selected sources", sourceBatches);
        var criteria = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty };
        horizontal.Width = vertical.Width = 76;
        epoch.Width = 100;
        criteria.Controls.AddRange([horizontalUnitLabel, horizontal, verticalUnitLabel, vertical,
            InlineLabel("Coordinate epoch"), epoch]);
        epoch.PlaceholderText = "If verified";
        AddSetup(7, "Reported limits", criteria);
        var referencePicker = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = Padding.Empty };
        referencePicker.ColumnStyles.Add(new(SizeType.Percent, 100));
        referencePicker.ColumnStyles.Add(new(SizeType.AutoSize));
        referencePicker.Controls.Add(referenceSummary, 0, 0);
        referencePicker.Controls.Add(Command("Select reference…", ChooseImageReference), 1, 0);
        AddSetup(8, "Image reference", referencePicker);
        positionSource.Items.AddRange([
            new PositionChoice(RtkPhotoPositionSource.DjiXmp, "DJI XMP GPS"),
            new PositionChoice(RtkPhotoPositionSource.ExifGps, "JPEG EXIF GPS (match Pix4D EXIF import)")
        ]);
        AddSetup(9, "Photo position source", positionSource);
        AddSetup(10, "Reference evidence", evidence);
        evidence.MaxLength = 2000;
        evidence.PlaceholderText = "Defaults to the selected image reference. Add source evidence if available.";
        setup.Controls.Add(confirmCoordinates, 1, 11);

        setupViewport.Controls.Add(setup);
        setupPage.Controls.Add(setupViewport);
        sourceReviewPage.Controls.Add(roster);
        intakePages.TabPages.AddRange([setupPage, sourceReviewPage]);
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new(12)
        };
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.Absolute, 24));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.Controls.Add(intakePages, 0, 0);
        layout.Controls.Add(status, 0, 1);
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false, Margin = Padding.Empty
        };
        actions.Controls.AddRange([stop, create, review, exclusions]);
        layout.Controls.Add(actions, 0, 2);
        Controls.Add(layout);

        ConfigureRoster();
        SetInitialReference(initialWgs84);
        if (configuredProject is not null)
        {
            projectName.Text = configuredProject.Name;
            projectName.ReadOnly = true;
            projectFolder.Text = Path.GetDirectoryName(configuredProject.Path)!;
            customFolder.Checked = true;
            create.Text = "Import reviewed photos";
        }
        foreach (var field in new[] { projectName, projectFolder, horizontal, vertical, evidence })
            field.TextChanged += (_, _) => ResetReview();
        epoch.TextChanged += (_, _) =>
        {
            confirmCoordinates.Checked = false;
            UpdateDefaultReferenceEvidence();
            ResetReview();
        };
        customFolder.CheckedChanged += (_, _) => ResetReview();
        positionSource.SelectedIndexChanged += (_, _) =>
        {
            confirmCoordinates.Checked = false;
            UpdateDefaultReferenceEvidence();
            ResetReview();
        };
        confirmCoordinates.CheckedChanged += (_, _) => ResetReview();
        exclusions.CheckedChanged += (_, _) => UpdateCommands();
        review.Click += async (_, _) => await ReviewAsync();
        create.Click += (_, _) =>
        {
            if (!create.Enabled || ProjectLayout is null || Intake is not { } intake)
                return;
            if (configuredProject is not null)
            {
                DialogResult = DialogResult.OK;
                return;
            }
            using var reference = new PhotogrammetryOutputReferenceDialog(intake);
            if (reference.ShowDialog(this) == DialogResult.OK)
            {
                OutputReference = reference.OutputReference;
                DialogResult = DialogResult.OK;
            }
        };
        stop.Click += (_, _) => CancelOrClose();
        Shown += async (_, _) => await EnsureProjectDisplayUnitsAsync();
        FormClosed += (_, _) => projectUnitLookup?.Cancel();
        FormClosing += (_, args) =>
        {
            if (inspection is null)
                return;
            args.Cancel = true;
            closeAfterInspection = true;
            inspection.Cancel();
        };
        ResetReview();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != Keys.Escape)
            return base.ProcessCmdKey(ref msg, keyData);
        CancelOrClose();
        return true;
    }

    internal void SeedWorkspace(string? projectLocation, string? photoFolder)
    {
        if (configuredProject is null && Directory.Exists(projectLocation))
            projectFolder.Text = projectLocation;
        if (Directory.Exists(photoFolder) && Path.GetFileName(Path.TrimEndingDirectorySeparator(photoFolder)) is { Length: > 0 } label)
        {
            flightName.Text = label;
            AddBatch(new(label, [], photoFolder));
        }
    }

    internal async Task LoadSmokeFixtureAsync(PhotogrammetryProjectLayout layout, string[] paths, RtkIntakeCriteria criteria)
    {
        await EnsureProjectDisplayUnitsAsync();
        if (!projectUnitsReady)
            throw new InvalidOperationException(projectUnitIssue ?? "The project display units could not be resolved.");
        projectName.Text = Path.GetFileNameWithoutExtension(layout.ProjectFilePath);
        projectFolder.Text = layout.WylasProjectRoot ?? layout.OutputDirectory;
        customFolder.Checked = layout.WylasProjectRoot is null;
        batches.Clear();
        sourceBatches.Items.Clear();
        foreach (var flight in paths.GroupBy(path => Path.GetFileName(Path.GetDirectoryName(path)!),
                     StringComparer.OrdinalIgnoreCase))
            AddBatch(new(flight.Key, flight.ToArray(), null));
        SetReportedLimits(criteria.MaximumHorizontalSigmaMetres, criteria.MaximumVerticalSigmaMetres);
        epoch.Text = criteria.CoordinateEpoch?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;
        SetReferenceFromCriteria(criteria);
        SelectPositionSource(criteria.PositionSource);
        evidence.Text = criteria.CoordinateEvidence;
        confirmCoordinates.Checked = true;
        await ReviewAsync();
    }

    internal void ConfirmSmokeExclusions() => exclusions.Checked = true;

    private void ConfigureRoster()
    {
        roster.VirtualMode = true;
        roster.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        roster.Columns.AddRange(DesktopTheme.Column("Photo", 185), DesktopTheme.Column("Flight", 96),
            DesktopTheme.Column("Decision", 92), DesktopTheme.Column("Reason", 400),
            DesktopTheme.Column("RTK", 80), DesktopTheme.Column("Camera", 125),
            DesktopTheme.Column("Capture UTC", 165), DesktopTheme.Column("Dimensions", 95),
            DesktopTheme.Column("Latitude (°)", 100, true), DesktopTheme.Column("Longitude (°)", 100, true),
            DesktopTheme.Column("Source height", 110, true), DesktopTheme.Column("East σ", 95, true),
            DesktopTheme.Column("North σ", 95, true), DesktopTheme.Column("Horizontal σ", 112, true), DesktopTheme.Column("Up σ", 95, true),
            DesktopTheme.Column("DJI gimbal yaw / pitch / roll (°)", 180), DesktopTheme.Column("Normalized ellipsoid h", 170, true));
        roster.CellValueNeeded += (_, args) =>
        {
            if (Intake is not { } intake || args.RowIndex < 0 || args.RowIndex >= intake.Photos.Count)
                return;
            var row = intake.Photos[args.RowIndex];
            var photo = row.Metadata;
            var position = photo is null ? null : intake.Criteria.SourcePosition(photo);
            var canonical = normalization?.Positions.GetValueOrDefault(row.ImageName);
            args.Value = args.ColumnIndex switch
            {
                0 => row.ImageName,
                1 => row.Flight,
                2 => row.Included ? "Eligible" : "Excluded",
                3 => string.Join(" ", row.Issues),
                4 => photo?.Fix.ToString(),
                5 => photo?.CameraModel,
                6 => photo?.CaptureUtc?.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
                7 => photo is null ? null : $"{photo.Width} × {photo.Height}",
                8 => position?.LatitudeDegrees.ToString("F9", CultureInfo.InvariantCulture),
                9 => position?.LongitudeDegrees.ToString("F9", CultureInfo.InvariantCulture),
                10 => position?.Height.ToString("G", CultureInfo.InvariantCulture),
                11 => DisplayLength(photo?.EastSigmaMetres, horizontalDisplayUnit),
                12 => DisplayLength(photo?.NorthSigmaMetres, horizontalDisplayUnit),
                13 => photo is { EastSigmaMetres: { } east, NorthSigmaMetres: { } north }
                    ? DisplayLength(double.Hypot(east, north), horizontalDisplayUnit) : null,
                14 => DisplayLength(photo?.UpSigmaMetres, verticalDisplayUnit),
                15 => photo?.Orientation is { } angles
                    ? FormattableString.Invariant($"{angles.YawDegrees:G} / {angles.PitchDegrees:G} / {angles.RollDegrees:G}")
                    : null,
                16 => row.Included ? DisplayLength(canonical?.EllipsoidHeightMetres, verticalDisplayUnit) : null,
                _ => null
            };
        };
    }

    private void AddSetup(int row, string caption, Control control)
    {
        setup.Controls.Add(InlineLabel(caption), 0, row);
        setup.Controls.Add(control, 1, row);
    }

    private void BrowseProjectFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose the WYLAS job root, a child folder, or a custom output folder.",
            UseDescriptionForTitle = true, ShowNewFolderButton = true, SelectedPath = projectFolder.Text
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            projectFolder.Text = dialog.SelectedPath;
    }

    private void AddFiles()
    {
        if (!TryReadFlightLabel(out string label))
            return;
        using var dialog = new OpenFileDialog
        {
            Title = "Add original JPEGs", Filter = "JPEG photographs|*.jpg;*.jpeg", Multiselect = true
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            AddBatch(new(label, dialog.FileNames, null));
    }

    private void AddFolder()
    {
        if (!TryReadFlightLabel(out string label))
            return;
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose a folder of original photographs.",
            UseDescriptionForTitle = true, ShowNewFolderButton = false
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            AddBatch(new(label, [], dialog.SelectedPath));
    }

    private bool TryReadFlightLabel(out string result)
    {
        result = flightName.Text.Trim();
        if (result.Length > 0)
            return true;
        status.Text = "Enter a flight label for the selected original photos.";
        flightName.Focus();
        return false;
    }

    private void AddBatch(SourceBatch batch)
    {
        batches.Add(batch);
        sourceBatches.Items.Add(batch.Display);
        sourceBatches.SelectedIndex = batches.Count - 1;
        ResetReview();
    }

    private void RenameFlight()
    {
        int index = sourceBatches.SelectedIndex;
        if (index < 0 || !TryReadFlightLabel(out string label))
            return;
        batches[index] = batches[index] with { Flight = label };
        sourceBatches.Items[index] = batches[index].Display;
        ResetReview();
    }

    private void RemoveBatch()
    {
        int index = sourceBatches.SelectedIndex;
        if (index < 0)
            return;
        batches.RemoveAt(index);
        sourceBatches.Items.RemoveAt(index);
        ResetReview();
    }

    private async Task ReviewAsync()
    {
        if (inspection is not null)
            return;
        if (!TryReadCriteria(out var criteria) || criteria is null)
        {
            status.Text = $"Enter positive limits in {UnitLabel(horizontalDisplayUnit)} horizontal and {UnitLabel(verticalDisplayUnit)} vertical, and a valid epoch if declared.";
            return;
        }

        ResetReview();
        string name = projectName.Text.Trim();
        string folder = projectFolder.Text;
        bool useCustomFolder = customFolder.Checked;
        var selected = batches.ToArray();
        using var cts = new CancellationTokenSource();
        inspection = cts;
        UpdateCommands();
        status.Text = "Finding original JPEGs…";
        var progress = new Progress<int>(count =>
        {
            if (inspection == cts && (count == 1 || count % 25 == 0))
                status.Text = $"Inspected {count:N0} JPEGs…";
        });

        try
        {
            var result = await Task.Run(async () =>
            {
                var layout = PhotogrammetryProjectLayout.Resolve(folder, name, useCustomFolder ? folder : null);
                var intake = await RtkPhotoIntake.ReviewAsync(EnumerateSelections(selected, cts.Token),
                    criteria, progress, cts.Token).ConfigureAwait(false);
                RtkPhotoNormalization? normalized = null;
                string? issue = null;
                if (intake.Photos.Any(photo => photo.Included))
                {
                    try
                    {
                        normalized = await intake.NormalizeCameraPositionsAsync(cts.Token).ConfigureAwait(false);
                        if (configuredProject?.OutputReference is { HorizontalEpsg: not null } delivery)
                            await delivery.TransformCameraPositionsAsync(criteria, normalized, cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception error) when (IsIntakeError(error))
                    {
                        issue = error.Message;
                    }
                }
                return (layout, intake, normalized, issue);
            }, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            ProjectLayout = result.layout;
            Intake = result.intake;
            normalization = result.normalized;
            coordinateIssue = result.issue;
            roster.RowCount = Intake.Photos.Count;
            intakePages.SelectedTab = sourceReviewPage;
            int included = Intake.Photos.Count(photo => photo.Included);
            int flightCount = Intake.Photos.Select(photo => photo.Flight).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            status.Text = coordinateIssue ?? $"{flightCount:N0} flights, {included:N0} eligible, {Intake.Photos.Count - included:N0} excluded · {ProjectLayout.ProjectFilePath}";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            status.Text = "Source review cancelled.";
        }
        catch (Exception error) when (IsIntakeError(error))
        {
            status.Text = error.Message;
        }
        finally
        {
            inspection = null;
            UpdateCommands();
            if (closeAfterInspection)
                Close();
        }
    }

    private static bool IsIntakeError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception;

    private static IEnumerable<RtkPhotoSelection> EnumerateSelections(IEnumerable<SourceBatch> source,
        CancellationToken token)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
        };
        foreach (var batch in source)
        {
            token.ThrowIfCancellationRequested();
            if (batch.Folder is string folder && File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Choose the original local folder instead of a linked folder.");
            var paths = batch.Folder is null ? batch.Files : Directory.EnumerateFiles(batch.Folder, "*", options);
            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (Path.GetExtension(path).Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetExtension(path).Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
                    yield return new(batch.Flight, path);
            }
        }
    }

    private bool TryReadCriteria(out RtkIntakeCriteria? criteria)
    {
        criteria = null;
        if (!projectUnitsReady || positionSource.SelectedItem is not PositionChoice source ||
            !TryReadLimit(horizontal, horizontalDisplayUnit, out double h) ||
            !TryReadLimit(vertical, verticalDisplayUnit, out double v))
            return false;
        decimal? declaredEpoch = null;
        if (!string.IsNullOrWhiteSpace(epoch.Text))
        {
            if (!decimal.TryParse(epoch.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out decimal year))
                return false;
            declaredEpoch = year;
        }
        string sourceEvidence = string.IsNullOrWhiteSpace(evidence.Text) ? defaultReferenceEvidence : evidence.Text.Trim();
        criteria = new(h, v, sourceEvidence, declaredEpoch, DeclaredCoordinateReference, source.Source,
            imageReference.HeightUnit, imageReference.Geoid);
        return true;
    }

    private void ResetReview()
    {
        ProjectLayout = null;
        Intake = null;
        normalization = null;
        coordinateIssue = null;
        OutputReference = null;
        roster.RowCount = 0;
        intakePages.SelectedTab = setupPage;
        exclusions.Checked = false;
        status.Text = projectUnitIssue ?? (!projectUnitsReady ? "Resolving project coordinate units…" :
            configuredProject is null ? "Choose the destination and photos, then confirm their image reference."
                : "Add the original photos, confirm their image reference, then choose Review JPEGs.");
        UpdateCommands();
    }

    private void UpdateCommands()
    {
        bool idle = inspection is null;
        setup.Enabled = idle;
        review.Enabled = idle && projectUnitsReady && batches.Count > 0 && !string.IsNullOrWhiteSpace(projectName.Text) &&
            !string.IsNullOrWhiteSpace(projectFolder.Text) &&
            confirmCoordinates.Checked && !string.IsNullOrWhiteSpace(horizontal.Text) && !string.IsNullOrWhiteSpace(vertical.Text);
        bool hasExclusions = Intake?.Photos.Any(photo => !photo.Included) == true;
        exclusions.Enabled = idle && hasExclusions;
        create.Enabled = idle && ProjectLayout is not null && coordinateIssue is null && Intake?.Photos.Any(photo => photo.Included) == true &&
            (!hasExclusions || exclusions.Checked);
        stop.Text = idle ? "Cancel" : "Stop review";
    }

    private void CancelOrClose()
    {
        if (inspection is { } cts)
            cts.Cancel();
        else
            DialogResult = DialogResult.Cancel;
    }

    private static TextBox Field(string name, bool readOnly = false) =>
        new() { Dock = DockStyle.Fill, AccessibleName = name, ReadOnly = readOnly };

    private static Label InlineLabel(string text) =>
        new() { Text = text, AutoSize = true, Padding = new(0, 5, 0, 0) };

    private sealed record PositionChoice(RtkPhotoPositionSource Source, string Description);

    internal static RtkPhotoPositionSource DefaultPositionSourceFor(RtkPhotoCoordinateReference reference) =>
        reference == RtkPhotoCoordinateReference.Nad83_2011 ? RtkPhotoPositionSource.ExifGps : RtkPhotoPositionSource.DjiXmp;

    private void SelectPositionSource(RtkPhotoPositionSource source) =>
        positionSource.SelectedItem = positionSource.Items.OfType<PositionChoice>().Single(choice => choice.Source == source);

    private static Button Command(string text, Action action)
    {
        var button = new Button { Text = text, AutoSize = true };
        button.Click += (_, _) => action();
        return button;
    }

    private sealed record SourceBatch(string Flight, string[] Files, string? Folder)
    {
        public string Display => $"{Flight} · {Folder ?? $"{Files.Length:N0} selected JPEGs"}";
    }
}
