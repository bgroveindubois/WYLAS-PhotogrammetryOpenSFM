using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private readonly TreeNode[] denseWork = BuildWorkNodes(
        "Verify Step 1 revision", "Stage registered images", "Check GPU and reference", "Undistort images",
        "Group overlapping views", "Compute raw depth maps", "Clean depth maps", "Verify useful depths",
        "Fuse cleaned depths", "Merge and project cloud", "Verify exported cloud", "Record output hashes", "Save Studio review");

    private readonly TreeNode[] rasterWork = BuildWorkNodes(
        "Verify Step 2 revision", "Verify dense artifacts", "Stage retained views and depths", "Render DSM and ortho tiles",
        "Merge and project tiles", "Verify rasters and coverage", "Save Studio review");

    private void InitializeSurfaceWorkflowStages()
    {
        denseNode.Nodes.AddRange(denseWork);
        productsNode.Nodes.AddRange(rasterWork);
        PaintSurfaceWorkflow(2, 0);
        PaintSurfaceWorkflow(3, 0);
    }

    private static TreeNode[] BuildWorkNodes(params string[] names) => names.Select(name => new TreeNode(name) { Name = name }).ToArray();

    private void PaintSurfaceWorkflow(int stage, int completed, PhotogrammetrySurfaceProgress? active = null)
    {
        var nodes = stage == 2 ? denseWork : rasterWork;
        for (int index = 0; index < nodes.Length; index++)
        {
            var node = nodes[index];
            bool done = index < completed;
            bool running = active is not null && index == completed;
            node.Text = (done ? "✓  " : running ? "›  " : "") + node.Name;
            node.ForeColor = done ? Color.DarkGreen : running ? DesktopTheme.Navy : DesktopTheme.SecondaryText;
            node.Tag = node.ToolTipText = running ? $"In progress · {active!.Operation}{Environment.NewLine}{surfaceProgressCount.Text}" :
                done ? $"Completed · {node.Name}" : $"Planned · {node.Name}";
            if (node.IsSelected)
                stageDetail.Text = node.ToolTipText;
        }
    }

    private void UpdateSavedSurfacePlan(int stage, OpenSfmSurfaceRun? run)
    {
        if (runningSurfaceStage == stage)
            return;
        var nodes = stage == 2 ? denseWork : rasterWork;
        bool saved = CanOpenSurfaceReview(run);
        bool showLiveAttempt = run is not null && IsRetryableSurface(run) &&
            latestSurfaceProgress is { } last && last.Stage == stage &&
            string.Equals(current?.Path, latestSurfaceProgressProjectPath, StringComparison.OrdinalIgnoreCase);
        PaintSurfaceWorkflow(stage, saved ? nodes.Length : showLiveAttempt ? latestSurfaceProgress!.CompletedOperations : 0);
        if (stage == 2 && run?.HasDenseCheckpointCandidate == true)
        {
            var checkpoint = denseWork[7];
            checkpoint.Text = "Saved depth checkpoint";
            checkpoint.ForeColor = DesktopTheme.Navy;
            checkpoint.Tag = checkpoint.ToolTipText = "Studio validates this checkpoint on restart before reusing clean depths in a new attempt.";
            if (checkpoint.IsSelected)
                stageDetail.Text = checkpoint.ToolTipText;
        }
    }

    private static bool IsRetryableSurface(OpenSfmSurfaceRun? run) => run?.Receipt.State is
        OpenSfmSurfaceState.Failed or OpenSfmSurfaceState.Cancelled or OpenSfmSurfaceState.Interrupted;
}
