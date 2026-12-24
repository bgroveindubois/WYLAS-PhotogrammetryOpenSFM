using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Desktop.Mapping;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private readonly TreeView mapLayers = new()
    {
        Dock = DockStyle.Fill, CheckBoxes = true, HideSelection = false, ShowNodeToolTips = true, AccessibleName = "Flight map layers"
    };
    private readonly TreeNode basemapLayer = new("OpenStreetMap basemap");
    private readonly TreeNode cameraLayer = new("Cameras");
    private readonly TreeNode importsLayer = new("Imported files");
    private readonly TreeNode depthHeatmapLayer = new("Depth-view heatmap")
    {
        ToolTipText = "Completed depth views binned by camera location. Hover a cell to see its count."
    };
    private readonly TreeNode orthoPreviewLayer = new("Orthomosaic preview")
    {
        ToolTipText = "Completed image tiles from the current raster run. Use the saved GeoTIFF for delivery."
    };
    private readonly TreeNode denseSampleLayer = new("Live dense samples")
    {
        ToolTipText = "A bounded display of actual fused point samples. The verified dense export contains the complete cloud."
    };
    private readonly Label mapScale = new() { AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = DesktopTheme.SecondaryText };
    private readonly ContextMenuStrip layerMenu = new();
    private readonly ContextMenuStrip groundPointMenu = new();
    private readonly Dictionary<Guid, FlightLayerPresentation> projectLayers = [];
    private FlightLayerPresentation layerPresentation = new();
    private bool bindingLayers;

    private Control BuildMapWithLayers()
    {
        var split = new SplitContainer { Dock = DockStyle.Fill, Size = new(800, 330), SplitterDistance = 590,
            Panel1MinSize = 205, Panel2MinSize = 172, FixedPanel = FixedPanel.Panel2 };
        split.Panel1.Controls.Add(flightMap);
        var side = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new(3) };
        side.RowStyles.Add(new(SizeType.Absolute, 25));
        side.RowStyles.Add(new(SizeType.Percent, 100));
        side.Controls.Add(DesktopTheme.PaneHeading("Layers"), 0, 0);
        side.Controls.Add(mapLayers, 0, 1);
        split.Panel2.Controls.Add(side);
        mapLayers.Nodes.AddRange([cameraLayer, importsLayer, depthHeatmapLayer, denseSampleLayer, orthoPreviewLayer, basemapLayer]);
        mapLayers.AfterCheck += (_, e) => ChangeLayerVisibility(e.Node);
        mapLayers.NodeMouseClick += (_, e) => { if (e.Button == MouseButtons.Right) mapLayers.SelectedNode = e.Node; };
        mapLayers.ContextMenuStrip = layerMenu;
        layerMenu.Opening += (_, e) =>
        {
            ReplaceMenuItems(layerMenu);
            BuildLayerMenu(mapLayers.SelectedNode);
            e.Cancel = layerMenu.Items.Count == 0;
        };
        mapLayers.Disposed += (_, _) =>
        {
            layerMenu.Dispose();
            groundPointMenu.Dispose();
        };
        RefreshImportedMapLayers();
        return split;
    }

    private void SetLayerProject(Guid? projectId)
    {
        if (projectId is not Guid id)
        {
            layerPresentation = new();
            return;
        }
        if (!projectLayers.TryGetValue(id, out var presentation))
        {
            presentation = new();
            projectLayers.Add(id, presentation);
        }
        layerPresentation = presentation;
    }

    private void RefreshImportedMapLayers()
    {
        bindingLayers = true;
        mapLayers.BeginUpdate();
        try
        {
            cameraLayer.Checked = layerPresentation.Cameras;
            importsLayer.Checked = layerPresentation.ImportedFiles;
            depthHeatmapLayer.Checked = layerPresentation.DepthHeatmap;
            denseSampleLayer.Checked = layerPresentation.DenseSamples;
            orthoPreviewLayer.Checked = layerPresentation.OrthoPreview;
            basemapLayer.Checked = layerPresentation.Basemap && Environment.GetEnvironmentVariable("WYLAS_STUDIO_SMOKE_MAP") != "1";
            importsLayer.Nodes.Clear();
            foreach (var source in groundControl?.Sources ?? [])
            {
                var state = SourceView(source.Id);
                importsLayer.Nodes.Add(new TreeNode($"{Path.GetFileName(source.SourcePath)} ({source.Points.Count:N0})")
                {
                    Tag = source.Id,
                    Checked = state.Visible
                });
            }
            importsLayer.Expand();
        }
        finally
        {
            mapLayers.EndUpdate();
            bindingLayers = false;
        }
        ApplyFlightMapLayers();
    }

    private void ChangeLayerVisibility(TreeNode? node)
    {
        if (bindingLayers || node is null)
            return;
        if (node == cameraLayer)
            layerPresentation.Cameras = node.Checked;
        else if (node == importsLayer)
            layerPresentation.ImportedFiles = node.Checked;
        else if (node == basemapLayer)
            layerPresentation.Basemap = node.Checked;
        else if (node == depthHeatmapLayer)
            layerPresentation.DepthHeatmap = node.Checked;
        else if (node == denseSampleLayer)
            layerPresentation.DenseSamples = node.Checked;
        else if (node == orthoPreviewLayer)
            layerPresentation.OrthoPreview = node.Checked;
        else if (node.Tag is Guid source)
            SourceView(source).Visible = node.Checked;
        ApplyFlightMapLayers();
    }

    private void BuildLayerMenu(TreeNode? node)
    {
        if (node == importsLayer || node?.Tag is Guid)
            AddLayerAction("Import GCPs…", ImportGroundControl, CanImportGroundControl);
        if (node == cameraLayer)
        {
            var labels = AddLayerAction("Label by image name", () =>
            {
                layerPresentation.CameraLabels = !layerPresentation.CameraLabels;
                ApplyFlightMapLayers();
            });
            labels.Checked = layerPresentation.CameraLabels;
        }
        if (node?.Tag is not Guid sourceId || groundControl?.Sources.FirstOrDefault(source => source.Id == sourceId) is not { } source)
            return;
        var state = SourceView(sourceId);
        AddLabelChoice("Label by point number", GroundLabels.Number);
        AddLabelChoice("Label by description", GroundLabels.Description);
        AddLabelChoice("Hide GCP labels", GroundLabels.None);
        AddLayerAction("Zoom to GCPs", () => flightMap.ZoomToFlightLocations(source.Points.Select(ToMapCoordinate).ToArray()), source.Points.Count > 0);

        void AddLabelChoice(string title, GroundLabels choice)
        {
            var item = AddLayerAction(title, () =>
            {
                state.Labels = choice;
                ApplyFlightMapLayers();
            });
            item.Checked = state.Labels == choice;
        }
    }

    private ToolStripMenuItem AddLayerAction(string title, Action action, bool enabled = true)
    {
        var item = new ToolStripMenuItem(title) { Enabled = enabled };
        item.Click += (_, _) => action();
        layerMenu.Items.Add(item);
        return item;
    }

    private static void ReplaceMenuItems(ContextMenuStrip menu)
    {
        while (menu.Items.Count > 0)
        {
            var old = menu.Items[0];
            menu.Items.RemoveAt(0);
            old.Dispose();
        }
    }

    private void ShowGroundPointMenu(Point screen, IReadOnlyList<PhotogrammetryGroundPointId> ids)
    {
        if (IsWorkspaceBusy || groundControl is null)
            return;
        ReplaceMenuItems(groundPointMenu);
        foreach (var id in ids)
        {
            var point = groundControl.Points.FirstOrDefault(row => row.Id == id);
            if (point is null)
                continue;
            string pointName = point.Name.Replace("&", "&&", StringComparison.Ordinal);
            var item = new ToolStripMenuItem($"Tag photos · {pointName}")
            {
                Enabled = current?.RtkIntake is not null
            };
            item.Click += async (_, _) => await TagGroundPointAsync(id);
            groundPointMenu.Items.Add(item);
            if (point.IsGcp)
            {
                bool flagged = groundControl.QcFlaggedPoints.Contains(id);
                var qc = new ToolStripMenuItem(flagged ? $"Clear QC flag · {pointName}" : $"Flag for QC · {pointName}");
                qc.Click += async (_, _) => await SetGroundPointQcFlagAsync(point, !flagged);
                groundPointMenu.Items.Add(qc);
            }
        }
        if (CanFitGroundControlSite && ids.Any(MarkedGcpIds(groundControl).Contains))
        {
            var siteFit = new ToolStripMenuItem("Fit dataset with single point shift…");
            siteFit.Click += async (_, _) => await FitGroundControlSiteAsync();
            groundPointMenu.Items.Add(siteFit);
        }
        if (initialReview?.Receipt.CalibrationReviewSha256 is not null)
        {
            foreach (string image in flightMap.FlightCamerasAtScreenPoint(screen))
            {
                var item = new ToolStripMenuItem($"Review camera · {image.Replace("&", "&&", StringComparison.Ordinal)}");
                item.Click += async (_, _) => await ReviewStep1CamerasAsync(image);
                groundPointMenu.Items.Add(item);
            }
        }
        if (groundPointMenu.Items.Count > 0)
            groundPointMenu.Show(screen);
    }

    private IEnumerable<PhotogrammetryGroundSource> VisibleGroundSources() => layerPresentation.ImportedFiles
        ? (groundControl?.Sources ?? []).Where(source => SourceView(source.Id).Visible) : [];

    private void ApplyFlightMapLayers()
    {
        flightMap.SetFlightCameraVisibility(layerPresentation.Cameras, layerPresentation.CameraLabels);
        flightMap.SetFlightSurfaceVisibility(layerPresentation.DepthHeatmap, layerPresentation.OrthoPreview);
        flightMap.SetFlightDenseSampleVisibility(layerPresentation.DenseSamples);
        var marked = groundControl?.Marks.Select(mark => mark.PointId).ToHashSet() ?? [];
        var flags = groundControl?.QcFlaggedPoints.ToHashSet() ?? [];
        var visiblePoints = VisibleGroundSources().SelectMany(source => source.Points.Select(point =>
        {
            string label = SourceView(source.Id).Labels switch
            {
                GroundLabels.Number => point.Name,
                GroundLabels.Description => point.Description,
                _ => ""
            };
            var style = (point.IsGcp, flags.Contains(point.Id), marked.Contains(point.Id)) switch
            {
                (false, _, _) => FlightGroundControlStyle.SurveyPoint,
                (true, true, _) => FlightGroundControlStyle.GcpQcFlagged,
                (true, false, true) => FlightGroundControlStyle.GcpMarked,
                _ => FlightGroundControlStyle.GcpUnmarked
            };
            return new FlightGroundControlMarker(point.Id, label, ToMapCoordinate(point), style);
        })).ToArray();
        flightMap.SetGroundControlLocations(visiblePoints);
        int visibleCameras = layerPresentation.Cameras ? flightPhotoMarkers.Count : 0;
        UpdateSurfaceLayerNames();
        flightLocationsStatus.Text = groundControlIssue is null
            ? $"{visibleCameras:N0} camera locations · {visiblePoints.Length:N0} GCPs"
            : $"{visibleCameras:N0} camera locations · GCPs unavailable";
        tooltips.SetToolTip(flightLocationsStatus, groundControlIssue ??
            (visiblePoints.Any(point => point.Style != FlightGroundControlStyle.SurveyPoint)
                ? "Red + · GCP without marks\nGreen + · GCP with saved marks\nYellow + · GCP flagged for QC" : null));
        UpdateFlightMapBasemap();
    }

    private static MapCoordinate ToMapCoordinate(PhotogrammetryGroundPoint point) => new(point.Location.Longitude, point.Location.Latitude);

    private IEnumerable<MapCoordinate> VisibleFlightMapCoordinates() =>
        (layerPresentation.Cameras ? flightPhotoMarkers.Select(photo => photo.Location) : [])
        .Concat(VisibleGroundSources().SelectMany(source => source.Points.Select(ToMapCoordinate)))
        .Concat(flightMap.VisibleFlightSurfaceCoordinates());

    private void UpdateSurfaceLayerNames()
    {
        int views = flightMap.FlightCompletedDepthViewCount;
        int tiles = flightMap.FlightOrthomosaicTileCount;
        string depth = views > 0 ? $"Depth-view heatmap ({views:N0})" : "Depth-view heatmap";
        string ortho = tiles > 0 ? $"Orthomosaic preview ({tiles:N0})" : "Orthomosaic preview";
        if (depthHeatmapLayer.Text != depth)
            depthHeatmapLayer.Text = depth;
        if (orthoPreviewLayer.Text != ortho)
            orthoPreviewLayer.Text = ortho;
        int samples = flightMap.FlightDenseSampleCount;
        string dense = samples > 0 ? $"Live dense samples ({samples:N0})" : "Live dense samples";
        if (denseSampleLayer.Text != dense)
            denseSampleLayer.Text = dense;
        fitFlightMap.Enabled = VisibleFlightMapCoordinates().Any();
    }

    private void FitVisibleMap()
    {
        var extent = VisibleFlightMapCoordinates().ToArray();
        if (extent.Length == 0 || !flightMap.FlightViewportReady)
            return;
        flightMap.ZoomToFlightLocations(extent);
        fittedFlightMap = true;
        UpdateFlightMapBasemap();
    }

    private SourceLayerPresentation SourceView(Guid id)
    {
        if (!layerPresentation.Sources.TryGetValue(id, out var view))
        {
            view = new SourceLayerPresentation();
            layerPresentation.Sources.Add(id, view);
        }
        return view;
    }

    private enum GroundLabels { Number, Description, None }

    private sealed class FlightLayerPresentation
    {
        public bool Cameras { get; set; } = true;
        public bool ImportedFiles { get; set; } = true;
        public bool Basemap { get; set; } = true;
        public bool CameraLabels { get; set; }
        public bool DepthHeatmap { get; set; } = true;
        public bool DenseSamples { get; set; } = true;
        public bool OrthoPreview { get; set; } = true;
        public Dictionary<Guid, SourceLayerPresentation> Sources { get; } = [];
    }

    private sealed class SourceLayerPresentation
    {
        public bool Visible { get; set; } = true;
        public GroundLabels Labels { get; set; }
    }
}
