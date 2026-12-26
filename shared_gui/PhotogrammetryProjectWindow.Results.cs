using System.Diagnostics;
using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private const string ImageryProcessingPdf = "studio-processing-report.pdf";

    private async void ShowImageryResults(int? stage = null)
    {
        if (operation is not null || smokeMode || current is not { } project)
            return;
        OpenSfmSurfaceStatus? results = null;
        await RunAsync("Reading current imagery results…", async token =>
        {
            results = await OpenSfmSurfaceSession.StatusAsync(project, token);
            status.Text = "Imagery results ready to review.";
        });
        if (results is null || IsDisposed || closeAfterOperation || current != project)
            return;
        var sections = ImageryResultSections(project, results, initialRuntime, activeProjectGrid?.NativeUnit ?? LinearUnit.Meter);
        using var dialog = CreateImageryResultsDialog(project, sections, stage);
        dialog.ShowDialog(this);
    }

    private ImageryResultSection[] ImageryResultSections(PhotogrammetryProject project, OpenSfmSurfaceStatus results,
        OpenSfmInitialRuntime? runtime, LinearUnit horizontalUnit)
    {
        return [InitialResults(), SurfaceResults(results.Step2, 2, "Step 2 · Dense cloud"),
            SurfaceResults(results.Step3, 3, "Step 3 · DSM and orthomosaic")];

        ImageryResultSection InitialResults()
        {
            const string heading = "Step 1 · Camera calibration";
            if (results.Step1 is not { } review)
                return new(1, heading, "No camera calibration run yet.", null, []);
            var receipt = review.Receipt;
            string caption = InitialStatus(receipt);
            string checkpoints = ImageryCheckpointOutcome(receipt, horizontalUnit, project.OutputReference?.HeightUnit ?? LinearUnit.Meter);
            List<ImageryResultLink> actions = [];
            if (receipt is { ReportSha256: not null, State: not (OpenSfmStep1State.Running or OpenSfmStep1State.Stale) })
            {
                var report = Step1ReportLink(project, review, runtime);
                actions.Add(report);
                if (report.Caption != Step1ReviewHtml)
                    actions.Add(Step1HtmlLink(project, review));
                AddFile("Processing PDF", ImageryProcessingPdf, receipt.ProcessingPdfSha256);
                AddFile("Calibrated cameras CSV", "engine/calibrated-cameras.csv", receipt.GeographicCameraCsvSha256);
                AddFile("Project-grid cameras CSV", "engine/project-camera-centres.csv", receipt.GridCameraCsvSha256);
                AddFile("Camera reference", "engine/project-camera-reference.json", receipt.GridCameraReferenceSha256);
                if (review.HasTerrainVisionExport)
                    actions.Add(new("Terrain Vision files", async token =>
                    {
                        var verified = await VerifyInitialAsync(project, review, token);
                        return await verified.Review.VerifyTerrainVisionExportAsync(project, token);
                    }));
            }
            return new(1, heading, caption, checkpoints, actions);

            void AddFile(string title, string relative, string? hash)
            {
                if (hash is not null)
                    actions.Add(new(title, async token =>
                    {
                        var verified = await VerifyInitialAsync(project, review, token);
                        return Path.GetFullPath(relative, verified.Review.DirectoryPath);
                    }));
            }
        }

        ImageryResultSection SurfaceResults(OpenSfmSurfaceRun? review, int stage, string heading)
        {
            if (review is null)
                return new(stage, heading, "No completed run yet.", results.BlockReason, []);
            List<ImageryResultLink> actions = [];
            if (CanOpenSurfaceReview(review) && review.Receipt.Artifacts is { } artifacts)
            {
                actions.Add(new("Review HTML", async token => (await VerifySurfaceAsync(project, review, stage, token)).Report));
                AddFile("Processing PDF", ImageryProcessingPdf);
                if (stage == 3)
                    AddFile("Raster validation", "engine/products/raster-validation.json");
                // Processing artifacts remain available for internal preview only. Never open a raw grid file as an export.
                if (HasAppliedShift)
                {
                    if (PhotogrammetryDeliverables.IsTiled(review))
                        AddShifted(stage == 2 ? "Open shifted cloud tiles" : "Open shifted raster tiles", null);
                    else if (stage == 2)
                    {
                        AddShifted("Open shifted LAS cloud", "Dense.las");
                        if (artifacts.ContainsKey("engine/undistorted/depthmaps/fused.laz"))
                            AddShifted("Open shifted LAZ cloud", "Dense.laz");
                    }
                    else
                    {
                        AddShifted("Open shifted DSM GeoTIFF", "DSM.tif");
                        AddShifted("Open shifted orthomosaic GeoTIFF", "Orthomosaic.tif");
                    }
                }

                void AddShifted(string title, string? file)
                {
                    actions.Add(new(title, async token =>
                    {
                        await VerifySurfaceAsync(project, review, stage, token);
                        string path = await PhotogrammetryDeliverables.PublishedPathAsync(project, stage, token)
                            ?? throw new InvalidDataException("Open Deliverables to publish the current shifted results first.");
                        return file is null ? path : Path.Combine(Path.GetDirectoryName(path)!, file);
                    }));
                }

                void AddFile(string title, string relative)
                {
                    if (artifacts.ContainsKey(relative))
                        actions.Add(new(title, async token =>
                        {
                            var verified = await VerifySurfaceAsync(project, review, stage, token);
                            return Path.GetFullPath(relative, verified.Review.DirectoryPath);
                        }));
                }
            }
            string? note = review.Receipt.State != OpenSfmSurfaceState.Review ? null
                : HasAppliedShift ? "Current registration required at export" : ShiftNotice();
            return new(stage, heading, SurfaceRunSummary(review), note, actions);
        }
    }

    private const string Step1ReviewHtml = "Review HTML";

    private static ImageryResultLink Step1ReportLink(PhotogrammetryProject project, OpenSfmStep1Session review,
        OpenSfmInitialRuntime? runtime) => runtime is not null && OpenSfmProjectQualityReport.CanRender(project, review)
        ? new("Quality report PDF", token => OpenSfmProjectQualityReport.RenderAsync(project, review, runtime, token))
        : Step1HtmlLink(project, review);

    private static ImageryResultLink Step1HtmlLink(PhotogrammetryProject project, OpenSfmStep1Session review) =>
        new(Step1ReviewHtml, async token => (await VerifyInitialAsync(project, review, token, projectDisplay: true)).Report);

    private static string ImageryCheckpointOutcome(OpenSfmStep1Receipt receipt, LinearUnit horizontalUnit, LinearUnit heightUnit)
    {
        string outcome = receipt.State switch
        {
            OpenSfmStep1State.CheckpointsPassed when receipt.CheckpointCount > 0 =>
                $"All {receipt.CheckpointCount:N0} independent checkpoints met the limits.",
            OpenSfmStep1State.CheckpointsFailed => "Independent checkpoint limits missed or one or more checkpoints could not be scored.",
            OpenSfmStep1State.Stale => "The previous checkpoint review is out of date.",
            _ when receipt.WithheldInputsSupplied || receipt.CheckpointCount > 0 || receipt.CheckpointSha256 is not null =>
                "Supplied independent checkpoints have no complete passing review.",
            _ => "No independent checkpoint score is available."
        };
        if (receipt.State is OpenSfmStep1State.CheckpointsPassed or OpenSfmStep1State.CheckpointsFailed && receipt.Limits is { } limits)
        {
            double horizontal = limits.HorizontalMetres / (double)CoordinateUnits.Convert(1m, horizontalUnit, LinearUnit.Meter);
            double vertical = limits.UpMetres / (double)CoordinateUnits.Convert(1m, heightUnit, LinearUnit.Meter);
            outcome += $" Limits {horizontal:0.####} {PhotoUnits.UnitLabel(horizontalUnit)} horizontal and " +
                $"{vertical:0.####} {PhotoUnits.UnitLabel(heightUnit)} vertical.";
        }
        return outcome;
    }

    private static async Task<(OpenSfmStep1Session Review, string Report)> VerifyInitialAsync(PhotogrammetryProject project,
        OpenSfmStep1Session chosen, CancellationToken token, bool projectDisplay = false)
    {
        var latest = await OpenSfmStep1Session.LatestAsync(project, token);
        if (latest is null || !SameResultRevision(chosen.DirectoryPath, chosen.Receipt.ReportSha256,
            latest.DirectoryPath, latest.Receipt.ReportSha256) ||
            chosen.Receipt.ProcessingPdfSha256 != latest.Receipt.ProcessingPdfSha256 ||
            chosen.Receipt.GeographicCameraCsvSha256 != latest.Receipt.GeographicCameraCsvSha256 ||
            chosen.Receipt.GridCameraCsvSha256 != latest.Receipt.GridCameraCsvSha256 ||
            chosen.Receipt.GridCameraReferenceSha256 != latest.Receipt.GridCameraReferenceSha256)
            throw new InvalidDataException("The Step 1 result changed. Reopen Imagery Results to view it.");
        return (latest, projectDisplay ? await latest.RenderProjectReviewAsync(project, token) : await latest.VerifyReviewAsync(token));
    }

    private static async Task<(OpenSfmSurfaceRun Review, string Report)> VerifySurfaceAsync(PhotogrammetryProject project,
        OpenSfmSurfaceRun chosen, int stage, CancellationToken token)
    {
        var snapshot = await OpenSfmSurfaceSession.StatusAsync(project, token);
        var latest = stage == 2 ? snapshot.Step2 : snapshot.Step3;
        if (latest is null || !SameResultRevision(chosen.DirectoryPath, chosen.Receipt.ReportSha256,
            latest.DirectoryPath, latest.Receipt.ReportSha256) || chosen.Receipt.Artifacts is not { } expected ||
            latest.Receipt.Artifacts is not { } actual || actual.Count != expected.Count ||
            expected.Any(item => !actual.TryGetValue(item.Key, out string? hash) || hash != item.Value))
            throw new InvalidDataException($"The Step {stage} result changed. Reopen Imagery Results to view it.");
        return (latest, await latest.VerifyReviewAsync(token));
    }

    private static bool SameResultRevision(string selected, string? selectedHash, string latest, string? latestHash) =>
        string.Equals(selected, latest, StringComparison.OrdinalIgnoreCase) && selectedHash == latestHash;

    private static Form CreateImageryResultsDialog(PhotogrammetryProject project, IReadOnlyList<ImageryResultSection> sections,
        int? stage)
    {
        var dialog = new Form
        {
            Text = "Imagery Results", AccessibleName = "Imagery Results", StartPosition = FormStartPosition.CenterParent,
            Size = new(930, 600), MinimumSize = new(770, 500), Font = DesktopTheme.UiFont, ForeColor = DesktopTheme.TextColor,
            BackColor = Color.White, ShowInTaskbar = false, AutoScaleMode = AutoScaleMode.Dpi
        };
        var life = new CancellationTokenSource();
        var tips = new ToolTip { ShowAlways = true };
        dialog.FormClosing += (_, _) => life.Cancel();
        dialog.Disposed += (_, _) => { tips.Dispose(); life.Dispose(); };
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Padding = new(16) };
        page.RowStyles.Add(new(SizeType.AutoSize));
        page.RowStyles.Add(new(SizeType.Percent, 100));
        page.RowStyles.Add(new(SizeType.AutoSize));
        page.Controls.Add(new Label { Text = project.Name, AutoSize = true, Font = DesktopTheme.WindowTitleFont,
            ForeColor = DesktopTheme.Navy, Margin = new(0, 0, 0, 13) }, 0, 0);

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
        var stack = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1 };
        stack.ColumnStyles.Add(new(SizeType.Percent, 100));
        scroll.Controls.Add(stack);
        page.Controls.Add(scroll, 0, 1);

        var feedback = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = DesktopTheme.SecondaryText, AccessibleName = "Result verification status" };
        var done = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        var folder = new Button { Text = "Open project folder", AutoSize = true };
        tips.SetToolTip(folder, "Open the local project folder in File Explorer.");
        folder.Click += async (_, _) => await OpenAsync(new("Project folder", _ =>
            Task.FromResult(Path.Combine(Path.GetDirectoryName(project.Path)!, project.Name))));
        var footer = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 3, Margin = new(0, 8, 0, 0) };
        footer.ColumnStyles.Add(new(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new(SizeType.AutoSize));
        footer.ColumnStyles.Add(new(SizeType.AutoSize));
        footer.Controls.Add(feedback, 0, 0);
        footer.Controls.Add(folder, 1, 0);
        footer.Controls.Add(done, 2, 0);
        page.Controls.Add(footer, 0, 2);
        dialog.Controls.Add(page);
        dialog.CancelButton = done;

        Control? stageToFocus = null;
        Control? linkToFocus = null;
        foreach (var section in sections)
        {
            var block = new GroupBox { Text = section.Title, AccessibleName = section.Title, Dock = DockStyle.Top,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new(0, 0, 0, 9), Padding = new(10, 6, 10, 8) };
            var content = new TableLayoutPanel { ColumnCount = 1, Dock = DockStyle.Top, AutoSize = true };
            var detail = new Label { AutoSize = true, MaximumSize = new(680, 0), Text = section.Summary,
                ForeColor = DesktopTheme.TextColor };
            content.Controls.Add(detail, 0, 0);
            if (section.CheckpointOrProductNote is string note)
                content.Controls.Add(new Label { Text = note, AutoSize = true, ForeColor = DesktopTheme.SecondaryText,
                    MaximumSize = new(680, 0) }, 0, 1);

            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new(0, 4, 0, 0) };
            foreach (var link in section.Links)
            {
                var button = new Button { Text = link.Caption, AutoSize = true, AccessibleDescription = $"Verify and open {link.Caption}." };
                tips.SetToolTip(button, button.AccessibleDescription);
                button.Click += async (_, _) => await OpenAsync(link);
                actions.Controls.Add(button);
            }
            if (actions.Controls.Count > 0)
                content.Controls.Add(actions, 0, 2);
            block.Controls.Add(content);
            stack.Controls.Add(block, 0, stack.RowCount++);
            if (stage == section.Stage)
            {
                block.BackColor = DesktopTheme.PanelColor;
                stageToFocus = block;
                linkToFocus = actions.Controls.Cast<Control>().FirstOrDefault();
            }
        }

        if (stageToFocus is { } focus)
            dialog.Shown += (_, _) => dialog.BeginInvoke(() =>
            {
                scroll.ScrollControlIntoView(focus);
                linkToFocus?.Focus();
            });
        return dialog;

        async Task OpenAsync(ImageryResultLink link)
        {
            if (!scroll.Enabled)
                return;
            CancellationToken token = life.Token;
            scroll.Enabled = folder.Enabled = false;
            feedback.Text = $"Verifying {link.Caption}…";
            try
            {
                string path = await link.Resolve(token);
                token.ThrowIfCancellationRequested();
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
                feedback.Text = path;
                tips.SetToolTip(feedback, path);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsReviewError(error))
            {
                if (!dialog.IsDisposed && !token.IsCancellationRequested)
                    feedback.Text = error.Message;
            }
            finally
            {
                if (!dialog.IsDisposed)
                    scroll.Enabled = folder.Enabled = true;
            }
        }
    }

    internal async Task<bool> RunImageryResultsSmokeAsync(string projectPath)
    {
        smokeMode = true;
        await OpenFromPathAsync(projectPath);
        if (!IsHandleCreated || current is not { } project)
            return false;
        var status = await OpenSfmSurfaceSession.StatusAsync(project);
        var sections = ImageryResultSections(project, status, initialRuntime, activeProjectGrid?.NativeUnit ?? LinearUnit.Meter);
        if (sections.Any(section => section.Links.Count == 0) ||
            (status.Step1?.Receipt.State == OpenSfmStep1State.CheckpointsFailed &&
             sections[0].CheckpointOrProductNote?.Contains("missed", StringComparison.Ordinal) != true))
            return false;
        foreach (var link in sections.SelectMany(section => section.Links))
            if (!Path.Exists(await link.Resolve(CancellationToken.None)))
                return false;
        bool shown = false;
        using var dialog = CreateImageryResultsDialog(project, sections, 3);
        dialog.Shown += (_, _) => { shown = dialog.IsHandleCreated && dialog.Visible; dialog.BeginInvoke(dialog.Close); };
        dialog.ShowDialog(this);
        return shown;
    }

    internal async Task<bool> RunProjectQualityReportSmokeAsync(string projectPath, string outputDirectory)
    {
        smokeMode = true;
        await OpenFromPathAsync(projectPath);
        if (!IsHandleCreated || current is not { } project || initialRuntime is not { } runtime)
            return false;
        var status = await OpenSfmSurfaceSession.StatusAsync(project);
        if (status.Step1 is not { } review)
            return false;
        VerifyCameraReviewSortingForSmoke(review.Receipt);
        var link = Step1ReportLink(project, review, runtime);
        var results = ImageryResultSections(project, status, runtime, activeProjectGrid?.NativeUnit ?? LinearUnit.Meter)[0];
        if (link.Caption != "Quality report PDF" || results.Links.FirstOrDefault()?.Caption != link.Caption)
            return false;
        string native = Path.Combine(review.DirectoryPath, "engine", "stats", "report.pdf");
        var originalBytes = await File.ReadAllBytesAsync(native);
        string reviewPath = await review.VerifyReviewAsync();
        var originalReview = await File.ReadAllBytesAsync(reviewPath);
        string receiptPath = Path.Combine(review.DirectoryPath, OpenSfmStep1Session.ReceiptName);
        var originalReceipt = await File.ReadAllBytesAsync(receiptPath);
        string output = Directory.CreateDirectory(outputDirectory).FullName;
        string projectReview = await Step1HtmlLink(project, review).Resolve(CancellationToken.None);
        string html = await File.ReadAllTextAsync(projectReview);
        if (projectReview != await Step1ReportLink(project, review, null).Resolve(CancellationToken.None) ||
            html.Contains("stats/report.pdf", StringComparison.OrdinalIgnoreCase) ||
            html.Contains("Archived Step 1 HTML", StringComparison.Ordinal) ||
            !html.Contains($"EPSG:{project.OutputReference!.HorizontalEpsg}", StringComparison.Ordinal))
            return false;
        string pdf = await link.Resolve(CancellationToken.None);
        if (Path.GetFileName(pdf) != OpenSfmProjectQualityReport.FileName ||
            pdf != await results.Links[0].Resolve(CancellationToken.None))
            return false;
        await project.VerifySavedRevisionAsync();
        await review.VerifyReviewAsync();
        var verifiedBytes = await File.ReadAllBytesAsync(native);
        var verifiedReview = await File.ReadAllBytesAsync(reviewPath);
        var verifiedReceipt = await File.ReadAllBytesAsync(receiptPath);
        if (!originalBytes.SequenceEqual(verifiedBytes) || !originalReview.SequenceEqual(verifiedReview) ||
            !originalReceipt.SequenceEqual(verifiedReceipt))
            return false;
        File.Copy(pdf, Path.Combine(output, OpenSfmProjectQualityReport.FileName));
        File.Copy(projectReview, Path.Combine(output, "displayed-step1-review.html"));
        File.Copy(Path.Combine(Path.GetDirectoryName(pdf)!, "quality-input.json"), Path.Combine(output, "quality-input.json"));
        File.WriteAllText(Path.Combine(output, "camera-review-sort.txt"),
            "All four numeric columns and the fit flag sort in both directions. The review preserves a registered camera override and locks unregistered cameras out.");
        return true;
    }

    private static void VerifyCameraReviewSortingForSmoke(OpenSfmStep1Receipt receipt)
    {
        OpenSfmCameraReviewRow[] sample =
        [
            new("far", true, 4, -2, null, .021),
            new("near", true, .012, -.12, .05, null),
            new("zero", true, 0, 0, .03, .02, DefaultIncluded: true, Included: true),
            new("unregistered", false, null, null, .025, .04)
        ];
        using var dialog = new Step1CameraReviewDialog(receipt with { CameraFitLimits = new(.08, .10) }, sample, null, true,
            LinearUnit.InternationalFoot, LinearUnit.Meter);
        var grid = dialog.CameraGrid;
        string[][] expected = [["zero", "near", "far"], ["far", "near", "zero"], ["unregistered", "zero", "near"], ["zero", "far", "unregistered"]];
        for (int offset = 0; offset < expected.Length; offset++)
        {
            int column = offset + 2;
            CheckSort(System.ComponentModel.ListSortDirection.Ascending, expected[offset]);
            CheckSort(System.ComponentModel.ListSortDirection.Descending, expected[offset].Reverse());

            void CheckSort(System.ComponentModel.ListSortDirection order, IEnumerable<string> names)
            {
                grid.Sort(grid.Columns[column], order);
                var ordered = grid.Rows.Cast<DataGridViewRow>().ToArray();
                if (ordered.Count(row => row.Cells[column].Value is null) != 1 ||
                    !ordered.Where(row => row.Cells[column].Value is decimal).Select(row => (string)row.Cells[0].Value!).SequenceEqual(names))
                    throw new InvalidOperationException($"{grid.Columns[column].HeaderText} did not sort {order} with numeric values and a blank cell.");
            }
        }
        var flag = grid.Columns.Cast<DataGridViewColumn>().Single(column => column.HeaderText == "Fit flag");
        foreach (var order in new[] { System.ComponentModel.ListSortDirection.Ascending, System.ComponentModel.ListSortDirection.Descending })
        {
            grid.Sort(flag, order);
            string[] flagged = grid.Rows.Cast<DataGridViewRow>().Select(row => row.Cells[flag.Index].Value)
                .OfType<string>().ToArray();
            string[] expectedFlags = ["Horizontal and vertical", "Vertical"];
            if (!flagged.SequenceEqual(order == System.ComponentModel.ListSortDirection.Ascending ? expectedFlags : expectedFlags.Reverse()))
                throw new InvalidOperationException($"The fit flags did not sort {order}.");
        }
        var include = grid.Columns.Cast<DataGridViewColumn>().Single(column => column.HeaderText == "Use in dense");
        var rejected = grid.Rows.Cast<DataGridViewRow>().Single(row => row.Cells[0].Value as string == "unregistered").Cells[include.Index];
        var flaggedCell = grid.Rows.Cast<DataGridViewRow>().Single(row => row.Cells[0].Value as string == "far").Cells[include.Index];
        if (!dialog.RetainedImages.SequenceEqual(["zero"]) || !rejected.ReadOnly || flaggedCell.ReadOnly)
            throw new InvalidOperationException("The camera review did not apply fit defaults or protect unregistered cameras.");
        flaggedCell.Value = true;
        if (!dialog.RetainedImages.ToHashSet(StringComparer.Ordinal).SetEquals(["zero", "far"]))
            throw new InvalidOperationException("The camera review did not retain the operator's override after sorting.");
    }

    private sealed record ImageryResultLink(string Caption, Func<CancellationToken, Task<string>> Resolve);
    private sealed record ImageryResultSection(int Stage, string Title, string Summary, string? CheckpointOrProductNote,
        IReadOnlyList<ImageryResultLink> Links);
}
