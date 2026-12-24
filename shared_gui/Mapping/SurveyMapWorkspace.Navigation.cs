using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Wylas.Gnss.Desktop.Mapping;

internal sealed partial class SurveyMapWorkspace
{
    private readonly ListView layers = new() { Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true,
        FullRowSelect = true, MultiSelect = false, UseCompatibleStateImageBehavior = false, AccessibleName = "PLSS layers" };
    private readonly List<PlssCachedLayer> boundaries = [];
    private readonly ToolStripLabel navigationStatus = new();
    private readonly SurveyMapServices mapServices;
    private readonly ToolTip guidance = new();
    private string? mapDirectory;
    private bool reloadingLayers;
    private bool navigationBusy;
    private bool areaSelection;
    private Point? areaEnd;
    private PlssScope? scopeSelection;

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Control LayersPanel => layers;
    public event Action<string, string>? LayerChanged;

    private void ConfigureNavigation(ToolStrip tools, bool draftingOverview)
    {
        tools.Items.Add(new ToolStripSeparator());
        tools.Items.Add("Find address", null, (_, _) => _ = FindAddressAsync());
        if (!draftingOverview)
            tools.Items.Add("PLSS layers", null, (_, _) => _ = ChoosePlssAsync());
        status.Items.Add(new ToolStripSeparator());
        status.Items.Add(navigationStatus);
        layers.Columns.Add("Layer", 125);
        layers.Columns.Add("Features", 60);
        layers.Columns.Add("Area", 125);
        layers.ItemChecked += (_, e) =>
        {
            if (reloadingLayers || e.Item.Tag is not PlssCachedLayer prior)
                return;
            bool visible = e.Item.Checked;
            string? project = mapDirectory;
            BeginInvoke(() =>
            {
                if (mapDirectory == project && boundaries.Any(row => row.Id == prior.Id))
                    ReplaceLayer(prior with { Visible = visible }, visible ? "Show PLSS layer" : "Hide PLSS layer");
            });
        };
        var context = new ContextMenuStrip();
        context.Opening += (_, args) =>
        {
            while (context.Items.Count > 0)
                context.Items[0].Dispose();
            if (layers.SelectedItems.Count != 1 || layers.SelectedItems[0].Tag is not PlssCachedLayer row)
            {
                context.Items.Add("Add PLSS layer…", null, (_, _) => _ = ChoosePlssAsync());
                return;
            }
            context.Items.Add("Zoom to layer", null, (_, _) => ZoomTo(Extent(row).ToArray()));
            context.Items.Add("Refresh from BLM…", null, (_, _) => _ = ExecutePlssAsync(row.Scope, row));
            context.Items.Add("Redefine area…", null, (_, _) => _ = ChoosePlssAsync(row));
            context.Items.Add(row.Labels ? "Hide labels" : "Show labels", null, (_, _) =>
                ReplaceLayer(row with { Labels = !row.Labels }, "PLSS labels"));
            context.Items.Add("Label size…", null, (_, _) => ChangeLabels(row));
            context.Items.Add("Export layer snapshot…", null, (_, _) => ExportLayer(row));
        };
        layers.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && layers.GetItemAt(e.X, e.Y) is { } item)
                item.Selected = true;
        };
        layers.DoubleClick += (_, _) =>
        {
            if (layers.SelectedItems.Count == 1 && layers.SelectedItems[0].Tag is PlssCachedLayer row)
                ZoomTo(Extent(row).ToArray());
        };
        layers.ContextMenuStrip = context;
        layers.Disposed += (_, _) => context.Dispose();
        guidance.SetToolTip(layers, "Check a cached layer to show it. Right-click to change the area, refresh, export, or resize labels.");
    }

    private async Task FindAddressAsync()
    {
        if (navigationBusy)
            return;
        using var dialog = new MapEntryForm("Find a U.S. street address", "Street address",
            "For example, 4600 Silver Hill Rd, Washington, DC", "Zoom scale 1:", 2000, 100, 5_000_000);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
            return;
        await NavigationAsync("Looking up the address…", async token =>
        {
            var found = await mapServices.FindAddressesAsync(dialog.Query, token);
            var selection = Pick(found, match => match.Label, "Address matches");
            if (selection is null)
                return;
            var location = new MapCoordinate(selection.Location.Longitude, selection.Location.Latitude);
            center = location;
            double metresPerPixel = (double)dialog.Number * .0254 / DeviceDpi;
            double initialResolution = 156543.033928 * Math.Cos(location.Latitude * Math.PI / 180);
            zoom = Math.Clamp((int)Math.Round(Math.Log2(initialResolution / metresPerPixel)), 2, 19);
            screenScale = initialResolution / (1 << zoom) / metresPerPixel;
            canvas.Invalidate();
            navigationStatus.Text = $"Address match • Census • 1:{dialog.Number:N0} at map center";
        });
    }

    private async Task ChoosePlssAsync(PlssCachedLayer? replacing = null)
    {
        if (navigationBusy)
            return;
        if (mapDirectory is null)
        {
            navigationStatus.Text = "Open or create a project to save PLSS layers.";
            return;
        }
        using var dialog = new PlssScopeForm(replacing?.Scope);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
            return;
        var selected = new PlssScope(dialog.Scope, dialog.Layer, dialog.Section, null, null, null);
        if (dialog.Scope is "Point" or "Area")
        {
            scopeSelection = selected;
            replacingLayer = replacing;
            areaSelection = dialog.Scope == "Area";
            areaEnd = null;
            navigationStatus.Text = areaSelection ? "Drag a rectangle to select PLSS download coverage." : "Click a map point to query PLSS.";
            return;
        }
        await NavigationAsync("Finding PLSS township matches…", async token =>
        {
            var found = await mapServices.FindTownshipsAsync(dialog.TownshipQuery, token);
            var township = Pick(found, item => $"{item.Label}  {item.State}  {item.Meridian}  {item.TownshipId}", "PLSS townships");
            if (township is not null)
                await LoadPlssAsync(selected with { TownshipId = township.TownshipId, Label = township.Label }, replacing, token);
        });
    }

    private PlssCachedLayer? replacingLayer;

    private void CompleteScopeSelection(Point endpoint)
    {
        if (scopeSelection is not { } scope)
            return;
        var finish = At(endpoint);
        var start = areaSelection ? At(mouseOrigin) : finish;
        var bounds = new PlssBounds(Math.Min(start.Longitude, finish.Longitude), Math.Min(start.Latitude, finish.Latitude),
            Math.Max(start.Longitude, finish.Longitude), Math.Max(start.Latitude, finish.Latitude));
        var replacing = replacingLayer;
        scopeSelection = null;
        replacingLayer = null;
        areaSelection = false;
        areaEnd = null;
        _ = ExecutePlssAsync(scope with { Bounds = bounds, Label = scope.Mode == "Point" ? "Map point" : "Map area" }, replacing);
    }

    private Task ExecutePlssAsync(PlssScope scope, PlssCachedLayer? replacing) =>
        NavigationAsync("Retrieving PLSS features from BLM…", token => LoadPlssAsync(scope, replacing, token));

    private async Task LoadPlssAsync(PlssScope scope, PlssCachedLayer? replacing, CancellationToken token)
    {
        string? project = mapDirectory;
        IReadOnlyList<PlssFeature> features =
            await mapServices.DownloadPlssAsync(scope.Layer, scope.TownshipId, scope.Section, scope.Bounds, token);
        if (features.Count == 0)
        {
            navigationStatus.Text = "BLM returned no features for this selection.";
            return;
        }
        if (mapDirectory != project)
            return;
        var row = new PlssCachedLayer(replacing?.Id ?? Guid.NewGuid(), scope, features, replacing?.Visible ?? true,
            replacing?.Labels ?? true, replacing?.LabelSize ?? 9, DateTimeOffset.UtcNow);
        ReplaceLayer(row, replacing is null ? "Downloaded PLSS layer" : "Updated PLSS layer");
        ZoomTo(Extent(row).ToArray());
        navigationStatus.Text = $"{features.Count:N0} {scope.Layer} feature(s) • BLM National PLSS";
    }

    private T? Pick<T>(IReadOnlyList<T> matches, Func<T, string> label, string caption) where T : class
    {
        if (matches.Count == 0)
        {
            navigationStatus.Text = "No results matched the search.";
            return null;
        }
        if (matches.Count == 1)
            return matches[0];
        using var choice = new MapResultsForm(caption, matches.Select(label).ToArray());
        return choice.ShowDialog(FindForm()) == DialogResult.OK ? matches[choice.SelectedIndex] : null;
    }

    private async Task NavigationAsync(string message, Func<CancellationToken, Task> run)
    {
        if (navigationBusy)
            return;
        navigationBusy = true;
        navigationStatus.Text = message;
        try { await run(close.Token); }
        catch (OperationCanceledException) { if (!IsDisposed) navigationStatus.Text = "Map request canceled or timed out."; }
        catch (Exception error) { if (!IsDisposed) navigationStatus.Text = error.Message; }
        finally { navigationBusy = false; }
    }

    private void SetProjectMapDirectory(string? folder)
    {
        if (folder == mapDirectory)
            return;
        mapDirectory = folder;
        boundaries.Clear();
        scopeSelection = null;
        areaSelection = false;
        try
        {
            if (LayerPath is { } file && File.Exists(file))
            {
                using var input = File.OpenRead(file);
                boundaries.AddRange(JsonSerializer.Deserialize<PlssCachedLayer[]>(input) ?? []);
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            navigationStatus.Text = $"Could not load saved PLSS layers. {error.Message}";
        }
        RefreshLayers();
    }

    private string? LayerPath => mapDirectory is null ? null : Path.Combine(mapDirectory, "plss-layers.json");

    private void ReplaceLayer(PlssCachedLayer row, string action)
    {
        if (LayerPath is not { } file)
            return;
        int index = boundaries.FindIndex(existing => existing.Id == row.Id);
        var next = boundaries.ToList();
        if (index < 0) next.Add(row);
        else next[index] = row;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temporary = file + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(next));
                File.Move(temporary, file, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            boundaries.Clear();
            boundaries.AddRange(next);
            RefreshLayers(row.Id);
            LayerChanged?.Invoke(action, $"{row.Scope.Layer} • {row.Scope.Label}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            navigationStatus.Text = error.Message;
        }
    }

    private void RefreshLayers(Guid? selected = null)
    {
        reloadingLayers = true;
        layers.BeginUpdate();
        layers.Items.Clear();
        foreach (var row in boundaries)
        {
            var item = new ListViewItem([row.Scope.Layer.ToString(), row.Features.Count.ToString(), row.Scope.Label ?? ""])
                { Tag = row, Checked = row.Visible, Selected = row.Id == selected };
            layers.Items.Add(item);
        }
        layers.EndUpdate();
        reloadingLayers = false;
        canvas.Invalidate();
    }

    private void ChangeLabels(PlssCachedLayer row)
    {
        using var form = new MapEntryForm("PLSS label size", "Layer", "", "Point size", (decimal)row.LabelSize, 6, 32,
            fixedQuery: row.Scope.Layer.ToString());
        if (form.ShowDialog(FindForm()) == DialogResult.OK)
            ReplaceLayer(row with { LabelSize = (float)form.Number }, "PLSS label size");
    }

    private void ExportLayer(PlssCachedLayer row)
    {
        using var dialog = new SaveFileDialog { Filter = "BLM feature snapshot|*.json", DefaultExt = "json",
            FileName = $"PLSS-{row.Scope.Layer}.json", OverwritePrompt = false };
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
            return;
        try
        {
            using var output = new FileStream(dialog.FileName, FileMode.CreateNew);
            JsonSerializer.Serialize(output, new { Provider = SurveyMapServices.PlssSource, Crs = "OGC:CRS84", Layer = row },
                new JsonSerializerOptions { WriteIndented = true });
            LayerChanged?.Invoke("Exported PLSS layer", dialog.FileName);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            navigationStatus.Text = error.Message;
        }
    }

    private static IEnumerable<MapCoordinate> Extent(PlssCachedLayer row) =>
        row.Features.SelectMany(feature => feature.Rings.SelectMany(ring => ring.Select(point => new MapCoordinate(point.Longitude, point.Latitude))));

    private void RenderPlss(Graphics graphics, double left, double top)
    {
        foreach (var row in boundaries.Where(layer => layer.Visible))
        {
            var color = row.Scope.Layer switch
            {
                PlssLayer.Township => Color.FromArgb(19, 103, 143),
                PlssLayer.Section => Color.FromArgb(28, 136, 112),
                _ => Color.FromArgb(135, 85, 55)
            };
            using var border = new Pen(color, row.Scope.Layer == PlssLayer.Township ? 2.2f : 1f);
            using var accent = new SolidBrush(color);
            using var fill = new SolidBrush(Color.FromArgb(22, color));
            using var labels = new Font(Font.FontFamily, row.LabelSize);
            foreach (var feature in row.Features)
            {
                using var shape = new GraphicsPath(FillMode.Alternate);
                foreach (var ring in feature.Rings.Where(ring => ring.Count >= 3))
                    shape.AddPolygon(ring.Select(point => Screen(new(point.Longitude, point.Latitude), left, top)).ToArray());
                if (shape.PointCount == 0)
                    continue;
                var bounds = shape.GetBounds();
                if (!bounds.IntersectsWith(canvas.ClientRectangle))
                    continue;
                graphics.FillPath(fill, shape);
                graphics.DrawPath(border, shape);
                if (row.Labels && Math.Max(bounds.Width, bounds.Height) >= 17)
                    graphics.DrawString(feature.Label, labels, accent, bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
            }
        }
    }

    private async Task<byte[]?> ReadUncachedTileAsync((int Z, int X, int Y) tile, string local, CancellationToken token)
    {
        int size = 1 << zoom;
        var world = Project(center, zoom);
        if (!TilesEnabled || tile.Z != zoom || tile.Y * 256 > world.Y + canvas.Height / (2 * screenScale)
            || (tile.Y + 1) * 256 < world.Y - canvas.Height / (2 * screenScale)
            || Math.Abs(Math.IEEERemainder((tile.X + .5) * 256 - world.X, size * 256d)) > canvas.Width / (2 * screenScale) + 128)
            return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://tile.openstreetmap.org/{tile.Z}/{tile.X}/{tile.Y}.png");
        string tagPath = local + ".etag";
        string modifiedPath = local + ".modified";
        if (File.Exists(local) && File.Exists(tagPath)
            && EntityTagHeaderValue.TryParse(await File.ReadAllTextAsync(tagPath, token), out var tag))
            request.Headers.IfNoneMatch.Add(tag);
        if (File.Exists(local) && File.Exists(modifiedPath) && DateTimeOffset.TryParseExact(
            await File.ReadAllTextAsync(modifiedPath, token), "R", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var modifiedSince))
            request.Headers.IfModifiedSince = modifiedSince;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        byte[] data;
        if (response.StatusCode == HttpStatusCode.NotModified && File.Exists(local))
            data = await File.ReadAllBytesAsync(local, token);
        else
        {
            response.EnsureSuccessStatusCode();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            await using var payload = await response.Content.ReadAsStreamAsync(timeout.Token);
            byte[] buffer = new byte[1_048_577];
            int count = await payload.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, timeout.Token);
            if (count == buffer.Length || count < 8 || !buffer.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}))
                throw new InvalidDataException("The tile service returned an invalid image.");
            data = buffer[..count];
            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            if (response.Headers.CacheControl?.NoStore != true)
            {
                await File.WriteAllBytesAsync(local, data, token);
                if (response.Headers.ETag is { } current)
                    await File.WriteAllTextAsync(tagPath, current.ToString(), token);
                else
                    File.Delete(tagPath);
                if (response.Content.Headers.LastModified is { } modified)
                    await File.WriteAllTextAsync(modifiedPath, modified.ToString("R", CultureInfo.InvariantCulture), token);
                else
                    File.Delete(modifiedPath);
            }
        }
        if (response.Headers.CacheControl?.NoStore == true)
        {
            File.Delete(local);
            File.Delete(tagPath);
            File.Delete(modifiedPath);
            File.Delete(local + ".expires");
        }
        else if (File.Exists(local))
        {
            var received = DateTimeOffset.UtcNow;
            var expiration = response.Headers.CacheControl?.MaxAge is { } lifetime
                ? received + lifetime - (response.Headers.Age ?? TimeSpan.Zero)
                : response.Content.Headers.Expires ?? received.AddDays(7);
            if (response.Headers.CacheControl?.NoCache == true)
                expiration = received;
            await File.WriteAllTextAsync(local + ".expires", "", token);
            File.SetLastWriteTimeUtc(local + ".expires", expiration.UtcDateTime);
        }
        return data;
    }

    private void DisposeNavigation()
    {
        guidance.Dispose();
    }

    private sealed record PlssCachedLayer(Guid Id, PlssScope Scope, IReadOnlyList<PlssFeature> Features, bool Visible,
        bool Labels, float LabelSize, DateTimeOffset RetrievedUtc);

    private sealed record PlssScope(string Mode, PlssLayer Layer, int? Section, string? TownshipId, PlssBounds? Bounds, string? Label);
}
