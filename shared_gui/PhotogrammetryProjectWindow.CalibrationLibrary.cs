using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private sealed record FlightCalibrationChoice(string Flight, FlightCameraCalibrationKey Key, string RevisionId);
    private sealed record FlightCalibrationSettings(string LibraryDirectory, FlightCalibrationChoice[] Choices);

    private static OpenSfmCameraGroupPlan? ResolveCalibrationProfiles(Step1Plan plan)
    {
        if (plan.CalibrationProfiles is not { Choices.Length: > 0 } settings)
            return null;
        var library = new FlightCameraCalibrationLibrary(settings.LibraryDirectory);
        return new OpenSfmCameraGroupPlan(settings.Choices.Select(choice => new OpenSfmCameraGroupBinding(
            choice.Flight, choice.Key, library.ResolveApproved(choice.Key, choice.RevisionId))).ToArray());
    }

    private Task OpenCameraCalibrationLibraryAsync()
    {
        if (current is not { RtkIntake: not null } project)
            return Task.CompletedTask;

        return RunAsync("Reading verified flight camera groups…", async token =>
        {
            var groups = await OpenSfmInitialWorker.DiscoverCameraGroupsAsync(project, token);
            if (groups.Count == 0)
                throw new InvalidOperationException("Import and accept the flight photos to manage their camera profiles.");

            var plan = ReadStage1Plan(project) ?? DefaultStep1Plan();
            var defaultDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WYLAS", "Camera Calibration Library");
            var opened = plan.CalibrationProfiles ?? new FlightCalibrationSettings(defaultDirectory, []);
            var review = initialReview;
            using var dialog = new FlightCalibrationLibraryDialog(groups, opened,
                review?.Receipt is { CameraGroupsSha256: not null, FixedCameraIntrinsics: false },
                async (group, library) =>
                {
                    if (review is null)
                        throw new InvalidOperationException("Run Step 1 with lens estimation enabled before capturing a candidate.");
                    var data = (await review.ReadCameraCalibrationCandidatesAsync(project, token))
                        .SingleOrDefault(row => row.Group.Flight == group.Flight && row.Group.Key == group.Key);
                    if (data?.Group.Key is not { } key)
                        throw new InvalidOperationException("The current Step 1 result contains no fitted lens for this flight and camera mode.");
                    var captured = library.List(key).Select(item => item.Revision)
                        .FirstOrDefault(item => item.Source == data.Source && item.Lens == data.Lens);
                    if (captured is not null)
                        return captured;
                    return library.CaptureCandidate(key, data.Lens, data.Source, data.Metrics, UserNameForCalibration(), DateTimeOffset.UtcNow);
                });
            if (dialog.ShowDialog(TopLevelControl ?? this) != DialogResult.OK)
            {
                status.Text = "Flight calibration choices closed.";
                return;
            }

            var settings = dialog.Settings;
            if (!string.Equals(settings.LibraryDirectory, opened.LibraryDirectory, StringComparison.OrdinalIgnoreCase) ||
                !settings.Choices.SequenceEqual(opened.Choices))
                SaveStagePlan(project, 1, plan with { CalibrationProfiles = settings });
            status.Text = settings.Choices.Length == 0 ? "Camera calibration will be estimated during Step 1." :
                $"Saved {settings.Choices.Length:N0} approved flight calibration assignments for the next Step 1 run.";
        });
    }

    private static string UserNameForCalibration() => string.IsNullOrWhiteSpace(Environment.UserName) ?
        throw new InvalidOperationException("A local operator name is required to capture or review a calibration.") : Environment.UserName;

    private sealed class FlightCalibrationLibraryDialog : Form
    {
        private static readonly JsonSerializerOptions EvidenceJson = new(JsonSerializerDefaults.Web)
        {
            AllowDuplicateProperties = false,
            RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };

        private readonly IReadOnlyList<OpenSfmCameraGroup> groups;
        private readonly Dictionary<(string Flight, FlightCameraCalibrationKey Key), string> choices = [];
        private readonly bool canCapture;
        private readonly Func<OpenSfmCameraGroup, FlightCameraCalibrationLibrary, Task<FlightCameraCalibrationRevision>> captureCandidate;
        private readonly DataGridView flights = DesktopTheme.ReadOnlyGrid("Flight camera groups");
        private readonly DataGridView profiles = DesktopTheme.ReadOnlyGrid("Lens calibration revisions");
        private readonly TextBox directory = new() { ReadOnly = true, Dock = DockStyle.Fill, AccessibleName = "Calibration library folder" };
        private readonly Label feedback = new() { Dock = DockStyle.Fill, AutoSize = true, AccessibleName = "Calibration status" };
        private readonly Button chooseFolder = new() { Text = "Choose folder…", AutoSize = true };
        private readonly Button capture = new() { Text = "Capture Step 1 candidate", AutoSize = true };
        private readonly Button approve = new() { Text = "Review validation…", AutoSize = true };
        private readonly Button pin = new() { Text = "Use approved revision", AutoSize = true };
        private readonly Button estimate = new() { Text = "Estimate for this flight", AutoSize = true };
        private readonly Button import = new() { Text = "Import profile…", AutoSize = true };
        private readonly Button export = new() { Text = "Export profile…", AutoSize = true };
        private readonly Button save = new() { Text = "Save flight choices", AutoSize = true };
        private readonly Button close = new() { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        private FlightCameraCalibrationLibrary library;
        private bool refreshing;
        private bool busy;

        private OpenSfmCameraGroup? Group => flights.CurrentRow?.Tag as OpenSfmCameraGroup;
        private RevisionRow? Revision => profiles.CurrentRow?.Tag as RevisionRow;

        public FlightCalibrationSettings Settings => new(directory.Text, groups
            .Where(group => group.Key is not null && choices.ContainsKey((group.Flight, group.Key)))
            .Select(group => new FlightCalibrationChoice(group.Flight, group.Key!, choices[(group.Flight, group.Key!)]))
            .OrderBy(choice => choice.Flight, StringComparer.Ordinal).ThenBy(choice => choice.Key.SensorSerial, StringComparer.Ordinal)
            .ThenBy(choice => choice.Key.FactorySignatureSha256, StringComparer.Ordinal).ToArray());

        public FlightCalibrationLibraryDialog(IReadOnlyList<OpenSfmCameraGroup> groups, FlightCalibrationSettings settings, bool canCapture,
            Func<OpenSfmCameraGroup, FlightCameraCalibrationLibrary, Task<FlightCameraCalibrationRevision>> captureCandidate)
        {
            this.groups = groups;
            this.canCapture = canCapture;
            this.captureCandidate = captureCandidate;
            library = new FlightCameraCalibrationLibrary(settings.LibraryDirectory);
            directory.Text = settings.LibraryDirectory;
            foreach (var choice in settings.Choices)
                choices.Add((choice.Flight, choice.Key), choice.RevisionId);

            Text = "Flight camera calibration library";
            Icon = DesktopBranding.WindowIcon;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Dpi;
            Size = new(1060, 656);
            MinimumSize = new(780, 560);
            Font = DesktopTheme.UiFont;
            ForeColor = DesktopTheme.TextColor;
            BackColor = Color.White;

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new(12) };
            root.RowStyles.Add(new(SizeType.AutoSize));
            root.RowStyles.Add(new(SizeType.Percent, 43));
            root.RowStyles.Add(new(SizeType.Percent, 57));
            root.RowStyles.Add(new(SizeType.AutoSize));
            root.RowStyles.Add(new(SizeType.AutoSize));
            var location = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3 };
            location.ColumnStyles.Add(new(SizeType.AutoSize));
            location.ColumnStyles.Add(new(SizeType.Percent, 100));
            location.ColumnStyles.Add(new(SizeType.AutoSize));
            location.Controls.Add(new Label { Text = "Library folder", Anchor = AnchorStyles.Left, AutoSize = true }, 0, 0);
            location.Controls.Add(directory, 1, 0);
            location.Controls.Add(chooseFolder, 2, 0);
            root.Controls.Add(location, 0, 0);

            ConfigureGrid(flights, ("Flight", 24), ("Sensor and image mode", 38), ("Photos", 10), ("Next Step 1", 25));
            ConfigureGrid(profiles, ("Revision", 15), ("Status", 14), ("Lens", 24), ("Captured", 20), ("Evidence", 27));
            root.Controls.Add(GroupBox("Flight camera groups", flights), 0, 1);
            root.Controls.Add(GroupBox("Revisions for the selected sensor and image mode", profiles), 0, 2);
            root.Controls.Add(feedback, 0, 3);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            actions.Controls.AddRange([capture, approve, pin, estimate, import, export, save, close]);
            root.Controls.Add(actions, 0, 4);
            Controls.Add(root);
            AcceptButton = save;
            CancelButton = close;

            var help = new ToolTip();
            help.SetToolTip(capture, "Save the fitted lens and source fingerprints from the current Step 1 result. It starts as a candidate.");
            help.SetToolTip(approve, "Read independent checkpoint evidence for this exact revision before approving it.");
            help.SetToolTip(pin, "Pin this approved revision to the selected flight and camera mode.");
            help.SetToolTip(estimate, "Clear this flight's pin. A new estimate does not change an existing calibration revision.");
            Disposed += (_, _) => help.Dispose();
            chooseFolder.Click += (_, _) => RunAction(ChooseLibrary);
            flights.SelectionChanged += (_, _) => { if (!refreshing) RunAction(() => ShowProfiles()); };
            profiles.SelectionChanged += (_, _) => UpdateActions();
            capture.Click += async (_, _) => await CaptureAsync();
            approve.Click += (_, _) => RunAction(ReviewValidation);
            pin.Click += (_, _) => RunAction(UseRevision);
            estimate.Click += (_, _) => RunAction(ClearRevision);
            import.Click += (_, _) => RunAction(ImportRevision);
            export.Click += (_, _) => RunAction(ExportRevision);
            save.Click += (_, _) => RunAction(SaveChoices);
            FormClosing += (_, args) => args.Cancel = busy;
            ShowFlights();
        }

        private static GroupBox GroupBox(string title, DataGridView grid) => new()
        {
            Text = title, Dock = DockStyle.Fill, Padding = new(8), Controls = { grid }
        };

        private static void ConfigureGrid(DataGridView grid, params (string Title, float Weight)[] columns)
        {
            grid.MultiSelect = false;
            foreach (var column in columns)
                grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = column.Title, FillWeight = column.Weight,
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, SortMode = DataGridViewColumnSortMode.NotSortable });
        }

        private void ShowFlights(OpenSfmCameraGroup? selection = null)
        {
            refreshing = true;
            try
            {
                flights.Rows.Clear();
                foreach (var group in groups)
                {
                    var key = group.Key;
                    string description = key is null ? "Sensor or mode identity unverified" :
                        $"{key.CameraModel} · {key.SensorSerial} · {key.LensMode} · {key.Width}×{key.Height}";
                    string next = key is not null && choices.TryGetValue((group.Flight, key), out var revision) ?
                        $"Pinned {ShortId(revision)}" : "Estimate lens";
                    flights.Rows[flights.Rows.Add(group.Flight, description, group.ImageNames.Count, next)].Tag = group;
                }
                if (selection is not null)
                {
                    var row = flights.Rows.Cast<DataGridViewRow>().FirstOrDefault(row => ReferenceEquals(row.Tag, selection));
                    if (row is not null)
                        flights.CurrentCell = row.Cells[0];
                }
                else if (flights.Rows.Count > 0)
                    flights.CurrentCell = flights.Rows[0].Cells[0];
            }
            finally { refreshing = false; }
            ShowProfiles();
        }

        private void ShowProfiles(string? select = null)
        {
            profiles.Rows.Clear();
            if (Group?.Key is not { } key)
            {
                feedback.Text = "This flight can estimate a lens. Reusing a profile requires a verified sensor and camera mode.";
                UpdateActions();
                return;
            }
            foreach (var entry in library.List(key).OrderByDescending(entry => entry.Revision.CreatedUtc))
            {
                var revision = entry.Revision;
                bool accepted = entry.Approved;
                double pixels = revision.Lens.FocalX * Math.Max(key.Width, key.Height);
                string evidence = entry.Approval?.IndependentEvidence is { } verified ?
                    $"Independent · {verified.PassingChecks:N0}/{verified.ExpectedChecks:N0} passed" : "Training · Awaiting validation";
                int slot = profiles.Rows.Add(revision.RevisionId, accepted ? "Approved" : "Candidate",
                    $"{revision.Lens.Projection} · {pixels:0.0} px", revision.CreatedUtc.LocalDateTime.ToString("g", CultureInfo.CurrentCulture),
                    evidence);
                profiles.Rows[slot].Tag = new RevisionRow(revision, accepted);
                profiles.Rows[slot].Cells[0].ToolTipText = revision.RevisionId;
                if (string.Equals(select, revision.RevisionId, StringComparison.OrdinalIgnoreCase))
                    profiles.CurrentCell = profiles.Rows[slot].Cells[0];
            }
            feedback.Text = profiles.Rows.Count == 0 ? "Capture a fitted lens from Step 1 or import a profile for this sensor." :
                "Approve a candidate with independent checkpoint evidence. Select a revision explicitly to use it for this flight.";
            UpdateActions();
        }

        private void UpdateActions()
        {
            var group = Group;
            bool identified = group?.Key is not null;
            var row = Revision;
            chooseFolder.Enabled = import.Enabled = save.Enabled = close.Enabled = !busy;
            capture.Enabled = !busy && identified && canCapture;
            approve.Enabled = !busy && row is { Approved: false };
            pin.Enabled = !busy && identified && row is { Approved: true };
            estimate.Enabled = !busy && group?.Key is { } key && choices.ContainsKey((group.Flight, key));
            export.Enabled = !busy && row is not null;
            flights.Enabled = profiles.Enabled = !busy;
        }

        private void ChooseLibrary()
        {
            using var picker = new FolderBrowserDialog { Description = "Choose the camera calibration library folder", SelectedPath = directory.Text };
            if (picker.ShowDialog(this) != DialogResult.OK)
                return;
            library = new FlightCameraCalibrationLibrary(picker.SelectedPath);
            directory.Text = picker.SelectedPath;
            ShowProfiles();
        }

        private async Task CaptureAsync()
        {
            if (Group is not { Key: not null } group || busy)
                return;
            busy = true;
            feedback.Text = "Verifying the Step 1 camera model and its source evidence…";
            UpdateActions();
            try
            {
                var revision = await captureCandidate(group, library);
                ShowProfiles(revision.RevisionId);
                feedback.Text = $"Stored candidate {ShortId(revision.RevisionId)} in the library.";
            }
            catch (Exception error) when (IsReviewError(error) || error is OperationCanceledException)
            {
                feedback.Text = error.Message;
            }
            finally
            {
                busy = false;
                UpdateActions();
            }
        }

        private void ReviewValidation()
        {
            if (Revision is not { Approved: false, Value: var revision })
                return;
            using var picker = new OpenFileDialog { Title = "Open independent checkpoint evidence", Filter = "Calibration evidence JSON|*.json" };
            if (picker.ShowDialog(this) != DialogResult.OK)
                return;
            using var source = File.OpenRead(picker.FileName);
            if (source.Length is <= 0 or > 64 * 1024)
                throw new InvalidDataException("Open a calibration evidence JSON file no larger than 64 KB.");
            byte[] bytes = new byte[(int)source.Length];
            source.ReadExactly(bytes);
            var evidence = JsonSerializer.Deserialize<FlightValidationEvidence>(bytes, EvidenceJson);
            if (evidence is not { Version: 1 } || evidence.RevisionId != revision.RevisionId || string.IsNullOrWhiteSpace(evidence.Reference))
                throw new InvalidDataException("The independent evidence must identify this calibration revision and its surveyed reference.");
            var metrics = new FlightCameraCalibrationMetrics(FlightCameraEvidenceKind.IndependentCheckpoints,
                evidence.InputPhotos, evidence.RegisteredPhotos, evidence.ExpectedChecks, evidence.ScoredChecks, evidence.PassingChecks,
                evidence.HorizontalRmsMetres, evidence.VerticalRmsMetres, EvidenceSha256: Convert.ToHexStringLower(SHA256.HashData(bytes)),
                ValidationPhotoRosterSha256: evidence.ValidationPhotoRosterSha256);
            string reviewed = $"{evidence.Reference}\n\nRegistered {evidence.RegisteredPhotos:N0}/{evidence.InputPhotos:N0} photos\n" +
                $"Scored {evidence.ScoredChecks:N0}/{evidence.ExpectedChecks:N0} checks · {evidence.PassingChecks:N0} passed\n" +
                $"Horizontal RMS {evidence.HorizontalRmsMetres:0.0000} m · Up RMS {evidence.VerticalRmsMetres:0.0000} m\n\n" +
                "Approve this revision for manual selection on flights with the same sensor and mode?";
            if (MessageBox.Show(this, reviewed, "Review independent checkpoint evidence", MessageBoxButtons.OKCancel,
                    MessageBoxIcon.Information) != DialogResult.OK)
                return;
            library.Approve(revision.RevisionId, UserNameForCalibration(), evidence.Reference, DateTimeOffset.UtcNow, metrics);
            ShowProfiles(revision.RevisionId);
            feedback.Text = "Approved. Choose Use approved revision to pin it to the selected flight.";
        }

        private void UseRevision()
        {
            if (Group is not { Key: { } key } group || Revision is not { Approved: true, Value: var revision })
                return;
            library.ResolveApproved(key, revision.RevisionId);
            choices[(group.Flight, key)] = revision.RevisionId;
            ShowFlights(group);
        }

        private void ClearRevision()
        {
            if (Group is not { Key: { } key } group)
                return;
            choices.Remove((group.Flight, key));
            ShowFlights(group);
        }

        private void ImportRevision()
        {
            using var picker = new OpenFileDialog { Title = "Import camera calibration profile", Filter = "Calibration profile JSON|*.json" };
            if (picker.ShowDialog(this) != DialogResult.OK)
                return;
            var revision = library.Import(picker.FileName);
            ShowProfiles(revision.RevisionId);
            feedback.Text = $"Imported {ShortId(revision.RevisionId)}. New imports require local review before use.";
        }

        private void ExportRevision()
        {
            if (Revision is not { Value: var revision })
                return;
            using var picker = new SaveFileDialog { Title = "Export camera calibration profile", Filter = "Calibration profile JSON|*.json",
                FileName = $"CameraCalibration-{ShortId(revision.RevisionId)}.json", OverwritePrompt = false };
            if (picker.ShowDialog(this) != DialogResult.OK)
                return;
            if (File.Exists(picker.FileName))
                throw new IOException("Choose a new filename for this immutable calibration export.");
            library.Export(revision.RevisionId, picker.FileName);
            feedback.Text = "Exported the immutable profile and its provenance.";
        }

        private void SaveChoices()
        {
            var settings = Settings;
            if (settings.Choices.Length != 0 && settings.Choices.Length != groups.Count)
                throw new InvalidOperationException("This Step 1 worker estimates all flight lenses or holds all of them. Assign an approved revision to every group, or clear the pins to estimate.");
            foreach (var choice in settings.Choices)
                library.ResolveApproved(choice.Key, choice.RevisionId);
            DialogResult = DialogResult.OK;
            Close();
        }

        internal void PinSelectedRevisionForSmoke()
        {
            if (!pin.Enabled)
                throw new InvalidOperationException("The selected approved revision was not available to pin.");
            UseRevision();
            if (Settings.Choices.Length != 1)
                throw new InvalidOperationException("The approved revision did not bind to the selected flight.");
            SaveChoices();
        }

        private void RunAction(Action action)
        {
            if (busy)
                return;
            try { action(); }
            catch (Exception error) when (IsReviewError(error)) { feedback.Text = error.Message; }
            UpdateActions();
        }

        private static string ShortId(string id) => id[..Math.Min(12, id.Length)];
        private sealed record RevisionRow(FlightCameraCalibrationRevision Value, bool Approved);
        private sealed record FlightValidationEvidence(int Version, string RevisionId, string Reference, string ValidationPhotoRosterSha256,
            int InputPhotos, int RegisteredPhotos, int ExpectedChecks, int ScoredChecks, int PassingChecks,
            double HorizontalRmsMetres, double VerticalRmsMetres);
    }
}
