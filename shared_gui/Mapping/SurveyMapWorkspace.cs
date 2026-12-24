using System.Drawing.Drawing2D;
using System.ComponentModel;
using System.Diagnostics;

namespace Wylas.Gnss.Desktop.Mapping;

internal readonly record struct MapCoordinate(double Longitude, double Latitude);
internal sealed record MapMarker(string Label, MapCoordinate Coordinate);

/// <summary>Visible-viewport OSM map for the project workspace.</summary>
internal sealed partial class SurveyMapWorkspace : UserControl
{
    private readonly HttpClient http = new();
    private readonly Dictionary<(int Z, int X, int Y), Image> images = [];
    private readonly HashSet<(int Z, int X, int Y)> requested = [];
    private readonly SemaphoreSlim downloads = new(4);
    private readonly CancellationTokenSource close = new();
    private readonly MapCanvas canvas;
    private readonly ToolStrip status = new() { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Bottom };
    private IReadOnlyList<MapMarker> markers = [];
    private IReadOnlyList<(MapCoordinate Camera, bool Adjusted)> flightCameras = [];
    private IReadOnlyList<MapMarker> matchMarkers = [];
    private (MapCoordinate A, MapCoordinate B)[] routes = [];
    private (MapCoordinate A, MapCoordinate B, bool Fixed)[] reviewVectors = [];
    private MapCoordinate center = new(-111, 43);
    private int zoom = 5;
    private double screenScale = 1;
    private Point? mouse;
    private Point mouseOrigin;
    private bool dragging;
    private readonly bool flightMapOnly;

    public event Action<MapCoordinate>? LocationPicked;
    public event Action<MapCoordinate, Point, string?>? ContextRequested;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? ProjectMapDirectory
    {
        get => mapDirectory;
        set => SetProjectMapDirectory(value);
    }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool TilesEnabled { get; set; } = Environment.GetEnvironmentVariable("WYLAS_STUDIO_SMOKE_MAP") != "1";

    public SurveyMapWorkspace() : this(flightMapOnly: false) { }

    internal SurveyMapWorkspace(bool flightMapOnly, bool draftingOverview = false)
    {
        this.flightMapOnly = flightMapOnly;
        if (flightMapOnly)
            TilesEnabled = false;
        http.Timeout = TimeSpan.FromSeconds(30);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WYLAS-GNSS-Studio/0.1");
        mapServices = new(http);
        canvas = new(this) { Dock = DockStyle.Fill };
        var attribution = new ToolStripLabel("© OpenStreetMap contributors") { IsLink = true };
        attribution.Click += (_, _) => Process.Start(new ProcessStartInfo("https://www.openstreetmap.org/copyright")
            { UseShellExecute = true });
        status.Items.Add(attribution);
        var tools = new ToolStrip { Dock = DockStyle.Top, GripStyle = ToolStripGripStyle.Hidden };
        tools.Items.Add("Zoom in", null, (_, _) => ChangeZoom(1, new(canvas.Width / 2, canvas.Height / 2)));
        tools.Items.Add("Zoom out", null, (_, _) => ChangeZoom(-1, new(canvas.Width / 2, canvas.Height / 2)));
        if (!flightMapOnly)
            ConfigureNavigation(tools, draftingOverview);
        Controls.Add(canvas);
        Controls.Add(tools);
        Controls.Add(status);
        canvas.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                canvas.Focus();
                mouse = mouseOrigin = e.Location;
                dragging = false;
                canvas.Capture = true;
            }
        };
        canvas.MouseMove += (_, e) =>
        {
            if (mouse is not { } previous)
                return;
            if (areaSelection)
            {
                areaEnd = e.Location;
                canvas.Invalidate();
                return;
            }
            dragging |= Math.Abs(e.X - mouseOrigin.X) + Math.Abs(e.Y - mouseOrigin.Y) > 4;
            if (!dragging)
                return;
            HasFlightMapNavigation = true;
            var world = Project(center, zoom);
            center = Unproject(world.X + (previous.X - e.X) / screenScale, world.Y + (previous.Y - e.Y) / screenScale, zoom);
            mouse = e.Location;
            if (flightMapOnly)
                FlightScaleChanged?.Invoke(this, EventArgs.Empty);
            canvas.Invalidate();
        };
        canvas.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right)
            {
                if (flightMapOnly)
                {
                    PickFlightMapContext(e.Location);
                    return;
                }
                var pivot = Project(center, zoom);
                double left = pivot.X - canvas.Width / (2 * screenScale), top = pivot.Y - canvas.Height / (2 * screenScale);
                var target = matchMarkers.FirstOrDefault(marker =>
                {
                    var pixel = Screen(marker.Coordinate, left, top);
                    return Math.Abs(pixel.X - e.X) <= 8 && Math.Abs(pixel.Y - e.Y) <= 8;
                });
                ContextRequested?.Invoke(At(e.Location), canvas.PointToScreen(e.Location), target?.Label);
            }
            if (e.Button != MouseButtons.Left || mouse is null)
                return;
            mouse = null;
            canvas.Capture = false;
            bool moved = dragging;
            dragging = false;
            if (scopeSelection is not null)
                CompleteScopeSelection(e.Location);
            else if (!moved)
                LocationPicked?.Invoke(At(e.Location));
            canvas.Invalidate();
        };
        canvas.MouseWheel += (_, e) => ChangeZoom(Math.Sign(e.Delta), e.Location);
        canvas.DpiChangedAfterParent += (_, _) => FlightScaleChanged?.Invoke(this, EventArgs.Empty);
        if (flightMapOnly)
            ConfigureFlightSurfaceOverlayInput();
    }

    public void ZoomTo(IReadOnlyList<MapCoordinate> positions)
    {
        if (positions.Count == 0)
            return;
        double west = positions.Min(point => point.Longitude), east = positions.Max(point => point.Longitude);
        double south = positions.Min(point => point.Latitude), north = positions.Max(point => point.Latitude);
        center = new((west + east) / 2, (south + north) / 2);
        screenScale = 1;
        zoom = 4;
        for (int level = 5; level <= 17; level++)
        {
            var ul = Project(new(west, north), level);
            var lr = Project(new(east, south), level);
            if (lr.X - ul.X > canvas.Width * .8 || lr.Y - ul.Y > canvas.Height * .8)
                break;
            zoom = level;
        }
        if (flightMapOnly)
            FlightScaleChanged?.Invoke(this, EventArgs.Empty);
        canvas.Invalidate();
    }

    public void SetMarkers(IEnumerable<MapMarker> values)
    {
        markers = values.ToArray();
        canvas.Invalidate();
    }

    public void SetFlightReview(IEnumerable<(MapCoordinate Camera, bool Adjusted)> cameras, IEnumerable<MapMarker> matches)
    {
        flightCameras = cameras.ToArray();
        matchMarkers = matches.ToArray();
        canvas.Invalidate();
    }

    public void SetRoutes(IEnumerable<(MapCoordinate From, MapCoordinate To)> values)
    {
        routes = values.ToArray();
        canvas.Invalidate();
    }

    public void SetReviewVectors(IEnumerable<(MapCoordinate From, MapCoordinate To, bool Fixed)> values)
    {
        reviewVectors = values.ToArray();
        canvas.Invalidate();
    }

    private void ChangeZoom(int direction, Point mousePoint)
    {
        if (direction == 0)
            return;
        HasFlightMapNavigation = true;
        var before = At(mousePoint);
        if (flightMapOnly && zoom == 19 && (direction > 0 || screenScale > 1))
            screenScale = Math.Clamp(screenScale * Math.Pow(2, direction), 1, 64);
        else
        {
            zoom = Math.Clamp(zoom + direction, 2, 19);
            screenScale = 1;
        }
        var world = Project(before, zoom);
        center = Unproject(world.X - (mousePoint.X - canvas.Width / 2d) / screenScale,
            world.Y - (mousePoint.Y - canvas.Height / 2d) / screenScale, zoom);
        if (flightMapOnly)
            FlightScaleChanged?.Invoke(this, EventArgs.Empty);
        canvas.Invalidate();
    }

    private MapCoordinate At(Point point)
    {
        var world = Project(center, zoom);
        return Unproject(world.X + (point.X - canvas.Width / 2d) / screenScale,
            world.Y + (point.Y - canvas.Height / 2d) / screenScale, zoom);
    }

    private void Render(Graphics graphics)
    {
        graphics.Clear(Color.FromArgb(238, 243, 245));
        var pivot = Project(center, zoom);
        double left = pivot.X - canvas.Width / (2 * screenScale), top = pivot.Y - canvas.Height / (2 * screenScale);
        int tiles = 1 << zoom;
        bool requestTiles = TilesEnabled && (!flightMapOnly || Environment.GetEnvironmentVariable("WYLAS_STUDIO_SMOKE_MAP") != "1");
        bool drewBasemap = false;
        for (int tileX = (int)Math.Floor(left / 256); tileX <= (left + canvas.Width / screenScale) / 256; tileX++)
        for (int tileY = Math.Max(0, (int)Math.Floor(top / 256)); tileY < tiles && tileY <= (top + canvas.Height / screenScale) / 256; tileY++)
        {
            var key = (zoom, (tileX % tiles + tiles) % tiles, tileY);
            int tileLeft = (int)Math.Round((tileX * 256 - left) * screenScale);
            int tileTop = (int)Math.Round((tileY * 256 - top) * screenScale);
            var box = Rectangle.FromLTRB(tileLeft, tileTop, (int)Math.Round(((tileX + 1) * 256 - left) * screenScale),
                (int)Math.Round(((tileY + 1) * 256 - top) * screenScale));
            if (TilesEnabled && images.TryGetValue(key, out var image))
            {
                graphics.DrawImage(image, box);
                drewBasemap = true;
            }
            else if (requestTiles && !dragging && requested.Add(key))
                _ = ReadTileAsync(key);
        }
        if (flightMapOnly && !drewBasemap)
            RenderFlightGrid(graphics, left, top);
        RenderFlightSurfaceOverlays(graphics, left, top, pivot.X);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        RenderPlss(graphics, left, top);
        using var line = new Pen(Color.FromArgb(196, 22, 101, 134), 2);
        foreach (var route in routes)
            graphics.DrawLine(line, Screen(route.A, left, top), Screen(route.B, left, top));
        using var arrow = new AdjustableArrowCap(4, 5);
        using var fixedPen = new Pen(Color.FromArgb(128, 80, 46, 145), 1.6f) { CustomEndCap = arrow };
        using var floatPen = new Pen(Color.FromArgb(130, 171, 72, 24), 1.3f) { DashStyle = DashStyle.Dash, CustomEndCap = arrow };
        foreach (var vector in reviewVectors)
        {
            var from = Screen(vector.A, left, top);
            var to = Screen(vector.B, left, top);
            if (RectangleF.FromLTRB(Math.Min(from.X, to.X) - 2, Math.Min(from.Y, to.Y) - 2,
                    Math.Max(from.X, to.X) + 2, Math.Max(from.Y, to.Y) + 2).IntersectsWith(canvas.ClientRectangle))
                graphics.DrawLine(vector.Fixed ? fixedPen : floatPen, from, to);
        }
        using var pointBrush = new SolidBrush(DesktopTheme.Navy);
        foreach (var marker in markers)
        {
            var point = Screen(marker.Coordinate, left, top);
            float x = point.X, y = point.Y;
            if (x < 0 || y < 0 || x > canvas.Width || y > canvas.Height)
                continue;
            graphics.FillEllipse(Brushes.White, x - 5, y - 5, 10, 10);
            graphics.FillEllipse(pointBrush, x - 3, y - 3, 6, 6);
            if (zoom >= 13 || markers.Count < 45)
                graphics.DrawString(marker.Label, Font, pointBrush, x + 6, y - 11);
        }
        using var originalPhoto = new SolidBrush(Color.FromArgb(158, 123, 61, 171));
        using var correctedPhoto = new SolidBrush(Color.FromArgb(172, 9, 112, 87));
        foreach (var camera in flightCameras)
        {
            var point = Screen(camera.Camera, left, top);
            if (canvas.ClientRectangle.Contains(Point.Truncate(point)))
                graphics.FillEllipse(camera.Adjusted ? correctedPhoto : originalPhoto, point.X - 2, point.Y - 2, 4, 4);
        }
        RenderFlightPhotoLocations(graphics, left, top, pivot.X);
        RenderFlightGroundControl(graphics, left, top, pivot.X);
        using var matchBrush = new SolidBrush(Color.FromArgb(140, 64, 10));
        foreach (var marker in matchMarkers)
        {
            var point = Screen(marker.Coordinate, left, top);
            if (!canvas.ClientRectangle.Contains(Point.Truncate(point)))
                continue;
            graphics.FillRectangle(Brushes.White, point.X - 5, point.Y - 5, 10, 10);
            graphics.FillRectangle(matchBrush, point.X - 3, point.Y - 3, 6, 6);
            graphics.DrawString(marker.Label, Font, matchBrush, point.X + 6, point.Y - 11);
        }
        if (areaSelection && mouse is not null && areaEnd is { } endpoint)
            graphics.DrawRectangle(Pens.DarkCyan, Rectangle.FromLTRB(Math.Min(mouseOrigin.X, endpoint.X),
                Math.Min(mouseOrigin.Y, endpoint.Y), Math.Max(mouseOrigin.X, endpoint.X), Math.Max(mouseOrigin.Y, endpoint.Y)));
    }

    private PointF Screen(MapCoordinate coordinate, double left, double top)
    {
        var value = Project(coordinate, zoom);
        return new((float)((value.X - left) * screenScale), (float)((value.Y - top) * screenScale));
    }

    private async Task ReadTileAsync((int Z, int X, int Y) tile)
    {
        var token = close.Token;
        try
        {
            await downloads.WaitAsync(token);
            try
            {
                if (flightMapOnly && !TilesEnabled)
                {
                    requested.Remove(tile);
                    return;
                }
                string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WYLAS", "OSM", $"{tile.Z}-{tile.X}-{tile.Y}.png");
                byte[] data;
                string expiry = local + ".expires";
                if (File.Exists(local) && (File.Exists(expiry) ? File.GetLastWriteTimeUtc(expiry) : File.GetLastWriteTimeUtc(local).AddDays(7)) > DateTime.UtcNow)
                    data = await File.ReadAllBytesAsync(local, token);
                else
                {
                    var response = await ReadUncachedTileAsync(tile, local, token);
                    if (response is null)
                    {
                        requested.Remove(tile);
                        return;
                    }
                    data = response;
                }
                using var stream = new MemoryStream(data);
                using var source = Image.FromStream(stream);
                if (!IsDisposed)
                {
                    if (images.Count >= 160)
                    {
                        var old = images.First();
                        old.Value.Dispose();
                        images.Remove(old.Key);
                        requested.Remove(old.Key);
                    }
                    images[tile] = new Bitmap(source);
                    canvas.Invalidate();
                }
            }
            finally { downloads.Release(); }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
            or OperationCanceledException or ArgumentException)
        {
            if (!IsDisposed)
                status.Items[0].ToolTipText = "The current basemap tile is unavailable.";
        }
    }

    private static (double X, double Y) Project(MapCoordinate point, int level)
    {
        double size = 256d * (1 << level);
        double latitude = Math.Clamp(point.Latitude, -85.05112878, 85.05112878) * Math.PI / 180;
        return ((point.Longitude + 180) * size / 360, (1 - Math.Asinh(Math.Tan(latitude)) / Math.PI) * size / 2);
    }

    private static MapCoordinate Unproject(double x, double y, int level)
    {
        double size = 256d * (1 << level);
        return new((x % size + size) % size * 360 / size - 180,
            Math.Atan(Math.Sinh(Math.PI * (1 - 2 * Math.Clamp(y, 0, size) / size))) * 180 / Math.PI);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            close.Cancel();
            http.Dispose();
            DisposeNavigation();
            ReleaseOrthomosaicTiles();
            foreach (var image in images.Values)
                image.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class MapCanvas : Control
    {
        private readonly SurveyMapWorkspace parent;
        public MapCanvas(SurveyMapWorkspace parent)
        {
            this.parent = parent;
            SetStyle(ControlStyles.Selectable, true);
            TabStop = true;
            DoubleBuffered = true;
            ResizeRedraw = true;
        }
        protected override void OnPaint(PaintEventArgs e) => parent.Render(e.Graphics);
    }
}
