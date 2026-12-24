using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private static readonly string[] Step1WorkflowStages =
    [
        "Prepare verified sources", "Read image metadata", "Extract image features", "Match verified pairs", "Build tie tracks",
        "Reconstruct cameras", "Compute statistics", "Export OpenSfM report", "Verify geometry", "Save Studio review"
    ];
    private readonly TreeNode[] step1WorkflowNodes = Step1WorkflowStages.Select(stage => new TreeNode(stage) { Name = stage }).ToArray();
    private readonly TreeNode step1ExactCameraPositionNode = new("Lock camera geolocation") { Name = "Lock camera geolocation" };
    private readonly TreeNode step1LocalBundle = new("Local calibration");
    private readonly TreeNode step1GlobalBundle = new("Global calibration");
    private readonly List<OpenSfmStep1WorkProgress> step1WorkSmokeTrace = [];
    private readonly List<FlightMapTransition> step1MapSmokeTrace = [];

    private void InitializeStep1WorkflowStages()
    {
        initialNode.Nodes.AddRange(step1WorkflowNodes);
        step1WorkflowNodes[5].Nodes.AddRange([step1LocalBundle, step1GlobalBundle]);
        PaintStep1Workflow(0, false);
    }

    private void StartStep1WorkflowProgress(bool exactCameraPositionTrial)
    {
        step1WorkSmokeTrace.Clear();
        step1MapSmokeTrace.Clear();
        ResetFlightPhotoMapStates();
        imageryViews.SelectedTab = flightMapView;
        SetStep1WorkflowTrial(exactCameraPositionTrial);
        PaintStep1Workflow(0, true);
        step1LocalBundle.Text = "Local calibration";
        step1GlobalBundle.Text = "Global calibration";
        step1LocalBundle.ForeColor = step1GlobalBundle.ForeColor = DesktopTheme.SecondaryText;
        step1LocalBundle.Tag = "Local bundle passes are listed as the solver reports them.";
        step1GlobalBundle.Tag = "Global bundle passes are listed as the solver reports them.";
        initialNode.Expand();
    }

    private void PaintStep1Workflow(int completed, bool running)
    {
        for (int index = 0; index < initialNode.Nodes.Count; index++)
        {
            var node = initialNode.Nodes[index];
            bool active = running && completed == index;
            node.Text = $"{(index < completed ? "✓  " : active ? "›  " : "")} {node.Name}".TrimStart();
            node.ForeColor = index < completed ? Color.DarkGreen : active ? DesktopTheme.Navy : DesktopTheme.SecondaryText;
            node.Tag = active ? $"In progress · {node.Name}" : index < completed
                ? $"Completed · {node.Name}" : node.Name;
            if (node.IsSelected)
                stageDetail.Text = (string)node.Tag;
        }
        if (running)
            initialNode.Text = $"Step 1 · {completed}/{initialNode.Nodes.Count} complete";
        if (running && completed == 5)
            step1WorkflowNodes[5].Expand();
    }

    private IProgress<OpenSfmStep1WorkProgress> ObserveStep1Work()
    {
        var activeOperation = operation;
        int generation = step1ProgressGeneration;
        return new Progress<OpenSfmStep1WorkProgress>(update =>
        {
            if (IsDisposed || activeOperation != operation || generation != step1ProgressGeneration)
                return;
            if (smokeMode)
                step1WorkSmokeTrace.Add(update);
            if (update.Phase is OpenSfmStep1WorkPhase.LocalCalibration or OpenSfmStep1WorkPhase.GlobalCalibration)
            {
                UpdateBundleStep(update);
                return;
            }
            if (update.ImageName is not { } image)
                return;
            var state = update.Phase switch
            {
                OpenSfmStep1WorkPhase.ReadingMetadata or OpenSfmStep1WorkPhase.ReadingImage => FlightPhotoMapState.Reading,
                OpenSfmStep1WorkPhase.ExtractingFeatures => FlightPhotoMapState.Features,
                OpenSfmStep1WorkPhase.Resection or OpenSfmStep1WorkPhase.Reconstruction => FlightPhotoMapState.Registering,
                OpenSfmStep1WorkPhase.RegistrationVerified => FlightPhotoMapState.Registered,
                _ => FlightPhotoMapState.Waiting
            };
            if (FlightMapPhotoState(image) is { } prior && AdvancesMapState(prior, state) &&
                SetFlightPhotoMapState(image, state) && smokeMode)
                step1MapSmokeTrace.Add(new(image, state));
        });
    }

    private static bool AdvancesMapState(FlightPhotoMapState prior, FlightPhotoMapState state) => state switch
    {
        FlightPhotoMapState.Reading => prior == FlightPhotoMapState.Waiting,
        FlightPhotoMapState.Features => prior is FlightPhotoMapState.Waiting or FlightPhotoMapState.Reading,
        FlightPhotoMapState.Registering => prior is FlightPhotoMapState.Waiting or FlightPhotoMapState.Reading or FlightPhotoMapState.Features,
        FlightPhotoMapState.Registered => prior is FlightPhotoMapState.Waiting or FlightPhotoMapState.Reading or
            FlightPhotoMapState.Features or FlightPhotoMapState.Registering,
        _ => false
    };

    private void UpdateBundleStep(OpenSfmStep1WorkProgress update)
    {
        bool local = update.Phase == OpenSfmStep1WorkPhase.LocalCalibration;
        var node = local ? step1LocalBundle : step1GlobalBundle;
        string label = local ? "Local calibration" : "Global calibration";
        string count = update.CameraCount is int cameras ? $" · {cameras:N0} cams" : "";
        bool complete = update.State == OpenSfmStep1WorkState.Completed;
        node.Text = $"{(complete ? "✓" : "›")}  {label}{count}";
        node.ForeColor = complete ? Color.DarkGreen : DesktopTheme.Navy;
        node.Tag = complete ? $"The solver reported a completed {label.ToLowerInvariant()} pass{count}." : $"{label} in progress.";
        if (node.IsSelected)
            stageDetail.Text = (string)node.Tag;
    }

    private void RestoreStep1MapReview()
    {
        ResetFlightPhotoMapStates();
        bool reviewed = ApplyStep1MapRegistration();
        SetStep1WorkflowTrial(initialReview?.Receipt.ExactCameraPositionTrial == true);
        PaintStep1Workflow(reviewed ? initialNode.Nodes.Count : 0, false);
        step1LocalBundle.Text = "Local calibration";
        step1GlobalBundle.Text = "Global calibration";
        step1LocalBundle.ForeColor = step1GlobalBundle.ForeColor = DesktopTheme.SecondaryText;
        if (reviewed)
            step1WorkflowNodes[5].Collapse();
    }

    private void SetStep1WorkflowTrial(bool exactCameraPositionTrial)
    {
        if (exactCameraPositionTrial && step1ExactCameraPositionNode.Parent is null)
            initialNode.Nodes.Insert(6, step1ExactCameraPositionNode);
        else if (!exactCameraPositionTrial)
            step1ExactCameraPositionNode.Remove();
    }

    private bool ApplyStep1MapRegistration()
    {
        if (initialReview?.Receipt is not { ReportSha256: not null } receipt || receipt.State is not
            (OpenSfmStep1State.AwaitingCheckpoints or OpenSfmStep1State.CheckpointsPassed or OpenSfmStep1State.CheckpointsFailed or
             OpenSfmStep1State.IncompleteRegistration) || !HasVerifiedStep1Photos())
            return false;
        var missing = (receipt.UnregisteredImages ?? []).ToHashSet(StringComparer.Ordinal);
        var included = rtkPhotos.Where(photo => photo.Included).ToArray();
        if (receipt.ExpectedCameraCount != included.Length || receipt.CameraCount + missing.Count != included.Length ||
            !missing.IsSubsetOf(included.Select(photo => photo.ImageName)))
            return false;
        foreach (var photo in included)
            SetFlightPhotoMapState(photo.ImageName, missing.Contains(photo.ImageName) ? FlightPhotoMapState.Unregistered : FlightPhotoMapState.Registered);
        return true;
    }

    private sealed record FlightMapTransition(string Image, FlightPhotoMapState State);
}
