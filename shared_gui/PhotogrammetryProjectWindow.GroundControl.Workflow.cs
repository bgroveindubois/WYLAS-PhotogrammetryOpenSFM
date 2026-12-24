using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private readonly TreeNode groundControlNode = new("GCP marks");

    private bool CanFitGroundControlSite => GcpsReadyForGeometry().Length > 0;

    private static HashSet<PhotogrammetryGroundPointId> MarkedGcpIds(PhotogrammetryGroundControl control)
    {
        var marks = control.Marks.Select(mark => mark.PointId).ToHashSet();
        return control.Points.Where(point => point.IsGcp && marks.Contains(point.Id)).Select(point => point.Id).ToHashSet();
    }

    private bool HasCurrentGroundControlCalibration() => !initialRunning && current is { RtkIntake: not null } project &&
        initialReview?.Receipt is
        {
            PublicFixture: false,
            ReportSha256: not null,
            CalibrationReviewSha256: not null,
            State: OpenSfmStep1State.AwaitingCheckpoints or OpenSfmStep1State.CheckpointsPassed or
                OpenSfmStep1State.CheckpointsFailed or OpenSfmStep1State.IncompleteRegistration
        } receipt && receipt.ProjectId == project.Id && HasVerifiedStep1Photos();

    private PhotogrammetryGroundPoint[] GcpsReadyForGeometry()
    {
        if (!HasCurrentGroundControlCalibration() || groundControl is not { } control)
            return [];
        var missing = (initialReview!.Receipt.UnregisteredImages ?? []).ToHashSet(StringComparer.Ordinal);
        var registered = current!.RtkIntake!.Photos.Where(photo => photo.Included && !missing.Contains(photo.ImageName))
            .Select(photo => photo.ImageName).ToHashSet(StringComparer.Ordinal);
        var tagged = control.Marks.Where(mark => registered.Contains(mark.ImageName)).GroupBy(mark => mark.PointId)
            .Where(group => group.Count() >= 2).Select(group => group.Key).ToHashSet();
        var checks = control.QcFlaggedPoints.ToHashSet();
        return control.Points.Where(point => point.IsGcp && tagged.Contains(point.Id) && !checks.Contains(point.Id)).ToArray();
    }

    private string? GroundControlRematchIssue() =>
        !HasCurrentGroundControlCalibration() ? "Run Step 1 and review the cameras before rematching." :
        initialRuntime is null ? "Restore the bundled processing runtime before rematching." :
        PhotogrammetryGcpRematchInput.FittingGeometryIssue(GcpsReadyForGeometry()
            .Select(point => (point.Name, (double)point.Easting, (double)point.Northing)).ToArray());

    private string? GroundControlWorkflowDetail()
    {
        if (groundControl is not { Points.Count: > 0 } control)
            return null;
        if (!control.Points.Any(point => point.IsGcp))
            return "Right-click to show the imported points on the map. Use the PNEZD description GCP for fitting control or QC checks.";
        if (current?.RtkIntake is null)
            return "Import RTK photos, then right-click a GCP on the map and choose Tag photos.";
        string map = "Right-click a GCP on the map and choose Tag photos.";
        if (!HasCurrentGroundControlCalibration())
            return $"{map} Run Step 1 before fitting or checking the marked points.";
        int ready = GcpsReadyForGeometry().Length;
        string summary = $"{control.Marks.Count:N0} saved marks · {ready:N0} fitting GCPs marked in at least two registered photos.";
        string applied = control.SiteRegistration switch
        {
            null => "",
            { } registration when !registration.MatchesStep1(initialReview) =>
                " The saved registration used an earlier calibration. Preview a new fit for the current results.",
            { } registration when registration.Fit.Residuals.Any(row => row.Included && control.QcFlaggedPoints.Contains(row.Point.PointId)) =>
                " The saved registration used a point now flagged for QC. Preview a new shift to hold it out.",
            _ => " A registration is saved for this calibration."
        };
        if (ready == 0)
            return $"{map} Mark an unflagged GCP in two registered photos for a shift. QC checks stay out of the fit.{applied}";
        string rematch = GroundControlRematchIssue() ?? "The marked layout can be checked for rematching.";
        return $"{summary}{applied} Right-click to preview a single point shift. {rematch}";
    }

    private void UpdateGroundControlWorkflow()
    {
        string? detail = GroundControlWorkflowDetail();
        showGroundControl.Enabled = !IsWorkspaceBusy && detail is not null;
        fitGroundControl.Enabled = showGroundControl.Enabled && CanFitGroundControlSite;
        rematchGroundControl.Enabled = showGroundControl.Enabled && GroundControlRematchIssue() is null;
        groundControlNode.Tag = detail;
        if (detail is null)
        {
            if (groundControlNode.IsSelected && groundControlNode.TreeView is { } tree)
                tree.SelectedNode = initialNode;
            groundControlNode.Remove();
            return;
        }

        if (groundControlNode.Parent is null)
        {
            initialNode.Nodes.Add(groundControlNode);
            groundControlNode.EnsureVisible();
        }
        groundControlNode.Text = groundControl?.SiteRegistration?.MatchesStep1(initialReview) == true
            ? "GCP marks · Registration saved" : "GCP marks";
        if (groundControlNode.IsSelected)
            stageDetail.Text = detail;
    }

    private void ShowGroundControlWorkflow()
    {
        if (IsWorkspaceBusy || groundControl is not { } control || GroundControlWorkflowDetail() is null)
            return;

        var points = control.Points.Where(point => point.IsGcp).ToArray();
        if (points.Length == 0)
            points = control.Points.ToArray();
        layerPresentation.ImportedFiles = true;
        foreach (Guid sourceId in points.Select(point => point.Id.SourceId).Distinct())
            SourceView(sourceId).Visible = true;
        imageryViews.SelectedTab = flightMapView;
        RefreshImportedMapLayers();

        var extent = points.Select(ToMapCoordinate).ToArray();
        if (extent.Length > 0 && flightMap.FlightViewportReady)
        {
            flightMap.ZoomToFlightLocations(extent);
            fittedFlightMap = true;
            UpdateFlightMapBasemap();
        }
        flightMap.Focus();
        status.Text = current?.RtkIntake is null ? "Import RTK photos before tagging ground control." :
            "Right-click a point and choose Tag photos to save marks or review residuals.";
    }
}
