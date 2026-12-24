using Wylas.Gnss.Desktop.Mapping;

namespace Wylas.Gnss.Desktop;

internal enum FlightPhotoMapState { Waiting, Reading, Features, Registering, Registered, Unregistered, Excluded }

internal sealed partial class PhotogrammetryProjectWindow
{
    private readonly SurveyMapWorkspace flightMap = new(flightMapOnly: true) { Dock = DockStyle.Fill, AccessibleName = "Flight map" };
    private readonly Button fitFlightMap = new() { Text = "Fit visible layers", AutoSize = true, Enabled = false };
    private readonly Label flightLocationsStatus = new() { AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = DesktopTheme.SecondaryText };
    private IReadOnlyList<FlightPhotoMarker> flightPhotoMarkers = [];
    private Dictionary<string, FlightPhotoMarker> flightPhotoNames = new(StringComparer.Ordinal);
    private Guid? flightMapProject;
    private bool fittedFlightMap;
    private readonly ContextMenuStrip flightPhotoMenu = new();

    private int FlightMapPhotoCount => flightPhotoMarkers.Count;

    private FlightPhotoMapState? FlightMapPhotoState(string imageName) =>
        flightPhotoNames.TryGetValue(imageName, out var photo) ? photo.State : null;

    private Control BuildFlightMap()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        var mapTools = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true,
            BackColor = DesktopTheme.PanelColor, Margin = Padding.Empty, Padding = new(5, 3, 5, 3) };
        flightLocationsStatus.Margin = new(8, 5, 3, 3);
        mapScale.Margin = new(8, 5, 3, 3);
        fitFlightMap.Click += (_, _) => FitVisibleMap();
        tooltips.SetToolTip(fitFlightMap, "Zoom to the visible camera locations, imported points, and surface preview.");
        tooltips.SetToolTip(mapScale, "Camera and ground-control labels appear at 1:200 or closer.");
        mapTools.Controls.AddRange([fitFlightMap, mapScale, flightLocationsStatus]);
        flightMap.VisibleChanged += (_, _) => FitFlightMapIfNeeded();
        flightMap.SizeChanged += (_, _) => FitFlightMapIfNeeded();
        flightMap.FlightPhotoContextRequested += ShowFlightPhotoMenu;
        flightMap.GroundControlContextRequested += ShowGroundPointMenu;
        flightMap.FlightScaleChanged += (_, _) => mapScale.Text = $"1:{Math.Ceiling(flightMap.FlightScaleDenominator):N0}";
        flightMap.Disposed += (_, _) => flightPhotoMenu.Dispose();
        layout.Controls.Add(mapTools, 0, 0);
        layout.Controls.Add(BuildMapWithLayers(), 0, 1);

        var legend = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = Padding.Empty,
            Padding = new(5, 3, 5, 2), AccessibleName = "Flight photo colors" };
        AddLegend(FlightPhotoMapState.Waiting, "Waiting");
        AddLegend(FlightPhotoMapState.Reading, "Reading");
        AddLegend(FlightPhotoMapState.Features, "Features");
        AddLegend(FlightPhotoMapState.Registering, "Registering");
        AddLegend(FlightPhotoMapState.Registered, "Registered");
        AddLegend(FlightPhotoMapState.Unregistered, "Unregistered");
        AddLegend(FlightPhotoMapState.Excluded, "Excluded");
        layout.Controls.Add(legend, 0, 2);
        return layout;

        void AddLegend(FlightPhotoMapState state, string caption)
        {
            var item = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new(0, 1, 8, 1) };
            var symbol = new Label { Text = state == FlightPhotoMapState.Unregistered ? "○" : "●", AutoSize = true,
                ForeColor = SurveyMapWorkspace.FlightPhotoColor(state), Margin = new(0, 0, 2, 0), AccessibleName = caption };
            var text = new Label { Text = caption, AutoSize = true, ForeColor = DesktopTheme.TextColor, Margin = Padding.Empty };
            string detail = state switch
            {
                FlightPhotoMapState.Waiting => "Admitted photo awaiting a recorded Step 1 event.",
                FlightPhotoMapState.Reading => "OpenSfM reported reading this photo.",
                FlightPhotoMapState.Features => "OpenSfM reported feature work on this photo.",
                FlightPhotoMapState.Registering => "OpenSfM reported work on this photo’s camera pose.",
                FlightPhotoMapState.Registered => "The verified final reconstruction contains this camera.",
                FlightPhotoMapState.Unregistered => "This photo has no calibrated camera. Right-click its marker to review and accept the registered set.",
                _ => "The source check excluded this photo or its original is unavailable."
            };
            item.Controls.AddRange([symbol, text]);
            tooltips.SetToolTip(symbol, detail);
            tooltips.SetToolTip(text, detail);
            legend.Controls.Add(item);
        }
    }

    private void ClearFlightMap()
    {
        SetFlightMapProject(current?.Id);
        flightPhotoNames.Clear();
        SetFlightMapMarkers([]);
    }

    private void RefreshFlightMap()
    {
        if (current?.RtkIntake is not { } intake)
        {
            ClearFlightMap();
            return;
        }

        SetFlightMapProject(current.Id);
        var updated = new List<FlightPhotoMarker>(rtkPhotos.Count);
        var names = new Dictionary<string, FlightPhotoMarker>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        foreach (var photo in rtkPhotos)
        {
            if (photo.Metadata is not { } metadata || intake.Criteria.SourcePosition(metadata) is not { } source ||
                !double.IsFinite(source.LongitudeDegrees) || !double.IsFinite(source.LatitudeDegrees) ||
                source.LongitudeDegrees is < -180 or > 180 || source.LatitudeDegrees is < -85.05112878 or > 85.05112878)
                continue;
            rtkAudits.TryGetValue(photo, out var verified);
            if (photo.Included && verified is null)
                continue;
            var location = new MapCoordinate(source.LongitudeDegrees, source.LatitudeDegrees);
            bool admitted = photo.Included && verified is { Issue: null, VerifiedPath: not null };
            var state = admitted ? FlightPhotoMapState.Waiting : FlightPhotoMapState.Excluded;
            if (admitted && flightPhotoNames.TryGetValue(photo.ImageName, out var previous) && previous.Sha256 == photo.Sha256 &&
                previous.Location == location && previous.State != FlightPhotoMapState.Excluded)
                state = previous.State;
            var marker = new FlightPhotoMarker(photo.ImageName, photo.Sha256, location, state);
            updated.Add(marker);
            if (!ambiguous.Contains(photo.ImageName) && !names.TryAdd(photo.ImageName, marker))
            {
                names.Remove(photo.ImageName);
                ambiguous.Add(photo.ImageName);
            }
        }

        if (!flightMap.HasFlightMapNavigation && !flightPhotoMarkers.Select(photo => photo.Location)
            .SequenceEqual(updated.Select(photo => photo.Location)))
            fittedFlightMap = false;
        flightPhotoNames = names;
        SetFlightMapMarkers(updated);
    }

    private bool SetFlightPhotoMapState(string imageName, FlightPhotoMapState state)
    {
        if (!flightPhotoNames.TryGetValue(imageName, out var photo) || photo.State == FlightPhotoMapState.Excluded ||
            state == FlightPhotoMapState.Excluded)
            return false;
        if (photo.State != state)
        {
            photo.State = state;
            flightMap.RefreshFlightPhotoLocations();
        }
        return true;
    }

    private void ResetFlightPhotoMapStates()
    {
        foreach (var photo in flightPhotoMarkers.Where(photo => photo.State != FlightPhotoMapState.Excluded))
            photo.State = FlightPhotoMapState.Waiting;
        flightMap.RefreshFlightPhotoLocations();
    }

    private void SetFlightMapProject(Guid? project)
    {
        if (flightMapProject == project)
            return;
        flightMapProject = project;
        SetLayerProject(project);
        flightPhotoNames.Clear();
        fittedFlightMap = false;
        flightMap.ResetFlightMapNavigation();
    }

    private void SetFlightMapMarkers(IReadOnlyList<FlightPhotoMarker> markers)
    {
        flightPhotoMarkers = markers;
        flightMap.SetFlightPhotoLocations(markers);
        ApplyFlightMapLayers();
        FitFlightMapIfNeeded();
    }

    private void FitFlightMapIfNeeded()
    {
        if (fittedFlightMap || flightMap.HasFlightMapNavigation)
            return;
        FitVisibleMap();
    }

    private void UpdateFlightMapBasemap()
    {
        flightMap.TilesEnabled = layerPresentation.Basemap && (fittedFlightMap || flightMap.HasFlightMapNavigation) &&
            (flightPhotoMarkers.Count > 0 || groundControl?.Points.Count > 0) &&
            Environment.GetEnvironmentVariable("WYLAS_STUDIO_SMOKE_MAP") != "1";
        flightMap.RefreshFlightPhotoLocations();
    }

    private bool VerifyFlightMapOfflineRenderForSmoke(string? outputPath = null) =>
        smokeMode && flightMap.VerifyFlightMapOfflineRenderingForSmoke(outputPath);

    private void ShowFlightPhotoMenu(Point screenPoint, IReadOnlyList<string> images)
    {
        if (IsWorkspaceBusy || initialReview?.Receipt.CalibrationReviewSha256 is null || images.Count == 0)
            return;
        while (flightPhotoMenu.Items.Count > 0)
        {
            var old = flightPhotoMenu.Items[0];
            flightPhotoMenu.Items.RemoveAt(0);
            old.Dispose();
        }
        foreach (string image in images)
        {
            // Menu item text uses WinForms mnemonic escaping. The review keeps the exact camera identity.
            var command = new ToolStripMenuItem($"Review camera · {image.Replace("&", "&&", StringComparison.Ordinal)}");
            command.Click += async (_, _) => await ReviewStep1CamerasAsync(image);
            flightPhotoMenu.Items.Add(command);
        }
        flightPhotoMenu.Show(screenPoint);
    }
}
