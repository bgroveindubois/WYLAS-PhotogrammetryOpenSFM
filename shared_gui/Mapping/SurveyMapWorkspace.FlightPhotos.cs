namespace Wylas.Gnss.Desktop.Mapping;

internal sealed class FlightPhotoMarker(string imageName, string? sha256, MapCoordinate location, FlightPhotoMapState state)
{
    public string ImageName { get; } = imageName;
    public string? Sha256 { get; } = sha256;
    public MapCoordinate Location { get; } = location;
    public FlightPhotoMapState State { get; set; } = state;
}

internal sealed partial class SurveyMapWorkspace
{
    private IReadOnlyList<FlightPhotoMarker> flightPhotoLocations = [];

    internal event Action<Point, IReadOnlyList<string>>? FlightPhotoContextRequested;

    internal bool HasFlightMapNavigation { get; private set; }
    internal bool FlightViewportReady => Visible && canvas.ClientSize.Width >= 64 && canvas.ClientSize.Height >= 64;

    internal void ResetFlightMapNavigation() => HasFlightMapNavigation = false;

    internal void SetFlightPhotoLocations(IReadOnlyList<FlightPhotoMarker> locations)
    {
        flightPhotoLocations = locations;
        canvas.Invalidate();
    }

    internal void RefreshFlightPhotoLocations() => canvas.Invalidate();

    private void PickFlightPhotoContext(Point pixel)
    {
        var matches = FlightPhotosAt(pixel);
        if (matches.Count > 0)
            FlightPhotoContextRequested?.Invoke(canvas.PointToScreen(pixel), matches);
    }

    private IReadOnlyList<string> FlightPhotosAt(Point pixel)
    {
        if (!showFlightCameras)
            return [];
        var pivot = Project(center, zoom);
        double left = pivot.X - canvas.Width / (2 * screenScale);
        double top = pivot.Y - canvas.Height / (2 * screenScale);
        double hitRadius = 9d * DeviceDpi / 96;
        var hits = new List<(FlightPhotoMarker Photo, double Distance)>();
        foreach (var photo in flightPhotoLocations)
        {
            if (photo.State is not (FlightPhotoMapState.Unregistered or FlightPhotoMapState.Registered))
                continue;
            var screen = FlightMarkerPixel(photo.Location, left, top, pivot.X);
            double distance = double.Hypot(screen.X - pixel.X, screen.Y - pixel.Y);
            if (distance <= hitRadius)
                hits.Add((photo, distance));
        }
        return hits.OrderBy(hit => hit.Photo.State != FlightPhotoMapState.Unregistered)
            .ThenBy(hit => hit.Distance)
            .Select(hit => hit.Photo.ImageName)
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static Color FlightPhotoColor(FlightPhotoMapState state) => state switch
    {
        FlightPhotoMapState.Waiting => Color.FromArgb(192, 45, 59),
        FlightPhotoMapState.Reading => Color.FromArgb(250, 204, 52),
        FlightPhotoMapState.Features => Color.FromArgb(29, 109, 190),
        FlightPhotoMapState.Registering => Color.FromArgb(123, 62, 163),
        FlightPhotoMapState.Registered => Color.FromArgb(15, 135, 77),
        FlightPhotoMapState.Unregistered => Color.FromArgb(185, 103, 17),
        _ => Color.FromArgb(112, 123, 134)
    };

    private void RenderFlightGrid(Graphics graphics, double left, double top)
    {
        using var rule = new Pen(Color.FromArgb(223, 231, 235));
        const int cell = 64;
        double right = left + canvas.Width / screenScale;
        double bottom = top + canvas.Height / screenScale;
        for (double x = Math.Ceiling(left / cell) * cell; x < right; x += cell)
            graphics.DrawLine(rule, (float)((x - left) * screenScale), 0, (float)((x - left) * screenScale), canvas.Height);
        for (double y = Math.Ceiling(top / cell) * cell; y < bottom; y += cell)
            graphics.DrawLine(rule, 0, (float)((y - top) * screenScale), canvas.Width, (float)((y - top) * screenScale));
    }

    private void RenderFlightPhotoLocations(Graphics graphics, double left, double top, double centerX)
    {
        if (!showFlightCameras || flightPhotoLocations.Count == 0)
            return;
        using var fill = new SolidBrush(Color.Empty);
        using var ring = new Pen(Color.Empty, 2);
        using var edge = new Pen(DesktopTheme.Navy, 1);
        float radius = Math.Max(3.5f, 4.5f * DeviceDpi / 96f);
        bool labels = showFlightCameraLabels && FlightLabelsAtCurrentScale;
        // Keep currently processed photos visible where nearby camera symbols overlap.
        foreach (bool active in new[] { false, true })
        foreach (var marker in flightPhotoLocations)
        {
            bool working = marker.State is FlightPhotoMapState.Reading or FlightPhotoMapState.Features or FlightPhotoMapState.Registering;
            if (working != active)
                continue;
            var point = FlightMarkerPixel(marker.Location, left, top, centerX);
            if (!canvas.ClientRectangle.Contains(Point.Truncate(point)))
                continue;
            var bounds = new RectangleF(point.X - radius, point.Y - radius, radius * 2, radius * 2);
            var color = FlightPhotoColor(marker.State);
            graphics.FillEllipse(Brushes.White, RectangleF.Inflate(bounds, 1.4f, 1.4f));
            if (marker.State == FlightPhotoMapState.Unregistered)
            {
                ring.Color = color;
                graphics.DrawEllipse(ring, bounds);
            }
            else
            {
                fill.Color = color;
                graphics.FillEllipse(fill, bounds);
                graphics.DrawEllipse(edge, bounds);
            }
            if (labels)
                DrawFlightMapLabel(graphics, marker.ImageName, point, radius);
        }
    }

    internal bool VerifyFlightMapOfflineRenderingForSmoke(string? outputPath)
    {
        if (!flightMapOnly || !FlightViewportReady || flightPhotoLocations.Count == 0 ||
            Environment.GetEnvironmentVariable("WYLAS_STUDIO_SMOKE_MAP") != "1")
            return false;
        var pivot = Project(center, zoom);
        double left = pivot.X - canvas.Width / (2 * screenScale), top = pivot.Y - canvas.Height / (2 * screenScale);
        double size = 256d * (1 << zoom);
        if (!flightPhotoLocations.All(photo =>
        {
            var projected = Project(photo.Location, zoom);
            double x = pivot.X + Math.IEEERemainder(projected.X - pivot.X, size);
            return canvas.ClientRectangle.Contains(Point.Truncate(new PointF((float)((x - left) * screenScale),
                (float)((projected.Y - top) * screenScale))));
        }))
            return false;

        int tiles = 1 << zoom;
        var key = (zoom, ((int)(pivot.X / 256) % tiles + tiles) % tiles, (int)(pivot.Y / 256));
        var originalMarkers = flightPhotoLocations;
        bool originalBasemap = TilesEnabled;
        images.Remove(key, out var originalTile);
        using var cachedLocal = new Bitmap(256, 256);
        var sentinel = Color.FromArgb(255, 0, 252);
        using (var graphics = Graphics.FromImage(cachedLocal))
            graphics.Clear(sentinel);
        images.Add(key, cachedLocal);
        try
        {
            var states = Enum.GetValues<FlightPhotoMapState>();
            flightPhotoLocations = states.Select((state, i) => new FlightPhotoMarker(state.ToString(), null,
                At(new Point(canvas.Width * (i + 1) / (states.Length + 1), canvas.Height / 2)), state)).ToArray();
            int failed = Array.IndexOf(states, FlightPhotoMapState.Unregistered);
            var failedPixel = new Point(canvas.Width * (failed + 1) / (states.Length + 1), canvas.Height / 2);
            if (FlightPhotosAt(failedPixel).FirstOrDefault() != nameof(FlightPhotoMapState.Unregistered))
                return false;
            TilesEnabled = true;
            using var warm = DrawSmokeBitmap();
            if (!HasColor(warm, sentinel))
                return false;
            TilesEnabled = false;
            using var offline = DrawSmokeBitmap();
            if (HasColor(offline, sentinel) || states.Any(state => !HasColor(offline, FlightPhotoColor(state))))
                return false;
            if (outputPath is not null)
            {
                flightPhotoLocations = originalMarkers;
                using var actual = DrawSmokeBitmap();
                actual.Save(outputPath, System.Drawing.Imaging.ImageFormat.Png);
            }
            return true;
        }
        finally
        {
            images.Remove(key);
            if (originalTile is not null)
                images.Add(key, originalTile);
            flightPhotoLocations = originalMarkers;
            TilesEnabled = originalBasemap;
        }

        Bitmap DrawSmokeBitmap()
        {
            var bitmap = new Bitmap(canvas.Width, canvas.Height);
            using var graphics = Graphics.FromImage(bitmap);
            Render(graphics);
            return bitmap;
        }

        static bool HasColor(Bitmap bitmap, Color color)
        {
            int expected = color.ToArgb();
            for (int y = 0; y < bitmap.Height; y++)
                for (int x = 0; x < bitmap.Width; x++)
                    if (bitmap.GetPixel(x, y).ToArgb() == expected)
                        return true;
            return false;
        }
    }
}
