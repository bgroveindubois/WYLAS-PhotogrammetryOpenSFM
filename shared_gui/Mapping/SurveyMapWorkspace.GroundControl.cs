using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop.Mapping;

internal enum FlightGroundControlStyle { SurveyPoint, GcpUnmarked, GcpMarked, GcpQcFlagged }

internal sealed record FlightGroundControlMarker(PhotogrammetryGroundPointId Id, string Label, MapCoordinate Location,
    FlightGroundControlStyle Style);

internal sealed partial class SurveyMapWorkspace
{
    private const double MaximumLabelScale = 200;
    private static readonly Color GroundControlColor = Color.FromArgb(90, 47, 131);
    private IReadOnlyList<FlightGroundControlMarker> groundControlLocations = [];
    private bool showFlightCameras = true;
    private bool showFlightCameraLabels;

    internal event Action<Point, IReadOnlyList<PhotogrammetryGroundPointId>>? GroundControlContextRequested;
    internal event EventHandler? FlightScaleChanged;

    internal void SetFlightCameraVisibility(bool cameras, bool labels)
    {
        showFlightCameras = cameras;
        showFlightCameraLabels = labels;
        canvas.Invalidate();
    }

    internal double FlightScaleDenominator => 2 * Math.PI * 6378137 * Math.Cos(center.Latitude * Math.PI / 180)
        * canvas.DeviceDpi / (0.0254 * 256 * (1 << zoom) * screenScale);

    private bool FlightLabelsAtCurrentScale => FlightScaleDenominator <= MaximumLabelScale;

    internal void SetGroundControlLocations(IReadOnlyList<FlightGroundControlMarker> locations)
    {
        groundControlLocations = locations;
        canvas.Invalidate();
    }

    internal void ZoomToFlightLocations(IReadOnlyList<MapCoordinate> locations)
    {
        if (locations.Count == 0)
            return;
        double origin = locations[0].Longitude;
        var extent = locations.Select(location => location with
            { Longitude = origin + Math.IEEERemainder(location.Longitude - origin, 360) }).ToArray();
        ZoomTo(extent);
    }

    internal IReadOnlyList<string> FlightCamerasAtScreenPoint(Point screenPoint) => FlightPhotosAt(canvas.PointToClient(screenPoint));

    private void PickFlightMapContext(Point pixel)
    {
        var points = GroundControlAt(pixel);
        if (points.Count > 0)
            GroundControlContextRequested?.Invoke(canvas.PointToScreen(pixel), points);
        else
            PickFlightPhotoContext(pixel);
    }

    private IReadOnlyList<PhotogrammetryGroundPointId> GroundControlAt(Point pixel)
    {
        var pivot = Project(center, zoom);
        double left = pivot.X - canvas.Width / (2 * screenScale);
        double top = pivot.Y - canvas.Height / (2 * screenScale);
        double radius = 10d * canvas.DeviceDpi / 96;
        return groundControlLocations.Select(marker =>
        {
            var screen = FlightMarkerPixel(marker.Location, left, top, pivot.X);
            return (marker.Id, Distance: double.Hypot(screen.X - pixel.X, screen.Y - pixel.Y));
        }).Where(hit => hit.Distance <= radius).OrderBy(hit => hit.Distance).Select(hit => hit.Id).ToArray();
    }

    private PointF FlightMarkerPixel(MapCoordinate location, double left, double top, double centerX)
    {
        var world = Project(location, zoom);
        double nearX = centerX + Math.IEEERemainder(world.X - centerX, 256d * (1 << zoom));
        return new((float)((nearX - left) * screenScale), (float)((world.Y - top) * screenScale));
    }

    private void RenderFlightGroundControl(Graphics graphics, double left, double top, double centerX)
    {
        if (groundControlLocations.Count == 0)
            return;
        bool labels = FlightLabelsAtCurrentScale;
        float radius = 6 * canvas.DeviceDpi / 96f;
        using var fill = new SolidBrush(GroundControlColor);
        using var edge = new Pen(Color.White, 2);
        using var lightOutline = new Pen(Color.White, 5 * canvas.DeviceDpi / 96f);
        using var darkOutline = new Pen(Color.FromArgb(52, 45, 16), lightOutline.Width);
        using var unmarked = new Pen(Color.Red, 3 * canvas.DeviceDpi / 96f);
        using var marked = new Pen(Color.ForestGreen, unmarked.Width);
        using var qc = new Pen(Color.Gold, unmarked.Width);
        foreach (var marker in groundControlLocations)
        {
            var point = FlightMarkerPixel(marker.Location, left, top, centerX);
            if (!canvas.ClientRectangle.Contains(Point.Truncate(point)))
                continue;
            if (marker.Style == FlightGroundControlStyle.SurveyPoint)
            {
                PointF[] diamond = [new(point.X, point.Y - radius), new(point.X + radius, point.Y),
                    new(point.X, point.Y + radius), new(point.X - radius, point.Y)];
                graphics.FillPolygon(fill, diamond);
                graphics.DrawPolygon(edge, diamond);
            }
            else
            {
                var pen = marker.Style switch
                {
                    FlightGroundControlStyle.GcpQcFlagged => qc,
                    FlightGroundControlStyle.GcpMarked => marked,
                    _ => unmarked
                };
                DrawPlus(marker.Style == FlightGroundControlStyle.GcpQcFlagged ? darkOutline : lightOutline);
                DrawPlus(pen);

                void DrawPlus(Pen stroke)
                {
                    graphics.DrawLine(stroke, point.X - radius, point.Y, point.X + radius, point.Y);
                    graphics.DrawLine(stroke, point.X, point.Y - radius, point.X, point.Y + radius);
                }
            }
            if (labels)
                DrawFlightMapLabel(graphics, marker.Label, point, radius);
        }
    }

    private void DrawFlightMapLabel(Graphics graphics, string label, PointF point, float radius)
    {
        if (string.IsNullOrWhiteSpace(label))
            return;
        var size = TextRenderer.MeasureText(graphics, label, Font);
        var bounds = new Rectangle((int)(point.X + radius + 2), (int)(point.Y - size.Height / 2f),
            Math.Min(size.Width, 280 * canvas.DeviceDpi / 96), size.Height);
        TextRenderer.DrawText(graphics, label, Font, bounds, Color.Black, Color.White,
            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    internal void VerifyGroundMapMarkerForSmoke(PhotogrammetryGroundPointId id, FlightGroundControlStyle style, Color color)
    {
        if (!FlightViewportReady || Environment.GetEnvironmentVariable("WYLAS_STUDIO_SMOKE_MAP") != "1" ||
            groundControlLocations.SingleOrDefault(marker => marker.Id == id) is not { } target || target.Style != style)
            throw new InvalidOperationException("The offline Flight map did not show the expected ground-control marker state.");
        var saved = (center, zoom, screenScale);
        try
        {
            center = target.Location;
            zoom = 19;
            screenScale = 2;
            var pivot = Project(center, zoom);
            using var bitmap = new Bitmap(canvas.Width, canvas.Height);
            using var graphics = Graphics.FromImage(bitmap);
            RenderFlightGroundControl(graphics, pivot.X - canvas.Width / (2 * screenScale),
                pivot.Y - canvas.Height / (2 * screenScale), pivot.X);
            if (bitmap.GetPixel(canvas.Width / 2, canvas.Height / 2).ToArgb() != color.ToArgb())
                throw new InvalidOperationException("The ground-control marker did not render in its expected color.");
        }
        finally { (center, zoom, screenScale) = saved; }
    }

    internal void VerifyGroundMapScaleForSmoke(MapCoordinate target, PhotogrammetryGroundPointId expected)
    {
        if (!FlightViewportReady || Environment.GetEnvironmentVariable("WYLAS_STUDIO_SMOKE_MAP") != "1")
            throw new InvalidOperationException("The offline Flight map is required for this smoke check.");
        var saved = (center, zoom, screenScale, HasFlightMapNavigation);
        try
        {
            ZoomToFlightLocations([target]);
            var middle = new Point(canvas.Width / 2, canvas.Height / 2);
            if (FlightLabelsAtCurrentScale || !GroundControlAt(middle).Contains(expected))
                throw new InvalidOperationException("The ground-control marker or far-scale label gate did not match the fixture.");
            // An odd viewport dimension puts the true center between pixels. Align the test's mouse anchor with the marker.
            var anchor = Project(target, zoom);
            center = Unproject(anchor.X - (middle.X - canvas.Width / 2d) / screenScale,
                anchor.Y - (middle.Y - canvas.Height / 2d) / screenScale, zoom);
            for (int i = 0; i < 10 && !FlightLabelsAtCurrentScale; i++)
                ChangeZoom(1, middle);
            if (zoom != 19 || screenScale <= 1 || !FlightLabelsAtCurrentScale || !GroundControlAt(middle).Contains(expected))
                throw new InvalidOperationException("Local zoom should enable labels and preserve the selected survey location without a higher tile level.");
            for (int i = 0; i < 10 && FlightLabelsAtCurrentScale; i++)
                ChangeZoom(-1, middle);
            if (FlightLabelsAtCurrentScale)
                throw new InvalidOperationException("Labels should hide again after zooming out past 1:200.");
        }
        finally
        {
            (center, zoom, screenScale, HasFlightMapNavigation) = saved;
            FlightScaleChanged?.Invoke(this, EventArgs.Empty);
            canvas.Invalidate();
        }
    }
}
