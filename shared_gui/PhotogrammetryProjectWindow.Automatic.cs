using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private const string UnscoredCheckpoints = "Independent checkpoints not scored. Products are for evaluation.";
    private bool stepBoundaryPause;

    private bool CanContinueImagery => current?.RtkIntake is not null &&
        (initialReview?.Receipt.State is OpenSfmStep1State.Cancelled or OpenSfmStep1State.Failed ||
            IsRetryableSurface(surfaceStatus?.Step2) || IsRetryableSurface(surfaceStatus?.Step3) ||
            surfaceStatus is { Step1Accepted: true, Step3: null });

    private void RequestStepBoundaryPause()
    {
        if (!pauseAfterStep.Enabled || !pauseAfterStep.Visible)
            return;
        stepBoundaryPause = true;
        pauseAfterStep.Enabled = false;
        pauseAfterStep.Text = "Pause requested";
        status.Text = "Pause requested. Studio will finish saving the current step before stopping.";
    }

    private bool StopAtStepBoundary(int complete, bool saved)
    {
        if (!stepBoundaryPause || !saved)
            return false;
        status.Text = $"Paused after Step {complete}. Choose Continue processing when ready.";
        audit.AppendText($"\r\n\r\n{status.Text}");
        return true;
    }

    private (bool Enabled, string Message) AutomaticProcessingState(bool idle)
    {
        if (!idle)
            return (false, "Studio is working. Follow progress in the status bar.");
        if (current is not { RtkIntake: not null } project)
            return (false, "Import original RTK photos before processing the project.");
        if (!HasVerifiedStep1Photos())
            return (false, "At least three included photos must pass source verification.");
        bool step1Redefined;
        bool anyRedefined;
        try
        {
            step1Redefined = PlanChanged(project, 1, initialReview?.Receipt.StartedUtc);
            anyRedefined = step1Redefined || PlanChanged(project, 2, surfaceStatus?.Step2?.Receipt.StartedUtc) ||
                PlanChanged(project, 3, surfaceStatus?.Step3?.Receipt.StartedUtc);
        }
        catch (Exception error) when (IsReviewError(error))
        {
            return (false, error.Message);
        }
        if (!step1Redefined && AutomaticCheckpointBlock(initialReview?.Receipt) is { } blocked)
            return (CanShowAutomaticStep1Review(initialReview), blocked);
        if (!anyRedefined && CanOpenSurfaceReview(surfaceStatus?.Step3))
            return (true, $"Imagery results ready. {CheckpointSummary(initialReview?.Receipt)}");
        if (surfaceStatus?.Step2?.Receipt.State == OpenSfmSurfaceState.Running ||
            surfaceStatus?.Step3?.Receipt.State == OpenSfmSurfaceState.Running)
            return (false, "Another photogrammetry surface run is active for this project.");
        if ((step1Redefined ? initialRuntime : AutomaticRuntime(surfaceStatus)) is null)
            return (false, RuntimeSetupIssue);
        if (!step1Redefined && surfaceStatus is { CanAcceptStep1: true, Step1.Receipt.State: OpenSfmStep1State.IncompleteRegistration })
            return (true, "Review camera registration and RTK fit before approving the partial input for Step 2.");
        return (true, CanContinueImagery ? "Reuse verified completed work and continue from the next eligible operation." :
            "Select Run Steps 1–3 to process the next eligible stages and save the review results.");
    }

    private async Task StartAutomaticProcessingAsync()
    {
        var readiness = AutomaticProcessingState(operation is null);
        if (operation is not null)
            return;
        if (!readiness.Enabled || current is not { } project)
        {
            status.Text = readiness.Message;
            return;
        }

        // Guided processing uses verified upstream runs. Partial registration requires a separate camera review.
        bool showResults = false;
        await RunAsync("Preparing guided imagery processing…", async token =>
        {
            stepBoundaryPause = false;
            pauseAfterStep.Text = "Pause after step";
            pauseAfterStep.Enabled = pauseAfterStep.Visible = true;
            try { showResults = await ProcessImageryAsync(project, token); }
            finally
            {
                pauseAfterStep.Enabled = pauseAfterStep.Visible = false;
                stepBoundaryPause = false;
            }
        });
        if (showResults && !smokeMode && !closeAfterOperation && !IsDisposed)
            ShowImageryResults(AutomaticCheckpointBlock(initialReview?.Receipt) is null ? null : 1);
    }

    private async Task<bool> ProcessImageryAsync(PhotogrammetryProject project, CancellationToken token)
    {
        Action<PhotogrammetryProcessingEvidence>? processingEvidence = null;
        try
        {
            var saved = await RefreshAutomaticStatusAsync(project, token);
            DateTimeOffset? sparseDefinition = StagePlanModifiedUtc(project, 1);
            DateTimeOffset? denseDefinition = StagePlanModifiedUtc(project, 2);
            DateTimeOffset? rasterDefinition = StagePlanModifiedUtc(project, 3);
            bool step1Redefined = PlanChanged(sparseDefinition, saved.Step1?.Receipt.StartedUtc);
            if (!step1Redefined && await ShowBlockedInitialReviewAsync(saved.Step1, token))
                return CanShowAutomaticStep1Review(saved.Step1);
            bool denseRedefined = PlanChanged(denseDefinition, saved.Step2?.Receipt.StartedUtc);
            bool rastersRedefined = PlanChanged(rasterDefinition, saved.Step3?.Receipt.StartedUtc);
            if (!step1Redefined && !denseRedefined && !rastersRedefined &&
                saved.Step3 is { Receipt.State: OpenSfmSurfaceState.Review } existing)
            {
                var sources = await project.AuditRtkSourcesAsync(token);
                if (sources.Any(source => source.Issue is not null))
                {
                    rtkAudits = sources.ToDictionary(source => source.Photo);
                    cameras.Invalidate();
                    throw new InvalidDataException("The project has unavailable or changed original photos. Verify the photo sources before opening imagery results.");
                }
                await PresentImageryResultsAsync(existing, token);
                return true;
            }

            bool runSparse = step1Redefined || (!saved.CanAcceptStep1 && !saved.Step1Accepted);
            var sparsePlan = runSparse ? ReadStage1Plan(project) ?? DefaultStep1Plan() : Step1Plan.Default;
            if (sparsePlan.Limits is null)
                throw new InvalidDataException("The saved Step 1 definition is missing its checkpoint limits. Review Step 1 Advanced settings.");
            var selectedRuntime = runSparse ? ResolveStep1Runtime(sparsePlan) : RuntimeForSurface();
            status.Text = "Verifying the OpenSfM worker…";
            var runtime = await OpenSfmInitialWorker.VerifyRuntimeAsync(
                selectedRuntime ?? throw new InvalidOperationException(RuntimeSetupIssue), token);
            audit.AppendText($"\r\n\r\nVerified OpenSfM worker\r\n{runtime.PythonExecutable}");
            var resources = ActiveResourceLimits;
            var progress = new Progress<string>(message =>
            {
                if (initialRunning || runningSurfaceStage is not null)
                    status.Text = message;
            });

            if (runSparse)
            {
                initialRunning = true;
                UpdateInitialCommands(idle: false);
                status.Text = "Step 1 · Reconstructing the verified RTK photographs…";
                initialReview = await OpenSfmStep1Session.RunAsync(project, runtime, sparsePlan.Checkpoints,
                    sparsePlan.Limits, progress, token, sparsePlan.CameraProfile, sparsePlan.TiePointProfile,
                    sparsePlan.PnezdCheckpoints, resources, stageProgress: BeginStep1Progress(sparsePlan.ExactCameraPositionTrial),
                    workProgress: ObserveStep1Work(),
                    exactCameraPositionTrial: sparsePlan.ExactCameraPositionTrial, processingEvidence: processingEvidence,
                    featureResolution: FeatureResolutionFor(sparsePlan), cameraGroups: ResolveCalibrationProfiles(sparsePlan));
                initialRunning = false;
                ApplyStep1MapRegistration();
                RecordImageryProgress(1, InitialStatus(initialReview.Receipt), initialReview.DirectoryPath);
                saved = await RefreshAutomaticStatusAsync(project, token);
                if (await ShowBlockedInitialReviewAsync(saved.Step1, token))
                    return CanShowAutomaticStep1Review(saved.Step1);
            }

            if (saved.Step1 is not { } sparse || (!saved.CanAcceptStep1 && !saved.Step1Accepted))
                throw new InvalidDataException(saved.BlockReason ?? "The current Step 1 review is incomplete.");
            RequireAutomaticPlan(project, 1, sparseDefinition, sparse.Receipt.StartedUtc);
            if (saved.CanAcceptStep1)
            {
                status.Text = "Verifying the Step 1 reconstruction for dense review…";
                if (!await AcceptStep1ForDenseAsync(project, sparse, token))
                    return false;
                saved = await RefreshAutomaticStatusAsync(project, token);
                if (await ShowBlockedInitialReviewAsync(saved.Step1, token))
                    return CanShowAutomaticStep1Review(saved.Step1);
            }
            if (saved.Step1?.DirectoryPath != sparse.DirectoryPath)
                throw new InvalidDataException("The current Step 1 run changed during imagery processing. Select Run Steps 1–3 again.");
            if (StopAtStepBoundary(1, saved.Step1Accepted))
                return false;

            OpenSfmDenseTargetSelection? adaptiveSelection = null;
            bool increaseDetail = false;
            if (!denseRedefined && rastersRedefined && saved.Step2 is { Receipt.State: OpenSfmSurfaceState.Review } &&
                DensePlan(project).MatchOrthoTarget)
            {
                adaptiveSelection = await ChooseDenseSettingsAsync(project, resources, token);
                if (adaptiveSelection.TargetSpacingMetres is double target && adaptiveSelection.Estimate?.EstimatedNativeSpacingMetres is not null)
                {
                    var existingDetail = await OpenSfmSurfaceSession.ReadRasterPlanningAsync(project, token);
                    increaseDetail = existingDetail.EffectiveDenseImageSize is int prior && adaptiveSelection.EffectiveImageSize > prior &&
                        (existingDetail.NativePixelSizeMetres is not double known || known > target * (1 + 1e-9));
                }
            }

            if (denseRedefined || increaseDetail || saved.Step2?.Receipt.State != OpenSfmSurfaceState.Review)
            {
                status.Text = "Step 2 · Building dense geometry…";
                var selection = adaptiveSelection ?? await ChooseDenseSettingsAsync(project, resources, token);
                if (StopAtStepBoundary(1, saved.Step1Accepted))
                    return false;
                RecordDenseTarget(selection);
                var dense = await RunObservedSurfaceAsync(2, live => OpenSfmSurfaceSession.RunStep2Async(
                    project, runtime, selection.Settings, progress, token, sparse.DirectoryPath, live, processingEvidence), token);
                RecordImageryProgress(2, SurfaceRunSummary(dense), dense.DirectoryPath);
                await PublishSurfaceDeliverableAsync(project, dense, token);
                saved = await RefreshAutomaticStatusAsync(project, token);
            }

            if (saved.Step2 is not { } currentDense || (!saved.CanAcceptStep2 && !saved.Step2Accepted))
                throw new InvalidDataException(saved.BlockReason ?? "The current Step 2 review is incomplete.");
            RequireAutomaticPlan(project, 1, sparseDefinition, sparse.Receipt.StartedUtc);
            RequireAutomaticPlan(project, 2, denseDefinition, currentDense.Receipt.StartedUtc);
            if (saved.CanAcceptStep2)
            {
                status.Text = "Verifying the dense geometry for raster review…";
                await OpenSfmSurfaceSession.AcceptStep2Async(project, currentDense.DirectoryPath, token);
                saved = await RefreshAutomaticStatusAsync(project, token);
            }
            if (saved.Step2?.DirectoryPath != currentDense.DirectoryPath)
                throw new InvalidDataException("The current dense review changed during imagery processing. Select Run Steps 1–3 again.");
            if (StopAtStepBoundary(2, saved.Step2Accepted))
                return false;
            if (!rastersRedefined && saved.Step3 is { Receipt.State: OpenSfmSurfaceState.Review } completed)
            {
                await PresentImageryResultsAsync(completed, token);
                return true;
            }

            status.Text = "Step 3 · Building the DSM and orthomosaic…";
            pauseAfterStep.Enabled = pauseAfterStep.Visible = false;
            var rasterSettings = (ReadStage3Plan(project) ?? OpenSfmProductSettings.ProjectDefault) with { Resources = resources };
            if (!await CheckRasterDetailAsync(project, currentDense, checkChangedDenseSize: false, token))
                return false;
            var result = await RunObservedSurfaceAsync(3, live => OpenSfmSurfaceSession.RunStep3Async(
                project, runtime, rasterSettings, progress, token, currentDense.DirectoryPath, live, processingEvidence), token);
            saved = await RefreshAutomaticStatusAsync(project, token);
            if (saved.Step3?.DirectoryPath != result.DirectoryPath)
                throw new InvalidDataException("The current raster revision changed during processing. Select Run Steps 1–3 again.");
            RequireAutomaticPlan(project, 1, sparseDefinition, sparse.Receipt.StartedUtc);
            RequireAutomaticPlan(project, 2, denseDefinition, currentDense.Receipt.StartedUtc);
            RequireAutomaticPlan(project, 3, rasterDefinition, result.Receipt.StartedUtc);
            await PublishSurfaceDeliverableAsync(project, result, token);
            await PresentImageryResultsAsync(result, token);
            return true;
        }
        finally
        {
            initialRunning = false;
            runningSurfaceStage = null;
            if (!closeAfterOperation)
            {
                await RefreshProductReviewsAsync(project, CancellationToken.None);
                if (surfaceStatus is { } final)
                    initialReview = final.Step1;
            }
        }
    }

    private async Task<OpenSfmSurfaceStatus> RefreshAutomaticStatusAsync(PhotogrammetryProject project, CancellationToken token)
    {
        await RefreshProductReviewsAsync(project, token);
        var refreshed = surfaceStatus ?? throw new InvalidDataException(surfaceReadIssue ?? "Studio could not read the current imagery results.");
        initialReview = refreshed.Step1;
        UpdateInitialCommands(idle: false);
        UpdateProductCommands(idle: false);
        return refreshed;
    }

    private async Task<bool> ShowBlockedInitialReviewAsync(OpenSfmStep1Session? sparse, CancellationToken token)
    {
        if (AutomaticCheckpointBlock(sparse?.Receipt) is not { } blocked || sparse is null)
            return false;
        status.Text = blocked;
        if (CanShowAutomaticStep1Review(sparse))
        {
            string path = await sparse.VerifyReviewAsync(token);
            RecordImageryProgress(1, blocked, path);
        }
        else
            RecordImageryProgress(1, blocked, sparse.DirectoryPath);
        return true;
    }

    private async Task PresentImageryResultsAsync(OpenSfmSurfaceRun result, CancellationToken token)
    {
        string review = await result.VerifyReviewAsync(token);
        string summary = $"Imagery results ready. {CheckpointSummary(initialReview?.Receipt)}";
        RecordImageryProgress(3, $"{summary} {SurfaceRunSummary(result)}", review);
        status.Text = HasAppliedShift ? summary : $"{summary} {ShiftNotice()}";
    }

    private void RecordImageryProgress(int stage, string message, string path) =>
        audit.AppendText($"\r\n\r\nStep {stage} · {message}\r\n{path}");

    private OpenSfmInitialRuntime? AutomaticRuntime(OpenSfmSurfaceStatus? saved) =>
        saved is { CanAcceptStep1: true } or { Step1Accepted: true } ? RuntimeForSurface() : initialRuntime;

    private bool PlanChanged(PhotogrammetryProject project, int stage, DateTimeOffset? startedUtc) =>
        PlanChanged(StagePlanModifiedUtc(project, stage), startedUtc);

    private static bool PlanChanged(DateTimeOffset? definition, DateTimeOffset? startedUtc) =>
        definition is { } modified && (startedUtc is null || modified > startedUtc);

    private void RequireAutomaticPlan(PhotogrammetryProject project, int stage, DateTimeOffset? definition, DateTimeOffset startedUtc)
    {
        if (StagePlanModifiedUtc(project, stage) != definition || PlanChanged(definition, startedUtc))
            throw new InvalidDataException($"The Step {stage} definition changed during imagery processing. Select Run Steps 1–3 again.");
    }

    private static bool CanShowAutomaticStep1Review(OpenSfmStep1Session? sparse) => sparse?.Receipt is
        { ReportSha256: not null, State: not (OpenSfmStep1State.Stale or OpenSfmStep1State.Running) };

    private static string CheckpointSummary(OpenSfmStep1Receipt? receipt) =>
        receipt is { CheckpointCount: > 0 } &&
        (receipt.State == OpenSfmStep1State.CheckpointsPassed ||
            receipt.State == OpenSfmStep1State.IncompleteRegistration && OpenSfmSurfaceSession.PartialRegistrationIsEligible(receipt))
            ? $"All {receipt.CheckpointCount:N0} supplied independent checkpoints met the limits."
            : UnscoredCheckpoints;

    private static string? AutomaticCheckpointBlock(OpenSfmStep1Receipt? receipt)
    {
        if (receipt is null)
            return null;
        if (receipt.State == OpenSfmStep1State.IncompleteRegistration)
        {
            if (OpenSfmSurfaceSession.PartialRegistrationIsEligible(receipt))
                return null;
            return HasSuppliedCheckpoints(receipt)
                ? "This partial run requires a verified camera roster and a passing result for every supplied independent checkpoint. Review the Step 1 evidence."
                : "This partial run lacks sufficient verified camera coverage for dense processing. Review the Step 1 evidence.";
        }
        if (receipt.State == OpenSfmStep1State.CheckpointsFailed)
            return "One or more supplied independent checkpoints missed the limits or could not be scored. Dense and raster processing stopped.";
        if (receipt.State == OpenSfmStep1State.CheckpointsPassed &&
            (receipt.CheckpointCount <= 0 || receipt.CheckpointSha256 is null || receipt.CheckpointOutputSha256 is null ||
                receipt.CheckpointResults is not { } rows || rows.Length != receipt.CheckpointCount ||
                rows.Any(row => row is null || row.HorizontalErrorMetres is null || row.ResidualUpMetres is null)))
            return "The saved run lacks complete evidence for its supplied independent checkpoints. Review the Step 1 inputs before retrying.";
        if (receipt.State != OpenSfmStep1State.CheckpointsPassed && HasSuppliedCheckpoints(receipt))
            return "The saved run has supplied checkpoints without a current passing review. Run Step 1 with the intended checkpoint inputs.";
        return null;
    }

    private static bool HasSuppliedCheckpoints(OpenSfmStep1Receipt receipt) =>
        receipt.WithheldInputsSupplied || receipt.CheckpointCount > 0 ||
        receipt.CheckpointSha256 is not null || receipt.CheckpointConversion is not null;

    internal async Task<bool> RunAutomaticProcessingSmokeAsync(string projectPath)
    {
        smokeMode = true;
        await OpenFromPathAsync(projectPath);
        if (!IsHandleCreated || !AutomaticProcessingState(idle: true).Enabled || initialReview is not null ||
            surfaceStatus is not { Step1: null, Step2: null, Step3: null })
            return false;
        await StartAutomaticProcessingAsync();
        if (surfaceStatus is not { Step1: { } first, Step1Accepted: true, Step2: { } dense, Step2Accepted: true, Step3: { } raster })
            return false;
        return File.Exists(await first.VerifyReviewAsync()) && File.Exists(await dense.VerifyReviewAsync()) &&
            File.Exists(await raster.VerifyReviewAsync()) && status.Text.Contains("Imagery results ready", StringComparison.Ordinal);
    }
}
