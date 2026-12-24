using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private readonly ToolStripMenuItem acceptInitial;
    private readonly Button runDense;
    private readonly ToolStripMenuItem openDenseReview;
    private readonly ToolStripMenuItem openDenseHistory;
    private readonly ToolStripMenuItem acceptDense;
    private readonly Button runProducts;
    private readonly ToolStripMenuItem openProductsReview;
    private readonly ToolStripMenuItem openProductsHistory;
    private readonly TreeNode denseNode = new("Step 2 · Dense reconstruction");
    private readonly TreeNode productsNode = new("Step 3 · DSM and orthomosaic");
    private OpenSfmSurfaceStatus? surfaceStatus;
    private string? surfaceReadIssue;
    private int? runningSurfaceStage;

    private void ResetProductReviews()
    {
        surfaceStatus = null;
        surfaceReadIssue = null;
    }

    private async Task RefreshProductReviewsAsync(PhotogrammetryProject project, CancellationToken token)
    {
        ResetProductReviews();
        try { surfaceStatus = await OpenSfmSurfaceSession.StatusAsync(project, token); }
        catch (Exception error) when (IsReviewError(error)) { surfaceReadIssue = error.Message; }
    }

    private void UpdateProductCommands(bool idle)
    {
        bool sourceReady = HasVerifiedStep1Photos();
        var stageStatus = surfaceStatus;
        bool hasRuntime = RuntimeForSurface() is not null;
        string? sparseBlock = AutomaticCheckpointBlock(initialReview?.Receipt);
        bool hasActiveStage = stageStatus?.Step2?.Receipt.State == OpenSfmSurfaceState.Running ||
            stageStatus?.Step3?.Receipt.State == OpenSfmSurfaceState.Running;
        bool denseReady = sparseBlock is null && !hasActiveStage &&
            (stageStatus?.CanRunStep2 == true || stageStatus?.CanAcceptStep1 == true);
        bool rasterReady = sparseBlock is null && !hasActiveStage &&
            (stageStatus?.CanRunStep3 == true || stageStatus?.CanAcceptStep2 == true);
        acceptInitial.Enabled = idle && sourceReady && sparseBlock is null && stageStatus?.CanAcceptStep1 == true;
        runDense.Enabled = idle && sourceReady && hasRuntime && denseReady;
        openDenseReview.Enabled = idle && sourceReady && CanOpenSurfaceReview(stageStatus?.Step2);
        openDenseHistory.Enabled = idle && stageStatus?.Step2 is not null;
        acceptDense.Enabled = idle && sourceReady && sparseBlock is null && stageStatus?.CanAcceptStep2 == true;
        runProducts.Enabled = idle && sourceReady && hasRuntime && rasterReady;
        openProductsReview.Enabled = idle && sourceReady && CanOpenSurfaceReview(stageStatus?.Step3);
        openProductsHistory.Enabled = idle && stageStatus?.Step3 is not null;

        string? denseInputReview = stageStatus is { CanAcceptStep1: true }
            ? "Review camera fit and accept the cameras for dense processing."
            : null;
        string? unavailable = surfaceReadIssue ?? (!sourceReady ? "Open an RTK project with verified included photographs." : null);
        UpdateNode(denseNode, 2, "Dense reconstruction", stageStatus?.Step2, stageStatus?.Step2Accepted == true, denseReady,
            sparseBlock ?? "Finish Step 1 before starting dense reconstruction.", unavailable, hasRuntime, denseInputReview);
        UpdateNode(productsNode, 3, "DSM and orthomosaic", stageStatus?.Step3, false, rasterReady,
            sparseBlock ?? "Finish Step 2 before creating raster products.", unavailable, hasRuntime);
        UpdateSavedSurfacePlan(2, stageStatus?.Step2);
        UpdateSavedSurfacePlan(3, stageStatus?.Step3);
    }

    private void UpdateNode(TreeNode node, int stage, string label, OpenSfmSurfaceRun? run, bool accepted, bool canRun,
        string requirement, string? unavailable, bool hasRuntime, string? readyDetail = null)
    {
        bool running = runningSurfaceStage == stage;
        string blocked = surfaceStatus?.BlockReason is { } reason && !string.IsNullOrWhiteSpace(reason) ? reason : requirement;
        string detail = running ? "Processing. Follow the live progress bar and Flight map." : unavailable ??
            (run is null ? canRun ? readyDetail ?? $"Ready for {label.ToLowerInvariant()} review." : blocked
                : SurfaceRunSummary(run));
        if (!running && unavailable is null && run is not null && !canRun)
            detail += $" {blocked}";
        if (!running && unavailable is null && canRun && !hasRuntime)
            detail += " " + RuntimeSetupIssue;
        bool currentAccepted = unavailable is null && accepted && run?.Receipt.State == OpenSfmSurfaceState.Review;
        if (!running && currentAccepted)
            detail += " Accepted for raster review.";
        if (!running && IsRetryableSurface(run))
            detail += run?.HasDenseCheckpointCandidate == true ? " A saved depth checkpoint is available for verification on restart." :
                " Continue processing uses verified saved work and repeats unfinished work.";
        if (unavailable is null && current is { } project)
        {
            try
            {
                string planned = stage == 2 ? DescribePlannedDepth(project) : DescribePlannedRaster(project);
                detail += $"{Environment.NewLine}{planned}";
            }
            catch (Exception error) when (IsReviewError(error))
            {
                detail += $"{Environment.NewLine}Saved options need review. {error.Message}";
            }
        }
        string caption = unavailable is not null ? label : currentAccepted ? "Accepted for raster review" :
            run is not null ? SurfaceCaption(run.Receipt.State) : canRun ? "Ready" : label;
        node.Text = $"Step {stage} · {label}" + (running ? " · Running" : caption == label ? "" : $" · {caption}");
        node.Tag = detail;
        node.ToolTipText = detail;
        if (node.IsSelected)
            stageDetail.Text = detail;
    }

    private string DescribePlannedDepth(PhotogrammetryProject project)
    {
        int count = initialReview?.Receipt.CameraCount ?? rtkPhotos.Count(photo => photo.Included);
        var settings = DensePlan(project);
        if (settings.SourceResolution is { } resolution)
            return settings.MatchOrthoTarget ? $"Plan · {count:N0} photos · Detail follows the ortho target. Fallback {resolution}." :
                $"Plan · {count:N0} photos · {resolution} depth detail · {DenseResolutionFraction(resolution)} of each original long edge.";
        string cap = $"{ConfiguredDenseImageSize(project):N0} px";
        return settings.MatchOrthoTarget ? $"Plan · {count:N0} photos · Detail follows the ortho target. Fallback {cap}." :
            $"Plan · {count:N0} photos · Image cap {cap}.";
    }

    private static string DenseResolutionFraction(OpenSfmDenseResolution resolution) => resolution switch
    {
        OpenSfmDenseResolution.Fast => "25%",
        OpenSfmDenseResolution.Moderate => "50%",
        OpenSfmDenseResolution.Max => "100%",
        _ => throw new ArgumentOutOfRangeException(nameof(resolution))
    };

    private string DescribePlannedRaster(PhotogrammetryProject project)
    {
        var settings = ReadStage3Plan(project) ?? OpenSfmProductSettings.ProjectDefault;
        string spacing = settings.GsdMultiplier is double multiplier ? $"{multiplier:0.###}× photo GSD" :
            settings.PixelSizeMetres is double size ? DescribeRasterSpacing(size, activeProjectGrid?.NativeUnit ?? LinearUnit.Meter) : "Native spacing";
        return $"Plan · DSM and orthomosaic · {spacing}.";
    }

    private static bool CanOpenSurfaceReview(OpenSfmSurfaceRun? run) =>
        run?.Receipt is { ReportSha256: not null, State: OpenSfmSurfaceState.Review };

    private static string SurfaceCaption(OpenSfmSurfaceState state) => state switch
    {
        OpenSfmSurfaceState.Review => "Ready to review",
        OpenSfmSurfaceState.Stale => "Out of date",
        _ => state.ToString()
    };

    private static string SurfaceRunSummary(OpenSfmSurfaceRun run) =>
        string.Join(" · ", new[] { SurfaceCaption(run.Receipt.State), run.Receipt.Summary, run.Receipt.Issue }
            .Where(value => !string.IsNullOrWhiteSpace(value)));

    private OpenSfmInitialRuntime? RuntimeForSurface()
    {
        if (surfaceStatus?.Step1?.Receipt.CanonicalOrderingTrial != true)
            return initialRuntime;
        return CanonicalRuntime();
    }

    private void AcceptInitialForDense()
    {
        if (current is not { } project || surfaceStatus is not { CanAcceptStep1: true, Step1: { } initial })
            return;
        _ = RunAsync("Verifying the Step 1 review input…", async token =>
        {
            if (!await AcceptStep1ForDenseAsync(project, initial, token, promptForFullRun: true))
                return;
            await RefreshProductReviewsAsync(project, token);
        });
    }

    private async Task<bool> AcceptStep1ForDenseAsync(PhotogrammetryProject project, OpenSfmStep1Session review,
        CancellationToken token, bool promptForFullRun = false)
    {
        if (AutomaticCheckpointBlock(review.Receipt) is { } blocked)
            throw new InvalidOperationException(blocked);
        var rows = await OpenSfmSurfaceSession.ReadCameraReviewAsync(project, review, token);
        string[]? selected = null;
        if (rows.Any(row => !row.Registered || !row.DefaultIncluded))
            selected = ShowStep1CameraReview(project, review, rows, allowAcceptance: true, token);
        else if (!promptForFullRun || ConfirmStageReviewInput("Accept for dense review", InitialStatus(review.Receipt),
            "Use this Step 1 run as the input for dense reconstruction?"))
            selected = rows.Select(row => row.ImageName).ToArray();
        if (selected is null)
        {
            status.Text = "Dense input unchanged. The Step 1 camera review is available.";
            return false;
        }

        await RecordStep1AcceptanceAsync(project, review, selected, token);
        return true;
    }

    private async Task RecordStep1AcceptanceAsync(PhotogrammetryProject project, OpenSfmStep1Session review,
        string[] selected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool partial = review.Receipt.State == OpenSfmStep1State.IncompleteRegistration;
        await OpenSfmSurfaceSession.AcceptStep1Async(project, review.DirectoryPath, token, allowPartialRegistration: partial,
            retainedImages: selected);
        status.Text = $"Accepted {selected.Length:N0} of {review.Receipt.CameraCount:N0} registered cameras for dense review.";
    }

    private bool CanReviewStep1Cameras() => HasVerifiedStep1Photos() && initialReview?.Receipt is
    {
        PublicFixture: false, CalibrationReviewSha256: not null, ReportSha256: not null,
        State: OpenSfmStep1State.AwaitingCheckpoints or OpenSfmStep1State.CheckpointsPassed or
            OpenSfmStep1State.CheckpointsFailed or OpenSfmStep1State.IncompleteRegistration
    };

    private Task ReviewStep1CamerasAsync(string? focusImageName = null)
    {
        if (current is not { } project || initialReview is not { } review || !CanReviewStep1Cameras())
            return Task.CompletedTask;
        bool canAccept = surfaceStatus is { Step1: { } currentInput } saved && (saved.CanAcceptStep1 || saved.Step1Accepted) &&
            string.Equals(currentInput.DirectoryPath, review.DirectoryPath, StringComparison.OrdinalIgnoreCase) &&
            AutomaticCheckpointBlock(review.Receipt) is null;
        return RunAsync("Verifying the Step 1 camera evidence…", async token =>
        {
            var rows = await OpenSfmSurfaceSession.ReadCameraReviewAsync(project, review, token);
            if (ShowStep1CameraReview(project, review, rows, canAccept, token, focusImageName) is { } selected)
            {
                await RecordStep1AcceptanceAsync(project, review, selected, token);
                await RefreshProductReviewsAsync(project, token);
            }
            else
                status.Text = InitialStatus(review.Receipt);
        });
    }

    private string[]? ShowStep1CameraReview(PhotogrammetryProject project, OpenSfmStep1Session review,
        IReadOnlyList<OpenSfmCameraReviewRow> rows, bool allowAcceptance, CancellationToken token, string? focusImageName = null)
    {
        token.ThrowIfCancellationRequested();
        var paths = rtkAudits.Values.Where(item => item is { Issue: null, VerifiedPath: not null } && item.Photo.Included)
            .ToDictionary(item => item.Photo.ImageName, item => item.VerifiedPath!, StringComparer.Ordinal);
        using var reportLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var dialog = new Step1CameraReviewDialog(review.Receipt, rows, Step1ReportLink(project, review, initialRuntime),
            allowAcceptance, activeProjectGrid?.NativeUnit ?? LinearUnit.Meter,
            project.OutputReference?.HeightUnit ?? LinearUnit.Meter, focusImageName, paths, reportLifetime.Token);
        var result = dialog.ShowDialog(this);
        reportLifetime.Cancel();
        return result == DialogResult.OK ? dialog.RetainedImages : null;
    }

    private void AcceptDenseForRasters()
    {
        if (current is not { } project || surfaceStatus is not { CanAcceptStep2: true, Step2: { } dense })
            return;
        if (!ConfirmStageReviewInput("Accept for raster review", SurfaceRunSummary(dense),
                "Use this Step 2 result as the input for raster processing?"))
            return;
        _ = RunAsync("Verifying the Step 2 review input…", async token =>
        {
            await OpenSfmSurfaceSession.AcceptStep2Async(project, dense.DirectoryPath, token);
            await RefreshProductReviewsAsync(project, token);
            status.Text = "Accepted the Step 2 input for raster review.";
        });
    }

    private bool ConfirmStageReviewInput(string title, string summary, string question) =>
        MessageBox.Show(this, $"{summary}\n\n{question}\n\nAcceptance records the input for review processing. Survey qualification is separate.",
            title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private void StartDense() => _ = StartDenseAsync();

    private Task StartDenseAsync()
    {
        if (current is not { } project || RuntimeForSurface() is not { } runtime || !runDense.Enabled ||
            surfaceStatus is not { Step1: { } initial } saved)
            return Task.CompletedTask;
        return ProcessSurfaceAsync(project, 2, async (progress, live, token) =>
        {
            var selection = await ChooseDenseSettingsAsync(project, ActiveResourceLimits, token);
            RecordDenseTarget(selection);
            Action<PhotogrammetryProcessingEvidence>? processingEvidence = null;
            return await OpenSfmSurfaceSession.RunStep2Async(project, runtime, selection.Settings, progress, token, initial.DirectoryPath, live,
                processingEvidence);
        }, saved.Step1Accepted ? null : token => AcceptStep1ForDenseAsync(project, initial, token));
    }

    private void StartProducts() => _ = StartProductsAsync();

    private Task StartProductsAsync()
    {
        if (current is not { } project || RuntimeForSurface() is not { } runtime || !runProducts.Enabled ||
            surfaceStatus is not { Step2: { } dense } saved)
            return Task.CompletedTask;
        return ProcessSurfaceAsync(project, 3, async (progress, live, token) =>
        {
            var settings = (ReadStage3Plan(project) ?? OpenSfmProductSettings.ProjectDefault) with { Resources = ActiveResourceLimits };
            if (!saved.Step2Accepted)
                await OpenSfmSurfaceSession.AcceptStep2Async(project, dense.DirectoryPath, token);
            Action<PhotogrammetryProcessingEvidence>? processingEvidence = null;
            return await OpenSfmSurfaceSession.RunStep3Async(project, runtime, settings, progress, token, dense.DirectoryPath, live,
                processingEvidence);
        }, token => CheckRasterDetailAsync(project, dense, checkChangedDenseSize: true, token));
    }

    private async Task<bool> CheckRasterDetailAsync(PhotogrammetryProject project, OpenSfmSurfaceRun dense,
        bool checkChangedDenseSize, CancellationToken token)
    {
        double? custom = ReadStage3Plan(project)?.PixelSizeMetres;
        int? configured = ConfiguredDenseImageSize(project);
        if (!checkChangedDenseSize && custom is null)
            return true;
        var detail = await OpenSfmSurfaceSession.ReadRasterPlanningAsync(project, token);
        if (detail.DenseRevision is null || detail.DenseRevision != Path.GetFileName(dense.DirectoryPath))
            return true;
        LinearUnit units = activeProjectGrid?.NativeUnit ?? LinearUnit.Meter;
        string? issue = null;
        if (checkChangedDenseSize && PlanChanged(project, 2, dense.Receipt.StartedUtc))
        {
            const string next = "Choose Run Steps 1–3 to apply the new detail using your accepted Step 1 result.";
            var plan = DensePlan(project);
            if (plan.SourceResolution is { } relative)
                issue = plan.MatchOrthoTarget ? $"Step 2 predates the saved ortho target depth settings. {next}" :
                    $"Step 2 predates the saved {relative} depth preset. {next}";
            else if (configured is int planned && detail.EffectiveDenseImageSize is int effective && effective != planned)
                issue = $"Step 2 used {effective:N0} px and your current settings call for {planned:N0} px. {next}";
        }
        if (issue is null && custom is double requested && detail.NativePixelSizeMetres is double native && requested < native * (1 - 1e-9))
            issue = $"The custom target is {DescribeRasterSpacing(requested, units)}. The finest measured spacing from the current depths is {DescribeRasterSpacing(native, units)}. " +
                "In Ortho settings, choose Native to use these depths now, or increase the image dimension in Dense settings and rerun Step 2 first.";
        if (issue is null)
            return true;
        status.Text = issue;
        audit.AppendText($"\r\n{issue}");
        if (!smokeMode)
            MessageBox.Show(this, issue, "Orthomosaic detail", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return false;
    }

    private static string DescribeRasterSpacing(double metres, LinearUnit unit)
    {
        double projectValue = metres / (double)CoordinateUnits.Convert(1m, unit, LinearUnit.Meter);
        string grid = $"{projectValue:0.#####} {PhotoUnits.UnitLabel(unit)}/px";
        return unit == LinearUnit.Meter ? grid : $"{grid} ({metres / 0.0254:0.##} in/px)";
    }

    private Task ProcessSurfaceAsync(PhotogrammetryProject project, int stage,
        Func<IProgress<string>, IProgress<PhotogrammetrySurfaceProgress>, CancellationToken, Task<OpenSfmSurfaceRun>> process,
        Func<CancellationToken, Task<bool>>? prepare = null) =>
        RunAsync($"Preparing Step {stage}…", async token =>
        {
            var progress = new Progress<string>(message =>
            {
                if (runningSurfaceStage == stage)
                    status.Text = message;
            });
            try
            {
                if (prepare is not null && !await prepare(token))
                    return;
                var result = await RunObservedSurfaceAsync(stage, live => process(progress, live, token), token);
                status.Text = SurfaceRunSummary(result);
                audit.Lines = [.. audit.Lines, "", status.Text, result.DirectoryPath];
                await PublishSurfaceDeliverableAsync(project, result, token);
            }
            finally
            {
                if (!closeAfterOperation)
                {
                    await RefreshProductReviewsAsync(project, CancellationToken.None);
                    UpdateProductCommands(idle: false);
                }
            }
        });

    private void OpenSurfaceReview(int stage)
    {
        var selected = stage == 2 ? surfaceStatus?.Step2 : surfaceStatus?.Step3;
        if (current is not { } project || selected is null || !CanOpenSurfaceReview(selected))
            return;
        _ = RunAsync($"Verifying the Step {stage} review…", async token =>
        {
            await RefreshProductReviewsAsync(project, token);
            var review = stage == 2 ? surfaceStatus?.Step2 : surfaceStatus?.Step3;
            if (review is null || !CanOpenSurfaceReview(review))
                throw new InvalidDataException(surfaceReadIssue ?? $"The Step {stage} review is unavailable or out of date.");
            if (!string.Equals(selected.DirectoryPath, review.DirectoryPath, StringComparison.OrdinalIgnoreCase) ||
                selected.Receipt.ReportSha256 != review.Receipt.ReportSha256)
                throw new InvalidDataException($"The Step {stage} review changed. Select Open Step {stage} review again to view the current revision.");
            string path = await review.VerifyReviewAsync(token);
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
                status.Text = SurfaceRunSummary(review);
            }
            catch (Win32Exception error)
            {
                throw new IOException($"Windows could not open the Step {stage} review.", error);
            }
        });
    }

    private void OpenSurfaceHistory(int stage)
    {
        var run = stage == 2 ? surfaceStatus?.Step2 : surfaceStatus?.Step3;
        if (run is null)
            return;
        _ = RunAsync($"Opening Step {stage} run history…", _ =>
        {
            string? history = Path.GetDirectoryName(run.DirectoryPath);
            if (history is null || !Directory.Exists(history))
                throw new DirectoryNotFoundException($"The Step {stage} history folder is unavailable.");
            Process.Start(new ProcessStartInfo(history) { UseShellExecute = true })?.Dispose();
            status.Text = $"Opened the Step {stage} run folder.";
            return Task.CompletedTask;
        });
    }

    internal async Task<bool> RunSurfaceReviewSmokeAsync(string projectPath)
    {
        smokeMode = true;
        await OpenFromPathAsync(projectPath);
        if (!IsHandleCreated || !openDenseReview.Enabled || !openProductsReview.Enabled ||
            !openDenseHistory.Enabled || !openProductsHistory.Enabled ||
            surfaceStatus is not { Step1Accepted: true, Step2Accepted: true, Step2: { } dense, Step3: { } products })
            return false;
        return File.Exists(await dense.VerifyReviewAsync()) && File.Exists(await products.VerifyReviewAsync());
    }

    private sealed class Step1CameraReviewDialog : Form
    {
        internal DataGridView CameraGrid { get; }
        private readonly DataGridViewCheckBoxColumn denseSelection = new()
        {
            HeaderText = "Use in dense", Width = 96, SortMode = DataGridViewColumnSortMode.Automatic
        };
        internal string[] RetainedImages => CameraGrid.Rows.Cast<DataGridViewRow>()
            .Where(row => row.Cells[denseSelection.Index].Value is true)
            .Select(row => ((OpenSfmCameraReviewRow)row.Tag!).ImageName).ToArray();

        public Step1CameraReviewDialog(OpenSfmStep1Receipt receipt, IReadOnlyList<OpenSfmCameraReviewRow> rows,
            ImageryResultLink? report, bool allowAcceptance, LinearUnit horizontalUnit, LinearUnit heightUnit,
            string? focusImageName = null, IReadOnlyDictionary<string, string>? photoPaths = null, CancellationToken token = default)
        {
            Text = "Step 1 camera review";
            ClientSize = new(1160, 630);
            MinimumSize = new(780, 430);
            Font = DesktopTheme.UiFont;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.Dpi;

            var limits = OpenSfmSurfaceSession.CameraFitLimits(receipt);
            int missing = rows.Count(row => !row.Registered);
            int registered = rows.Count - missing;
            int flagged = rows.Count(row => row.Registered &&
                OpenSfmSurfaceSession.CameraFitWarning(row.HorizontalResidualMetres, row.UpResidualMetres, limits) is not null);
            string horizontalLabel = PhotoUnits.UnitLabel(horizontalUnit);
            string heightLabel = PhotoUnits.UnitLabel(heightUnit);
            string limitText = $"Camera fit limits are {DisplayValue(limits.HorizontalMetres, horizontalUnit):0.0000} {horizontalLabel} horizontal " +
                $"and {DisplayValue(limits.UpMetres, heightUnit):0.0000} {heightLabel} absolute Up.";
            string checkpoint = AutomaticCheckpointBlock(receipt) ?? CheckpointSummary(receipt);
            var heading = new TextBox
            {
                ReadOnly = true, Multiline = true, TabStop = false, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None,
                BackColor = SystemColors.Control, ForeColor = DesktopTheme.TextColor, ScrollBars = ScrollBars.Vertical,
                Text = $"{registered:N0} of {rows.Count:N0} photos registered. {flagged:N0} flagged for fit review. {limitText}\r\n" +
                    "Fit measures the shift from the imported RTK position. Accurate geolocation weights positions during adjustment. Up is signed.\r\n" +
                    "Flagged cameras start unchecked. Review the original photo and change Use in dense if appropriate. Unregistered photos stay excluded.\r\n" +
                    $"Prior σ shows reported RTK uncertainty. {checkpoint}"
            };
            var grid = new DataGridView
            {
                Dock = DockStyle.Fill, AccessibleName = "Camera registration, RTK fit and prior uncertainty",
                ReadOnly = !allowAcceptance, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false, RowHeadersVisible = false, AutoGenerateColumns = false,
                MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
            };
            CameraGrid = grid;
            AddColumn("Image", 280, fill: true);
            AddColumn("Registration", 110);
            AddColumn($"Horizontal fit ({horizontalLabel})", 115, numeric: true);
            AddColumn($"Up fit ({heightLabel})", 95, numeric: true);
            AddColumn($"Horizontal prior σ ({horizontalLabel})", 125, numeric: true);
            AddColumn($"Up prior σ ({heightLabel})", 110, numeric: true);
            AddColumn("Fit flag", 130);
            grid.Columns.Add(denseSelection);
            int focusRow = -1;
            foreach (var row in rows.OrderBy(row => row.Registered).ThenBy(row => row.DefaultIncluded)
                         .ThenBy(row => row.ImageName, StringComparer.OrdinalIgnoreCase))
            {
                int added = grid.Rows.Add();
                var item = grid.Rows[added];
                item.Tag = row;
                item.Cells[0].Value = row.ImageName;
                item.Cells[1].Value = row.Registered ? "Registered" : "Unregistered";
                item.Cells[2].Value = DisplayValue(row.HorizontalResidualMetres, horizontalUnit);
                item.Cells[3].Value = DisplayValue(row.UpResidualMetres, heightUnit);
                item.Cells[4].Value = DisplayValue(row.HorizontalPriorSigmaMetres, horizontalUnit);
                item.Cells[5].Value = DisplayValue(row.UpPriorSigmaMetres, heightUnit);
                string? warning = row.Registered
                    ? OpenSfmSurfaceSession.CameraFitWarning(row.HorizontalResidualMetres, row.UpResidualMetres, limits) : null;
                item.Cells[6].Value = warning;
                if (warning is not null)
                    item.Cells[6].Style.BackColor = Color.LemonChiffon;
                item.Cells[denseSelection.Index].Value = row.Registered && row.Included;
                item.Cells[denseSelection.Index].ReadOnly = !row.Registered || !allowAcceptance;
                if (row.ImageName.Equals(focusImageName, StringComparison.Ordinal))
                    focusRow = added;
            }
            if (focusRow >= 0)
                Shown += (_, _) =>
                {
                    grid.CurrentCell = grid.Rows[focusRow].Cells[0];
                    grid.FirstDisplayedScrollingRowIndex = focusRow;
                    grid.Focus();
                };

            var close = new Button { Text = allowAcceptance ? "Cancel" : "Close", DialogResult = DialogResult.Cancel, AutoSize = true };
            var saveSelection = new Button { DialogResult = DialogResult.OK, AutoSize = true, Visible = allowAcceptance };
            var fitDefaults = new Button { Text = "Use fit defaults", AutoSize = true, Visible = allowAcceptance };
            var openPhoto = new Button { Text = "Open selected photo", AutoSize = true };
            var openReport = new Button { Text = report?.Caption == Step1ReviewHtml ? "Open Step 1 review HTML" : "Open Step 1 report",
                AutoSize = true, Enabled = report is not null };
            openReport.Click += async (_, _) =>
            {
                if (report is null)
                    return;
                openReport.Enabled = false;
                string caption = openReport.Text;
                openReport.Text = "Preparing report…";
                try
                {
                    string path = await report.Resolve(token);
                    if (!IsDisposed && !token.IsCancellationRequested)
                        Launch(path);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception error) when (IsReviewError(error)) { ShowError(error); }
                finally
                {
                    if (!IsDisposed)
                    {
                        openReport.Text = caption;
                        openReport.Enabled = true;
                    }
                }
            };
            openPhoto.Click += (_, _) =>
            {
                if (SelectedPhoto() is { } path)
                    Launch(path);
            };
            fitDefaults.Click += (_, _) =>
            {
                foreach (DataGridViewRow item in grid.Rows)
                    if (item.Tag is OpenSfmCameraReviewRow { Registered: true } row)
                        item.Cells[denseSelection.Index].Value = row.DefaultIncluded;
                UpdateSelection();
            };
            grid.CurrentCellDirtyStateChanged += (_, _) =>
            {
                if (grid.IsCurrentCellDirty && grid.CurrentCell?.ColumnIndex == denseSelection.Index)
                    grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            grid.CellValueChanged += (_, args) =>
            {
                if (args.ColumnIndex == denseSelection.Index)
                    UpdateSelection();
            };
            grid.SelectionChanged += (_, _) => openPhoto.Enabled = SelectedPhoto() is not null;
            UpdateSelection();
            openPhoto.Enabled = SelectedPhoto() is not null;
            var actions = new FlowLayoutPanel
            {
                AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false
            };
            actions.Controls.Add(close);
            actions.Controls.Add(saveSelection);
            actions.Controls.Add(fitDefaults);
            actions.Controls.Add(openReport);
            actions.Controls.Add(openPhoto);
            CancelButton = close;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(12), ColumnCount = 1, RowCount = 3 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 105));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(heading, 0, 0);
            layout.Controls.Add(grid, 0, 1);
            layout.Controls.Add(actions, 0, 2);
            Controls.Add(layout);

            static decimal? DisplayValue(double? metres, LinearUnit unit) =>
                metres is { } value ? CoordinateUnits.Convert((decimal)value, LinearUnit.Meter, unit) : null;

            string? SelectedPhoto() => grid.CurrentRow?.Tag is OpenSfmCameraReviewRow row && photoPaths is not null &&
                photoPaths.TryGetValue(row.ImageName, out string? path) ? path : null;

            void UpdateSelection()
            {
                int retained = RetainedImages.Length;
                saveSelection.Text = $"Accept {retained:N0} for dense";
                saveSelection.Enabled = allowAcceptance && retained >= 3;
            }

            void Launch(string path)
            {
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
                catch (Win32Exception error) { ShowError(error); }
            }

            void ShowError(Exception error)
            {
                if (!IsDisposed)
                    MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            void AddColumn(string label, int width, bool fill = false, bool numeric = false)
            {
                var column = new DataGridViewTextBoxColumn
                {
                    HeaderText = label, Width = width, MinimumWidth = 70, ReadOnly = true,
                    SortMode = DataGridViewColumnSortMode.Automatic,
                    ValueType = numeric ? typeof(decimal) : typeof(string)
                };
                if (fill)
                    column.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
                if (numeric)
                {
                    column.DefaultCellStyle.Format = "0.000";
                    column.DefaultCellStyle.NullValue = "—";
                    column.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
                }
                grid.Columns.Add(column);
            }
        }
    }

    private sealed class DenseReviewSettingsDialog : Form
    {
        private readonly NumericUpDown imageSize = new()
        {
            AccessibleName = "Maximum dense image dimension in pixels", Minimum = 320, Maximum = 3200,
            Value = OpenSfmDenseDetailPlanning.DefaultImageSize, Increment = 100, Width = 100, ThousandsSeparator = true
        };
        private readonly CheckBox customSize = new() { Text = "Custom image limit", AutoSize = true };
        private readonly DataGridView presets = new()
        {
            Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, MultiSelect = false, ReadOnly = true,
            RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, BackgroundColor = Color.White,
            AccessibleName = "Image detail choices and estimated ortho resolution"
        };
        private readonly TextBox horizontalCrs = new()
        {
            AccessibleName = "Optional projected horizontal EPSG code", PlaceholderText = "Automatic local UTM", Dock = DockStyle.Fill
        };
        private readonly CheckBox exportLaz = new() { Text = "Also write compressed LAZ", AutoSize = true };
        private readonly CheckBox matchOrthoTarget = new() { Text = "Choose detail from the ortho target", AutoSize = true };
        private readonly Label effective = new() { AutoSize = true, MaximumSize = new(710, 0), ForeColor = DesktopTheme.SecondaryText };
        private readonly TableLayoutPanel layout;
        private readonly FlowLayoutPanel standaloneActions;
        private readonly Action refreshPreview;
        private readonly OpenSfmDenseDetailPlanning? detailPlanning;
        private OpenSfmDenseResolution? sourceResolution;
        private int? previewGpuLimit;
        private bool settingChoice;
        private bool restoreEmbeddedChoice;

        internal event EventHandler? EditorChanged;

        internal bool EditorValid => string.IsNullOrWhiteSpace(horizontalCrs.Text) ||
            int.TryParse(EpsgCode, NumberStyles.None, CultureInfo.InvariantCulture, out int code) && code > 0;

        internal int? EffectiveImageSize => sourceResolution is { } relative
            ? detailPlanning?.EvaluateRelative(relative, previewGpuLimit)?.EffectiveImageSize
            : AppliedCap(decimal.ToInt32(imageSize.Value));

        public OpenSfmDenseSettings Settings => new(decimal.ToInt32(imageSize.Value),
            string.IsNullOrWhiteSpace(horizontalCrs.Text) ? null : $"EPSG:{EpsgCode}", exportLaz.Checked,
            MatchOrthoTarget: matchOrthoTarget.Checked, SourceResolution: sourceResolution);

        internal Control DetachEditor()
        {
            restoreEmbeddedChoice = true;
            standaloneActions.Hide();
            Controls.Remove(layout);
            return layout;
        }

        internal void SetPreviewGpuLimit(int? limit)
        {
            if (previewGpuLimit == limit)
                return;
            previewGpuLimit = limit;
            refreshPreview();
        }

        private int AppliedCap(int limit) => Math.Min(limit, previewGpuLimit ?? limit);

        private string EpsgCode
        {
            get
            {
                string code = horizontalCrs.Text.Trim();
                return code.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase) ? code[5..].Trim() : code;
            }
        }

        public DenseReviewSettingsDialog(PhotogrammetryOutputReference? outputReference, int? maximumGpuDimension,
            OpenSfmDenseSettings? definition = null, OpenSfmDenseDetailPlanning? planning = null, LinearUnit units = LinearUnit.Meter,
            bool sourceRelativeChoices = false)
        {
            detailPlanning = planning;
            previewGpuLimit = maximumGpuDimension;
            bool sourceChoices = sourceRelativeChoices || definition?.SourceResolution is not null;
            var initialResolution = definition is null && sourceChoices ? OpenSfmDenseResolution.Moderate : definition?.SourceResolution;
            sourceResolution = initialResolution;
            Text = "Step 2 · Dense detail";
            ClientSize = new(752, 460);
            Font = DesktopTheme.UiFont;
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterParent;
            MinimumSize = new(680, 450);
            MinimizeBox = false;
            if (definition is { } saved)
            {
                imageSize.Value = saved.MaximumImageSize;
                horizontalCrs.Text = outputReference is null ? saved.OutputHorizontalCrs ?? "" : "";
                exportLaz.Checked = saved.ExportLaz;
                matchOrthoTarget.Checked = saved.MatchOrthoTarget;
            }
            layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(12), ColumnCount = 2, RowCount = 9 };
            layout.ColumnStyles.Add(new(SizeType.Absolute, 195));
            layout.ColumnStyles.Add(new(SizeType.Percent, 100));
            layout.RowStyles.Add(new(SizeType.AutoSize));
            layout.RowStyles.Add(new(SizeType.AutoSize));
            layout.RowStyles.Add(new(SizeType.Percent, 100));
            var description = new Label
            {
                AutoSize = true, Dock = DockStyle.Fill, MaximumSize = new(710, 0),
                Text = DescribeInputs(planning)
            };
            layout.Controls.Add(description, 0, 0);
            layout.SetColumnSpan(description, 2);
            var explanation = new Label
            {
                AutoSize = true, Dock = DockStyle.Fill, MaximumSize = new(710, 0), ForeColor = DesktopTheme.SecondaryText,
                Text = "OpenSfM estimates a depth map for each eligible camera from overlapping photos, then combines the cleaned maps into a dense cloud. " +
                    (sourceChoices ? "Each preset scales each original’s longer edge. The workstation ceiling still applies. " :
                        "The image limit caps the longer edge of each view. ") +
                    "Pixel load compares image area with Fast. Prior time is from a comparable saved run."
            };
            layout.Controls.Add(explanation, 0, 1);
            layout.SetColumnSpan(explanation, 2);

            AddColumn("Detail", 104);
            AddColumn(sourceChoices ? "Source scale" : "Image limit", 80);
            AddColumn(sourceChoices ? "Applied long edge" : "Applied cap", sourceChoices ? 117 : 80);
            AddColumn("Native ortho spacing", 155);
            AddColumn("Pixels vs Fast", 85);
            AddColumn("Prior depth time", 95);
            presets.RowTemplate.Height = 25;
            if (sourceChoices)
            {
                foreach (var preset in Enum.GetValues<OpenSfmDenseResolution>())
                {
                    string name = preset.ToString();
                    int row = presets.Rows.Add(name, DenseResolutionFraction(preset));
                    presets.Rows[row].Tag = preset;
                }
                if (initialResolution is null && definition is { } legacy)
                    presets.Rows[presets.Rows.Add("Previously saved", $"{legacy.MaximumImageSize:N0} px cap")].Tag = legacy.MaximumImageSize;
            }
            else
            {
                foreach (var preset in OpenSfmDenseDetailPlanning.Presets)
                {
                    string name = preset.MaximumImageSize == OpenSfmDenseDetailPlanning.DefaultImageSize ? $"{preset.Name} (default)" : preset.Name;
                    presets.Rows[presets.Rows.Add(name, $"{preset.MaximumImageSize:N0} px")].Tag = preset.MaximumImageSize;
                }
            }
            refreshPreview = RefreshPreview;
            layout.Controls.Add(presets, 0, 2);
            layout.SetColumnSpan(presets, 2);

            layout.Controls.Add(customSize, 0, 3);
            layout.Controls.Add(imageSize, 1, 3);
            layout.Controls.Add(effective, 0, 4);
            layout.SetColumnSpan(effective, 2);
            int initialSize = decimal.ToInt32(imageSize.Value);
            SetInitialChoice();
            RefreshPreview();
            Shown += (_, _) => SetInitialChoice();
            layout.VisibleChanged += (_, _) =>
            {
                if (!restoreEmbeddedChoice || !layout.Visible || layout.FindForm() is not { IsHandleCreated: true } owner)
                    return;
                restoreEmbeddedChoice = false;
                owner.BeginInvoke((Action)SetInitialChoice);
            };
            presets.SelectionChanged += (_, _) =>
            {
                if (!settingChoice && presets.SelectedRows.Count == 1)
                {
                    settingChoice = true;
                    object? selected = presets.SelectedRows[0].Tag;
                    sourceResolution = selected as OpenSfmDenseResolution?;
                    if (sourceResolution.HasValue)
                        matchOrthoTarget.Checked = false;
                    customSize.Checked = false;
                    if (selected is int limit)
                        imageSize.Value = limit;
                    imageSize.Enabled = false;
                    settingChoice = false;
                    UpdateEffective();
                }
            };
            customSize.CheckedChanged += (_, _) =>
            {
                if (settingChoice)
                    return;
                imageSize.Enabled = customSize.Checked;
                if (customSize.Checked)
                {
                    sourceResolution = null;
                    presets.ClearSelection();
                    imageSize.Focus();
                }
                else
                {
                    object preferred = sourceChoices ? OpenSfmDenseResolution.Moderate : decimal.ToInt32(imageSize.Value);
                    var choice = presets.Rows.Cast<DataGridViewRow>().FirstOrDefault(row => Equals(row.Tag, preferred)) ??
                        presets.Rows[3];
                    presets.CurrentCell = choice.Cells[0];
                    choice.Selected = true;
                }
                UpdateEffective();
            };
            imageSize.ValueChanged += (_, _) => UpdateEffective();
            matchOrthoTarget.CheckedChanged += (_, _) => UpdateEffective();
            exportLaz.CheckedChanged += (_, _) => EditorChanged?.Invoke(this, EventArgs.Empty);
            UpdateEffective();
            layout.Controls.Add(matchOrthoTarget, 0, 5);
            layout.SetColumnSpan(matchOrthoTarget, 2);
            if (outputReference is not null)
            {
                var reference = new Label { Text = SurfaceOutputDescription(outputReference), AutoSize = true, ForeColor = DesktopTheme.SecondaryText };
                layout.Controls.Add(reference, 0, 6);
                layout.SetColumnSpan(reference, 2);
            }
            else
            {
                layout.Controls.Add(new Label { Text = "Horizontal EPSG code (optional)", AutoSize = true }, 0, 6);
                layout.Controls.Add(horizontalCrs, 1, 6);
            }
            layout.Controls.Add(exportLaz, 0, 7);
            layout.SetColumnSpan(exportLaz, 2);
            var start = new Button { Text = "Save settings", AutoSize = true, DialogResult = DialogResult.OK };
            var close = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
            standaloneActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
            standaloneActions.Controls.AddRange([close, start]);
            layout.Controls.Add(standaloneActions, 0, 8);
            layout.SetColumnSpan(standaloneActions, 2);
            Controls.Add(layout);
            AcceptButton = start;
            CancelButton = close;
            start.Enabled = EditorValid;
            horizontalCrs.TextChanged += (_, _) =>
            {
                start.Enabled = EditorValid;
                EditorChanged?.Invoke(this, EventArgs.Empty);
            };

            string DescribeEstimate(OpenSfmDenseDetailEstimate? estimate) => estimate?.EstimatedNativeSpacingMetres is double spacing
                ? $"{(estimate.Basis == OpenSfmDenseDetailBasis.MeasuredRaster ? "Measured" : "About")} {DescribeRasterSpacing(spacing, units)}"
                : planning?.PhotoGsdMetres is null ? "Pending Step 1 GSD" : "Estimate unavailable";

            void AddColumn(string label, float weight) => presets.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = label, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable,
                MinimumWidth = 68
            });

            string DescribeInputs(OpenSfmDenseDetailPlanning? data)
            {
                if (data is null || data.PhotoCount == 0)
                    return "Verify the original photos and run Step 1 to estimate native ortho spacing.";
                string source = $"{data.PhotoCount:N0} {(data.UsesRegisteredPhotos ? "registered" : "admitted")} photos";
                if (data.MinimumPhotoLongEdge is int min && data.MaximumPhotoLongEdge is int max && min > 0)
                    source += min == max ? $" · {max:N0} px longer edge" : $" · {min:N0}–{max:N0} px longer edges";
                source += data.PhotoGsdMetres is double gsd ? $" · Step 1 photo GSD {DescribeRasterSpacing(gsd, units)}" :
                    $" · {data.EvidenceIssue ?? "Run Step 1 for ground spacing"}";
                if (!sourceChoices && data.ReferenceNativeSpacingMetres is double reference && data.ReferenceImageSize is int dimension)
                    source += $"\nEstimates use the verified raster at {dimension:N0} px ({DescribeRasterSpacing(reference, units)} native).";
                else if (data.PhotoGsdMetres.HasValue)
                    source += "\nEstimates scale the Step 1 photo GSD by the amount of image detail retained.";
                if (data.ReferenceDepthTime is TimeSpan observed && data.ReferenceDepthImageSize is int depthCap)
                    source += $"\nLatest comparable depth run took {DescribeDepthTime(observed)} at {depthCap:N0} px.";
                return source;
            }

            void UpdateEffective()
            {
                var estimate = sourceResolution is { } relative ? planning?.EvaluateRelative(relative, previewGpuLimit) :
                    planning?.Evaluate(decimal.ToInt32(imageSize.Value), previewGpuLimit);
                string retained = estimate?.RetainedPixelFraction is double fraction ? $" · {fraction:P0} of source pixels" : "";
                string selected = sourceResolution is { } preset
                    ? $"Selected {preset}: {DenseResolutionFraction(preset)} of each original long edge · {DescribeApplied(estimate)}"
                    : $"Selected {AppliedCap(decimal.ToInt32(imageSize.Value)):N0} px applied cap";
                string ceiling = estimate is { } item && item.EffectiveImageSize < item.RequestedImageSize
                    ? $"The workstation cap reduces the requested {item.RequestedImageSize:N0} px maximum. " : "";
                effective.Text = $"{selected}{retained} · {DescribeEstimate(estimate)}. " + ceiling +
                    (Settings.MatchOrthoTarget ? "Uses the selected detail if the ortho target or spacing estimate is unavailable." : "Step 3 controls delivery spacing separately.");
                if (!settingChoice)
                    EditorChanged?.Invoke(this, EventArgs.Empty);
            }

            void RefreshPreview()
            {
                foreach (DataGridViewRow row in presets.Rows)
                {
                    OpenSfmDenseDetailEstimate? estimate;
                    TimeSpan? prior;
                    if (row.Tag is OpenSfmDenseResolution relative)
                    {
                        estimate = planning?.EvaluateRelative(relative, previewGpuLimit);
                        row.Cells[2].Value = DescribeApplied(estimate);
                        prior = estimate is { } item ? planning?.ObservedSourceDepthTime(relative, item.EffectiveImageSize) : null;
                    }
                    else
                    {
                        int limit = (int)row.Tag!;
                        estimate = planning?.Evaluate(limit, previewGpuLimit);
                        row.Cells[2].Value = $"{AppliedCap(limit):N0} px";
                        prior = planning?.ObservedDepthTime(limit, previewGpuLimit);
                    }
                    row.Cells[3].Value = DescribeEstimate(estimate);
                    row.Cells[4].Value = estimate?.RelativePixelWork is double work ? $"{work:0.00}×" : "—";
                    row.Cells[5].Value = prior is TimeSpan elapsed ? DescribeDepthTime(elapsed) : "—";
                }
                UpdateEffective();
            }

            static string DescribeApplied(OpenSfmDenseDetailEstimate? estimate) => estimate switch
            {
                { MinimumEffectiveImageSize: int min, EffectiveImageSize: int max } when min < max => $"{min:N0}–{max:N0} px",
                { EffectiveImageSize: int max } => $"{max:N0} px",
                _ => "Pending photo dimensions"
            };

            void SetInitialChoice()
            {
                settingChoice = true;
                sourceResolution = initialResolution;
                imageSize.Value = initialSize;
                object initialChoice = initialResolution is { } relative ? relative : initialSize;
                var matching = presets.Rows.Cast<DataGridViewRow>().FirstOrDefault(row => Equals(row.Tag, initialChoice));
                customSize.Checked = matching is null;
                imageSize.Enabled = customSize.Checked;
                presets.ClearSelection();
                presets.CurrentCell = matching?.Cells[0];
                if (matching is not null)
                    matching.Selected = true;
                settingChoice = false;
                UpdateEffective();
            }
        }

        internal (int[] Presets, string[] Spacings, string Selected, int? Highlighted) ReadDetailFeedbackForSmoke() =>
            (presets.Rows.Cast<DataGridViewRow>().Select(row => (int)row.Tag!).ToArray(),
            presets.Rows.Cast<DataGridViewRow>().Select(row => row.Cells[3].Value?.ToString() ?? "").ToArray(), effective.Text,
            presets.SelectedRows.Count == 1 ? (int?)presets.SelectedRows[0].Tag : null);
    }

    private sealed class RasterReviewSettingsDialog : Form
    {
        private enum ResolutionMode { PhotoGsd, Native, Custom }

        private readonly ComboBox mode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill,
            AccessibleName = "Orthomosaic resolution mode" };
        private readonly TextBox amount = new() { Dock = DockStyle.Fill };
        private readonly Label amountLabel = new() { AutoSize = true };
        private readonly Label target = new() { Dock = DockStyle.Fill, AutoSize = true, MaximumSize = new(565, 0) };
        private readonly Label inputDetail = new() { Dock = DockStyle.Fill, AutoSize = true, MaximumSize = new(565, 0) };
        private readonly LinearUnit units;
        private readonly TableLayoutPanel layout;
        private readonly FlowLayoutPanel standaloneActions;
        private readonly Action updateInputDetail;
        private int? nextImageSize;
        private bool changingMode;

        internal event EventHandler? EditorChanged;
        internal bool EditorValid { get; private set; }

        public OpenSfmProductSettings Settings => (ResolutionMode)mode.SelectedIndex switch
        {
            ResolutionMode.PhotoGsd => new(GsdMultiplier: Value),
            ResolutionMode.Custom => new(PixelSizeMetres: ToMetres(Value)),
            _ => new()
        };

        private double Value => double.Parse(amount.Text, NumberStyles.Float, CultureInfo.CurrentCulture);
        private double ToMetres(double value) => value * (double)CoordinateUnits.Convert(1m, units, LinearUnit.Meter);
        private double FromMetres(double value) => value / ToMetres(1);

        internal Control DetachEditor()
        {
            standaloneActions.Hide();
            Controls.Remove(layout);
            return layout;
        }

        internal void SetConfiguredImageSize(int? size)
        {
            nextImageSize = size;
            updateInputDetail();
        }

        public RasterReviewSettingsDialog(double? photoGsdMetres, LinearUnit units, OpenSfmProductSettings definition,
            OpenSfmRasterPlanning? planning = null, int? configuredImageSize = null, Func<Form, Task<int?>>? editDense = null,
            string workspaceName = "Studio")
        {
            this.units = units;
            nextImageSize = configuredImageSize;
            string unit = PhotoUnits.UnitLabel(units);
            string product = workspaceName;
            updateInputDetail = UpdateInputDetail;
            Text = "Orthomosaic and DSM resolution";
            ClientSize = new(608, 340);
            Font = DesktopTheme.UiFont;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(12), ColumnCount = 2 };
            layout.ColumnStyles.Add(new(SizeType.Absolute, 180));
            layout.ColumnStyles.Add(new(SizeType.Percent, 100));
            var description = new Label
            {
                AutoSize = true, Dock = DockStyle.Fill, Padding = new(0, 0, 0, 6), MaximumSize = new(565, 0),
                Text = photoGsdMetres is double gsd ? $"Step 1 photo GSD is {DescribeRasterSpacing(gsd, units)}. The DSM and orthomosaic share the delivery grid."
                    : "Run Step 1 to estimate photo GSD. The DSM and orthomosaic share the delivery grid."
            };
            layout.Controls.Add(description, 0, 0);
            layout.SetColumnSpan(description, 2);
            layout.Controls.Add(inputDetail, 0, 1);
            layout.SetColumnSpan(inputDetail, 2);
            const int resolutionRow = 3;
            var presets = new FlowLayoutPanel { Name = "RasterTargetPresets", Dock = DockStyle.Fill, AutoSize = true };
            foreach (var (label, multiplier) in new (string Label, int Multiplier)[] { ("Fast", 3), ("Moderate", 2), ("Max", 1) })
            {
                var preset = new Button { Name = label, Text = $"{label} · {multiplier}× GSD", AutoSize = true };
                preset.Click += (_, _) =>
                {
                    mode.SelectedIndex = (int)ResolutionMode.PhotoGsd;
                    amount.Text = multiplier.ToString(CultureInfo.CurrentCulture);
                };
                presets.Controls.Add(preset);
            }
            layout.Controls.Add(presets, 0, 2);
            layout.SetColumnSpan(presets, 2);
            layout.Controls.Add(new Label { Text = "Resolution", AutoSize = true }, 0, resolutionRow);
            mode.Items.AddRange(["Multiple of Step 1 photo GSD", "Native spacing from Step 2", "Custom pixel size"]);
            layout.Controls.Add(mode, 1, resolutionRow);
            layout.Controls.Add(amountLabel, 0, resolutionRow + 1);
            layout.Controls.Add(amount, 1, resolutionRow + 1);
            layout.Controls.Add(target, 0, resolutionRow + 2);
            layout.SetColumnSpan(target, 2);
            var start = new Button { Text = "Save settings", AutoSize = true, DialogResult = DialogResult.OK };
            var close = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
            var denseSettings = new Button { Text = "Dense settings…", AutoSize = true, Visible = editDense is not null };
            denseSettings.Click += async (_, _) =>
            {
                if (editDense is null)
                    return;
                denseSettings.Enabled = false;
                try
                {
                    if (await editDense(this) is int savedSize && !IsDisposed)
                    {
                        SetConfiguredImageSize(savedSize);
                        UpdateTarget();
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception error) when (IsReviewError(error))
                {
                    if (!IsDisposed)
                        MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally { if (!IsDisposed) denseSettings.Enabled = true; }
            };
            standaloneActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
            standaloneActions.Controls.AddRange([close, start, denseSettings]);
            layout.Controls.Add(standaloneActions, 0, resolutionRow + 3);
            layout.SetColumnSpan(standaloneActions, 2);
            Controls.Add(layout);
            AcceptButton = start;
            CancelButton = close;
            string multiplierText = (definition.GsdMultiplier ?? OpenSfmProductSettings.ProjectDefault.GsdMultiplier!.Value)
                .ToString("G", CultureInfo.CurrentCulture);
            string customText = definition.PixelSizeMetres is double savedSpacing
                ? FromMetres(savedSpacing).ToString("G", CultureInfo.CurrentCulture) : "";
            mode.SelectedIndexChanged += (_, _) =>
            {
                changingMode = true;
                var selected = (ResolutionMode)mode.SelectedIndex;
                amount.Enabled = selected != ResolutionMode.Native;
                amountLabel.Text = selected switch
                {
                    ResolutionMode.PhotoGsd => "Photo GSD multiplier",
                    ResolutionMode.Custom => $"Pixel size ({unit}/px)",
                    _ => ""
                };
                amount.AccessibleName = amountLabel.Text;
                amount.Text = selected == ResolutionMode.PhotoGsd ? multiplierText : selected == ResolutionMode.Custom ? customText : "";
                changingMode = false;
                UpdateTarget();
            };
            amount.TextChanged += (_, _) =>
            {
                if (changingMode)
                    return;
                if ((ResolutionMode)mode.SelectedIndex == ResolutionMode.PhotoGsd)
                    multiplierText = amount.Text;
                else if ((ResolutionMode)mode.SelectedIndex == ResolutionMode.Custom)
                    customText = amount.Text;
                UpdateTarget();
            };
            mode.SelectedIndex = (int)(definition.GsdMultiplier is not null ? ResolutionMode.PhotoGsd :
                definition.PixelSizeMetres is not null ? ResolutionMode.Custom : ResolutionMode.Native);
            UpdateInputDetail();

            void UpdateInputDetail()
            {
                string parts = planning?.EffectiveDenseImageSize is int used ? $"Current Step 2 used {used:N0} px images. " : "";
                if (nextImageSize is int configured && configured != planning?.EffectiveDenseImageSize)
                    parts += $"Next Step 2 is set to a {configured:N0} px maximum. ";
                if (planning?.NativePixelSizeMetres is double native)
                    parts += $"Finest measured spacing from the current depths is {DescribeRasterSpacing(native, units)}.";
                else if (planning?.LastHistoricalNativePixelSizeMetres is double past)
                {
                    string size = planning.LastHistoricalDenseImageSize is int pastSize ? $" at {pastSize:N0} px" : "";
                    parts += $"A previous Step 2 run{size} produced {DescribeRasterSpacing(past, units)}. The current depths need a new raster measurement.";
                }
                else
                    parts += $"{product} measures the native spacing when it builds rasters from these depths.";
                inputDetail.Text = parts;
            }

            void UpdateTarget()
            {
                var selected = (ResolutionMode)mode.SelectedIndex;
                bool positive = double.TryParse(amount.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value)
                    && double.IsFinite(value) && value > 0 && (selected switch
                    {
                        ResolutionMode.PhotoGsd when photoGsdMetres is double measured => double.IsFinite(measured * value) && measured * value > 0,
                        ResolutionMode.Custom => double.IsFinite(ToMetres(value)) && ToMetres(value) > 0,
                        _ => true
                    });
                EditorValid = selected == ResolutionMode.Native || positive;
                start.Enabled = EditorValid;
                double? requested = !positive ? null : selected == ResolutionMode.Custom ? ToMetres(value) :
                    selected == ResolutionMode.PhotoGsd && photoGsdMetres is double verified ? verified * value : null;
                bool finer = planning?.NativePixelSizeMetres is double native && requested is double request && request < native * (1 - 1e-9);
                start.Text = finer && selected == ResolutionMode.Custom ? "Save target for later" : "Save settings";
                target.Text = selected switch
                {
                    ResolutionMode.PhotoGsd when finer && requested is double valueInMetres =>
                        $"Requested {DescribeRasterSpacing(valueInMetres, units)}. With these depths, {product} delivers the measured native spacing. Increase dense detail and rerun Step 2 for finer output.",
                    ResolutionMode.PhotoGsd when positive && photoGsdMetres is double known =>
                        $"Requested {DescribeRasterSpacing(known * value, units)}. {product} uses the native spacing if the depths support only a coarser grid.",
                    ResolutionMode.PhotoGsd => $"{product} calculates the target from the verified Step 1 photo GSD.",
                    ResolutionMode.Custom when finer && requested is double valueInMetres =>
                        $"The current depths cannot deliver {DescribeRasterSpacing(valueInMetres, units)}. Select Native for an export now, or change Dense settings and run Steps 2 and 3.",
                    ResolutionMode.Custom => "Enter a delivery spacing at least as coarse as the native grid. For finer detail, rerun Step 2 with larger input images.",
                    _ => $"{product} keeps the native resolution made from the Step 2 depth maps."
                };
                EditorChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        internal (string Input, string Target) ReadResolutionFeedbackForSmoke() => (inputDetail.Text, target.Text);
    }
}
