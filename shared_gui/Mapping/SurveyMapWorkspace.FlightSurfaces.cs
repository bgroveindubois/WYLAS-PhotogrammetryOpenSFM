using System.Drawing.Drawing2D;
using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop.Mapping;

internal sealed partial class SurveyMapWorkspace
{
    private const int DepthGridPixels = 64;
    private const int MaxOrthomosaicPreviewTiles = 256;
    private const int MaximumLiveDenseSamples = 12_000;
    private const long MaxOrthomosaicPreviewBytes = 64L * 1024 * 1024;
    private static readonly Color[] DepthCellColors =
    [
        Color.FromArgb(119, 33, 149, 193),
        Color.FromArgb(143, 66, 151, 81),
        Color.FromArgb(168, 232, 156, 40),
        Color.FromArgb(184, 187, 55, 36)
    ];

    private readonly Dictionary<string, MapCoordinate> completedDepthViews = new(StringComparer.Ordinal);
    private readonly Dictionary<(int X, int Y), int> completedDepthCells = [];
    private readonly Dictionary<string, OrthomosaicPreview> orthomosaicTiles = new(StringComparer.Ordinal);
    private readonly List<(MapCoordinate Location, Color Color)> denseSamples = [];
    private Random denseSampling = new(42);
    private long sourceDenseSamples;
    private bool showLiveDenseSamples = true;
    private ToolStripLabel? flightSurfaceStatus;
    private Point? flightSurfacePointer;
    private int depthCellLevel = -1;
    private long previewTileSequence;
    private long previewBytes;
    private bool showDepthHeatmap = true;
    private bool showOrthomosaic = true;
    private bool hasCompositedOrtho;

    internal int FlightCompletedDepthViewCount => completedDepthViews.Count;
    internal int FlightOrthomosaicTileCount => orthomosaicTiles.Count;
    internal int FlightDenseSampleCount => denseSamples.Count;

    private void ConfigureFlightSurfaceOverlayInput()
    {
        flightSurfaceStatus = new() { Visible = false, ForeColor = Color.Black };
        status.Items.Add(flightSurfaceStatus);
        canvas.MouseMove += (_, e) =>
        {
            flightSurfacePointer = e.Location;
            RefreshFlightSurfaceStatus();
        };
        canvas.MouseLeave += (_, _) =>
        {
            flightSurfacePointer = null;
            RefreshFlightSurfaceStatus();
        };
        FlightScaleChanged += (_, _) => RefreshFlightSurfaceStatus();
    }

    internal IEnumerable<MapCoordinate> VisibleFlightSurfaceCoordinates()
    {
        if (showDepthHeatmap)
            foreach (var location in completedDepthViews.Values)
                yield return location;
        if (showOrthomosaic)
            foreach (var tile in orthomosaicTiles.Values)
            {
                yield return Unproject(tile.UpperLeft.X, tile.UpperLeft.Y, 0);
                yield return Unproject(tile.UpperRight.X, tile.UpperRight.Y, 0);
                yield return Unproject(tile.LowerLeft.X, tile.LowerLeft.Y, 0);
                yield return Unproject(tile.LowerRight.X, tile.LowerRight.Y, 0);
            }
    }

    internal void SetFlightDenseSampleVisibility(bool visible)
    {
        if (showLiveDenseSamples == visible)
            return;
        showLiveDenseSamples = visible;
        FlightSurfaceChanged();
    }

    internal void RecordFlightDenseSamples(IReadOnlyList<PhotogrammetryDensePreviewPoint> points)
    {
        if (!flightMapOnly || points.Count == 0)
            return;
        foreach (var point in points)
        {
            var location = new MapCoordinate(point.Longitude, point.Latitude);
            if (!CanPlot(location))
                continue;
            sourceDenseSamples++;
            var sample = (location, Color.FromArgb(point.Red, point.Green, point.Blue));
            if (denseSamples.Count < MaximumLiveDenseSamples)
                denseSamples.Add(sample);
            else
            {
                long index = denseSampling.NextInt64(sourceDenseSamples);
                if (index < denseSamples.Count)
                    denseSamples[(int)index] = sample;
            }
        }
        if (showLiveDenseSamples)
            FlightSurfaceChanged();
    }

    internal void ClearFlightDenseSamples()
    {
        if (denseSamples.Count == 0)
            return;
        denseSamples.Clear();
        denseSampling = new(42);
        sourceDenseSamples = 0;
        FlightSurfaceChanged();
    }

    internal void SetFlightSurfaceVisibility(bool heatmap, bool orthomosaic)
    {
        if (showDepthHeatmap == heatmap && showOrthomosaic == orthomosaic)
            return;
        showDepthHeatmap = heatmap;
        showOrthomosaic = orthomosaic;
        FlightSurfaceChanged();
    }

    internal bool RecordFlightDepthView(string imageName, MapCoordinate location)
    {
        if (!flightMapOnly || string.IsNullOrWhiteSpace(imageName) || !CanPlot(location) ||
            !completedDepthViews.TryAdd(imageName, location))
            return false;
        if (depthCellLevel >= 0)
        {
            var cell = DepthCell(location, depthCellLevel);
            completedDepthCells[cell] = completedDepthCells.GetValueOrDefault(cell) + 1;
        }
        FlightSurfaceChanged();
        return true;
    }

    internal bool RemoveFlightDepthView(string imageName)
    {
        if (!completedDepthViews.Remove(imageName, out var location))
            return false;
        if (depthCellLevel >= 0)
        {
            var cell = DepthCell(location, depthCellLevel);
            int remaining = completedDepthCells[cell] - 1;
            if (remaining == 0)
                completedDepthCells.Remove(cell);
            else
                completedDepthCells[cell] = remaining;
        }
        FlightSurfaceChanged();
        return true;
    }

    internal void ClearFlightDepthViews()
    {
        completedDepthViews.Clear();
        completedDepthCells.Clear();
        depthCellLevel = -1;
        FlightSurfaceChanged();
    }

    internal int FlightCompletedDepthViewsAt(MapCoordinate location)
    {
        if (!showDepthHeatmap || completedDepthViews.Count == 0 || !CanPlot(location))
            return 0;
        RefreshDepthCells();
        return completedDepthCells.GetValueOrDefault(DepthCell(location, depthCellLevel));
    }

    internal Color FlightSurfacePixelForSmoke(MapCoordinate location)
    {
        if (!FlightViewportReady || Environment.GetEnvironmentVariable("WYLAS_STUDIO_SMOKE_MAP") != "1")
            throw new InvalidOperationException("The offline Flight map is required for this smoke check.");
        var pivot = Project(center, zoom);
        double left = pivot.X - canvas.Width / (2 * screenScale);
        double top = pivot.Y - canvas.Height / (2 * screenScale);
        Point target = Point.Round(FlightMarkerPixel(location, left, top, pivot.X));
        if (!canvas.ClientRectangle.Contains(target))
            throw new InvalidOperationException("The smoke check target must be visible in the map.");
        using var pixels = new Bitmap(canvas.Width, canvas.Height);
        using (var graphics = Graphics.FromImage(pixels))
            RenderFlightSurfaceOverlays(graphics, left, top, pivot.X);
        return pixels.GetPixel(target.X, target.Y);
    }

    internal bool AddFlightOrthomosaicTile(PhotogrammetryOrthoPreviewTile tile)
    {
        if (!flightMapOnly || IsDisposed || hasCompositedOrtho && !tile.Composited ||
            tile.Png.Length is < 1 or > 4 * 1024 * 1024)
            return false;
        MapCoordinate upperLeft = ToMapCoordinate(tile.UpperLeft);
        MapCoordinate upperRight = ToMapCoordinate(tile.UpperRight);
        MapCoordinate lowerLeft = ToMapCoordinate(tile.LowerLeft);
        MapCoordinate lowerRight = ToMapCoordinate(tile.LowerRight);
        if (!CanPlot(upperLeft) || !CanPlot(upperRight) || !CanPlot(lowerLeft) || !CanPlot(lowerRight))
            return false;

        Bitmap bitmap;
        try
        {
            using var bytes = new MemoryStream(tile.Png, writable: false);
            using var source = Image.FromStream(bytes);
            if (source.Width is < 1 or > 1024 || source.Height is < 1 or > 1024)
                return false;
            bitmap = new Bitmap(source);
        }
        catch (Exception error) when (error is ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            return false;
        }

        if (tile.Composited && !hasCompositedOrtho)
        {
            ReleaseOrthomosaicTiles();
            hasCompositedOrtho = true;
        }
        long size = 4L * bitmap.Width * bitmap.Height;
        RemoveOrthomosaicTile(tile.Id);
        while (orthomosaicTiles.Count >= MaxOrthomosaicPreviewTiles || previewBytes + size > MaxOrthomosaicPreviewBytes)
            RemoveOrthomosaicTile(orthomosaicTiles.MinBy(entry => entry.Value.Sequence).Key);
        orthomosaicTiles.Add(tile.Id, new(bitmap, Project(upperLeft, 0), Project(upperRight, 0),
            Project(lowerLeft, 0), Project(lowerRight, 0), ++previewTileSequence, size));
        previewBytes += size;
        FlightSurfaceChanged();
        return true;
    }

    internal void ClearFlightOrthomosaicTiles()
    {
        ReleaseOrthomosaicTiles();
        hasCompositedOrtho = false;
        FlightSurfaceChanged();
    }

    private void ReleaseOrthomosaicTiles()
    {
        foreach (var tile in orthomosaicTiles.Values)
            tile.Image.Dispose();
        orthomosaicTiles.Clear();
        previewTileSequence = 0;
        previewBytes = 0;
    }

    private void RemoveOrthomosaicTile(string id)
    {
        if (orthomosaicTiles.Remove(id, out var previous))
        {
            previewBytes -= previous.Bytes;
            previous.Image.Dispose();
        }
    }

    private void FlightSurfaceChanged()
    {
        RefreshFlightSurfaceStatus();
        canvas.Invalidate();
    }

    private void RefreshFlightSurfaceStatus()
    {
        if (flightSurfaceStatus is not { } surfaceStatus)
            return;
        bool depths = showDepthHeatmap && completedDepthViews.Count > 0;
        bool ortho = showOrthomosaic && orthomosaicTiles.Count > 0;
        surfaceStatus.Visible = depths || ortho;
        if (!depths && !ortho)
            return;
        string depth = "";
        if (depths)
        {
            int cellCount = flightSurfacePointer is { } pointer && !dragging && canvas.ClientRectangle.Contains(pointer)
                ? FlightCompletedDepthViewsAt(At(pointer)) : 0;
            depth = cellCount > 0 ? $"Completed depth views: {cellCount:N0} in this cell, {completedDepthViews.Count:N0} on map"
                : $"Completed depth views: {completedDepthViews.Count:N0} on map";
        }
        string pass = hasCompositedOrtho ? "Orthomosaic composite" : "Orthomosaic preview";
        string tileText = ortho ? $"{pass}: {orthomosaicTiles.Count:N0} tiles loaded" : "";
        string text = depths && ortho ? $"{depth}  ·  {tileText}" : depth + tileText;
        if (surfaceStatus.Text != text)
            surfaceStatus.Text = text;
        surfaceStatus.ToolTipText = depths
            ? "Depth view counts are grouped by camera location. The colours show 1, 2–3, 4–7, and 8 or more views per cell."
            : "The map is showing available portions of the orthomosaic as local preview tiles.";
    }

    private void RenderFlightSurfaceOverlays(Graphics graphics, double left, double top, double centerX)
    {
        if (!flightMapOnly)
            return;
        if (showOrthomosaic && orthomosaicTiles.Count > 0)
            RenderFlightOrthomosaic(graphics, left, top, centerX);
        if (showDepthHeatmap && completedDepthViews.Count > 0)
            RenderFlightDepthCells(graphics, left, top);
        if (showLiveDenseSamples && (!showOrthomosaic || orthomosaicTiles.Count == 0) && denseSamples.Count > 0)
            RenderFlightDenseSamples(graphics, left, top, centerX);
    }

    private void RenderFlightDenseSamples(Graphics graphics, double left, double top, double centerX)
    {
        var cells = new HashSet<(int X, int Y)>();
        using var color = new SolidBrush(Color.Black);
        foreach (var sample in denseSamples)
        {
            var point = Point.Truncate(FlightMarkerPixel(sample.Location, left, top, centerX));
            if (!canvas.ClientRectangle.Contains(point) || !cells.Add((point.X / 3, point.Y / 3)))
                continue;
            color.Color = sample.Color;
            graphics.FillRectangle(color, point.X, point.Y, 2, 2);
        }
    }

    private void RenderFlightOrthomosaic(Graphics graphics, double left, double top, double centerX)
    {
        double scale = 1 << zoom;
        double worldWidth = 256 * scale;
        var interpolation = graphics.InterpolationMode;
        graphics.InterpolationMode = InterpolationMode.Bilinear;
        foreach (var tile in orthomosaicTiles.Values.OrderBy(tile => tile.Sequence))
        {
            double anchor = centerX + Math.IEEERemainder(tile.UpperLeft.X * scale - centerX, worldWidth);
            PointF upperLeft = ToScreen(tile.UpperLeft);
            PointF upperRight = ToScreen(tile.UpperRight);
            PointF lowerLeft = ToScreen(tile.LowerLeft);
            PointF lowerRight = ToScreen(tile.LowerRight);
            var bounds = RectangleF.FromLTRB(Math.Min(Math.Min(upperLeft.X, upperRight.X), Math.Min(lowerLeft.X, lowerRight.X)),
                Math.Min(Math.Min(upperLeft.Y, upperRight.Y), Math.Min(lowerLeft.Y, lowerRight.Y)),
                Math.Max(Math.Max(upperLeft.X, upperRight.X), Math.Max(lowerLeft.X, lowerRight.X)),
                Math.Max(Math.Max(upperLeft.Y, upperRight.Y), Math.Max(lowerLeft.Y, lowerRight.Y)));
            if (!bounds.IntersectsWith(canvas.ClientRectangle))
                continue;

            double cornerError = double.Hypot(upperRight.X + lowerLeft.X - upperLeft.X - lowerRight.X,
                upperRight.Y + lowerLeft.Y - upperLeft.Y - lowerRight.Y);
            if (cornerError <= 0.25)
                graphics.DrawImage(tile.Image, [upperLeft, upperRight, lowerLeft]);
            else
            {
                DrawTriangle(upperLeft, upperRight, lowerLeft, upperLeft);
                DrawTriangle(lowerRight, upperRight, lowerLeft,
                    new(upperRight.X + lowerLeft.X - lowerRight.X, upperRight.Y + lowerLeft.Y - lowerRight.Y));
            }

            PointF ToScreen((double X, double Y) coordinate) => new(
                (float)((anchor + Math.IEEERemainder(coordinate.X - tile.UpperLeft.X, 256) * scale - left) * screenScale),
                (float)((coordinate.Y * scale - top) * screenScale));

            void DrawTriangle(PointF vertex, PointF right, PointF bottom, PointF imageOrigin)
            {
                using var triangle = new GraphicsPath();
                triangle.AddPolygon([vertex, right, bottom]);
                var state = graphics.Save();
                graphics.SetClip(triangle, CombineMode.Intersect);
                graphics.DrawImage(tile.Image, [imageOrigin, right, bottom]);
                graphics.Restore(state);
            }
        }
        graphics.InterpolationMode = interpolation;
    }

    private void RenderFlightDepthCells(Graphics graphics, double left, double top)
    {
        RefreshDepthCells();
        int countAroundWorld = 1 << depthCellLevel;
        double worldCellSize = Math.ScaleB(256d, zoom - depthCellLevel);
        float displaySize = (float)(worldCellSize * screenScale);
        int firstX = (int)Math.Floor(left / worldCellSize);
        int lastX = (int)Math.Floor((left + canvas.Width / screenScale) / worldCellSize);
        int firstY = Math.Max(0, (int)Math.Floor(top / worldCellSize));
        int lastY = Math.Min(countAroundWorld - 1, (int)Math.Floor((top + canvas.Height / screenScale) / worldCellSize));
        using var tint = new SolidBrush(DepthCellColors[0]);
        using var rule = new Pen(Color.FromArgb(140, 35, 54, 70));
        for (int row = firstY; row <= lastY; row++)
        for (int column = firstX; column <= lastX; column++)
        {
            int wrapped = (column % countAroundWorld + countAroundWorld) % countAroundWorld;
            if (!completedDepthCells.TryGetValue((wrapped, row), out int count))
                continue;
            float x = (float)((column * worldCellSize - left) * screenScale);
            float y = (float)((row * worldCellSize - top) * screenScale);
            tint.Color = DepthCellColors[Math.Min(DepthCellColors.Length - 1, Math.ILogB(count))];
            graphics.FillRectangle(tint, x, y, displaySize, displaySize);
            graphics.DrawRectangle(rule, x, y, displaySize, displaySize);
        }
    }

    private void RefreshDepthCells()
    {
        int level = zoom + Math.ILogB(screenScale) + Math.ILogB(256 / DepthGridPixels);
        if (level == depthCellLevel)
            return;
        depthCellLevel = level;
        completedDepthCells.Clear();
        foreach (var location in completedDepthViews.Values)
        {
            var cell = DepthCell(location, level);
            completedDepthCells[cell] = completedDepthCells.GetValueOrDefault(cell) + 1;
        }
    }

    private static (int X, int Y) DepthCell(MapCoordinate location, int level)
    {
        var pixel = Project(location, level);
        int width = 1 << level;
        return ((int)Math.Floor(pixel.X / 256) % width, Math.Clamp((int)Math.Floor(pixel.Y / 256), 0, width - 1));
    }

    private static MapCoordinate ToMapCoordinate(ProjectMapPosition position) => new(position.Longitude, position.Latitude);

    private static bool CanPlot(MapCoordinate location) => double.IsFinite(location.Longitude) && double.IsFinite(location.Latitude) &&
        location.Longitude is >= -180 and <= 180 && location.Latitude is >= -85.05112878 and <= 85.05112878;

    private sealed record OrthomosaicPreview(Bitmap Image, (double X, double Y) UpperLeft, (double X, double Y) UpperRight,
        (double X, double Y) LowerLeft, (double X, double Y) LowerRight, long Sequence, long Bytes);
}
