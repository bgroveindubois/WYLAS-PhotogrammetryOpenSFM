using System.Drawing.Drawing2D;
using System.Globalization;
using System.Security.Cryptography;
using Wylas.Gnss.Core.Drone;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed class PhotogrammetryGroundMarkDialog : Form
{
    internal sealed record Photo(string Name, string Path, string Sha256, int Width, int Height, Pix4dPixel? Predicted);
    internal sealed record Residual(string Image, double? EastMetres, double? NorthMetres, double? HorizontalMetres, string? Issue);

    private readonly IReadOnlyList<Photo> photos;
    private readonly Dictionary<string, Pix4dPixel> marks;
    private readonly Func<Photo, Pix4dPixel, CancellationToken, Task> store;
    private readonly Func<string, CancellationToken, Task> remove;
    private readonly Func<CancellationToken, Task<IReadOnlyList<Residual>>> measure;
    private readonly LinearUnit xyUnit;
    private readonly CancellationTokenSource life = new();
    private readonly ImageCanvas canvas = new() { Dock = DockStyle.Fill };
    private readonly DataGridView catalogue = Grid();
    private readonly DataGridView bins = Grid();
    private readonly DataGridView details = Grid();
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage residualTab = new("Residual bins");
    private readonly Label feedback = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label residualSummary = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Button save = new() { Text = "Save mark", AutoSize = true, Enabled = false };
    private readonly Button clear = new() { Text = "Remove mark", AutoSize = true, Enabled = false };
    private int loading;
    private bool writing;
    private bool measuring;
    private bool residualsDirty = true;
    private Photo? active;

    internal PhotogrammetryGroundMarkDialog(string pointName, string? description, IReadOnlyList<Photo> photos,
        IReadOnlyDictionary<string, Pix4dPixel> existing, bool calibrated, LinearUnit xyUnit,
        Func<Photo, Pix4dPixel, CancellationToken, Task> store, Func<string, CancellationToken, Task> remove,
        Func<CancellationToken, Task<IReadOnlyList<Residual>>> measure)
    {
        this.photos = photos;
        marks = new(existing, StringComparer.Ordinal);
        this.xyUnit = xyUnit;
        this.store = store;
        this.remove = remove;
        this.measure = measure;
        Text = $"Ground control · {pointName}";
        Font = DesktopTheme.UiFont;
        StartPosition = FormStartPosition.CenterParent;
        Size = new(1220, 790);
        MinimumSize = new(920, 610);
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;

        var main = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new(9) };
        main.RowStyles.Add(new(SizeType.Absolute, 28));
        main.RowStyles.Add(new(SizeType.Absolute, 28));
        main.RowStyles.Add(new(SizeType.Percent, 100));
        main.RowStyles.Add(new(SizeType.Absolute, 29));
        string heading = string.IsNullOrWhiteSpace(description) ? pointName : $"{pointName} · {description}";
        main.Controls.Add(DesktopTheme.PaneHeading(heading), 0, 0);
        var mode = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true,
            Text = calibrated ? "Calibrated photos where the point projects inside the image, plus saved marks. Confirm the feature before saving." :
                "Up to 15 photos nearest the point by geotag, plus saved marks. Confirm the feature before saving." };
        main.Controls.Add(mode, 0, 1);
        var marking = new TabPage("Mark photos");
        marking.Controls.Add(BuildMarkingPage());
        residualTab.Controls.Add(BuildResidualPage());
        tabs.TabPages.AddRange([marking, residualTab]);
        tabs.SelectedIndexChanged += async (_, _) => await RefreshResidualsAsync();
        main.Controls.Add(tabs, 0, 2);
        main.Controls.Add(feedback, 0, 3);
        Controls.Add(main);
        Shown += async (_, _) =>
        {
            if (photos.Count == 0)
                feedback.Text = "No verified photos available to mark for this point.";
            else
                await ReadSelectedImageAsync();
        };
        FormClosing += (_, e) =>
        {
            if (writing)
                e.Cancel = true;
            else
                life.Cancel();
        };
        FormClosed += (_, _) => life.Dispose();
    }

    private Control BuildMarkingPage()
    {
        var split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1,
            Size = new(990, 430), SplitterDistance = 334, Panel1MinSize = 225, Panel2MinSize = 390 };
        catalogue.Columns.Add(DesktopTheme.Column("Original photo", 246));
        catalogue.Columns.Add(DesktopTheme.Column("Mark", 71));
        for (int index = 0; index < photos.Count; index++)
            catalogue.Rows.Add(photos[index].Name, marks.ContainsKey(photos[index].Name) ? "Saved" : "");
        catalogue.SelectionChanged += async (_, _) => await ReadSelectedImageAsync();
        split.Panel1.Controls.Add(catalogue);

        var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        right.RowStyles.Add(new(SizeType.Absolute, 31));
        right.RowStyles.Add(new(SizeType.Percent, 100));
        right.RowStyles.Add(new(SizeType.Absolute, 25));
        var tools = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        var fit = new Button { Text = "Fit image", AutoSize = true };
        fit.Click += (_, _) => canvas.Fit();
        save.Click += async (_, _) => await UpdateMarkAsync(erase: false);
        clear.Click += async (_, _) => await UpdateMarkAsync(erase: true);
        tools.Controls.AddRange([fit, save, clear]);
        right.Controls.Add(tools, 0, 0);
        canvas.PointPicked += (_, _) => UpdateActions();
        right.Controls.Add(canvas, 0, 1);
        right.Controls.Add(new Label
        {
            Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
            Text = "Wheel to zoom, drag to pan, click the measured feature and save the mark."
        }, 0, 2);
        split.Panel2.Controls.Add(right);
        return split;
    }

    private Control BuildResidualPage()
    {
        string unit = Unit(xyUnit);
        var view = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Padding = new(5) };
        view.ColumnStyles.Add(new(SizeType.Absolute, 260));
        view.ColumnStyles.Add(new(SizeType.Percent, 100));
        view.RowStyles.Add(new(SizeType.Absolute, 30));
        view.RowStyles.Add(new(SizeType.Percent, 100));
        view.Controls.Add(residualSummary, 0, 0);
        view.SetColumnSpan(residualSummary, 2);
        bins.Columns.Add(DesktopTheme.Column($"Horizontal residual ({unit})", 165));
        bins.Columns.Add(DesktopTheme.Column("Photos", 69, true));
        details.Columns.Add(DesktopTheme.Column("Original photo", 222));
        details.Columns.Add(DesktopTheme.Column($"Horizontal ({unit})", 103, true));
        details.Columns.Add(DesktopTheme.Column($"East ({unit})", 81, true));
        details.Columns.Add(DesktopTheme.Column($"North ({unit})", 81, true));
        details.Columns.Add(DesktopTheme.Column("Measurement status", 269));
        view.Controls.Add(bins, 0, 1);
        view.Controls.Add(details, 1, 1);
        return view;
    }

    private async Task ReadSelectedImageAsync()
    {
        if (!Visible || IsDisposed || catalogue.CurrentRow?.Index is not int index || index >= photos.Count)
            return;
        var photo = photos[index];
        int selection = ++loading;
        active = null;
        canvas.SetImage(null, null, null);
        UpdateActions();
        feedback.Text = $"Checking original photo · {photo.Name}";
        try
        {
            using var file = new FileStream(photo.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
            string digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, life.Token));
            if (!string.Equals(photo.Sha256, digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The original JPEG changed after review.");
            if (selection != loading || IsDisposed)
                return;
            file.Position = 0;
            var bitmap = await Task.Run(() =>
            {
                using var image = Image.FromStream(file);
                if (image.Width != photo.Width || image.Height != photo.Height)
                    throw new InvalidDataException("The original image dimensions differ from the imported evidence.");
                return new Bitmap(image);
            }, life.Token);
            if (selection != loading || IsDisposed)
            {
                bitmap.Dispose();
                return;
            }
            active = photo;
            canvas.SetImage(bitmap, photo.Predicted, marks.TryGetValue(photo.Name, out var mark) ? mark : null);
            feedback.Text = photo.Predicted is null ? photo.Name : $"{photo.Name} · predicted position marked by a ring";
            UpdateActions();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidDataException or OperationCanceledException or System.Runtime.InteropServices.ExternalException)
        {
            if (!IsDisposed && selection == loading)
                feedback.Text = error.Message;
        }
    }

    private async Task UpdateMarkAsync(bool erase)
    {
        if (writing || active is not { } photo || (!erase && canvas.Pending is null))
            return;
        writing = true;
        catalogue.Enabled = false;
        UpdateActions();
        try
        {
            if (erase)
            {
                await remove(photo.Name, life.Token);
                marks.Remove(photo.Name);
            }
            else if (canvas.Pending is { } pixel)
            {
                await store(photo, pixel, life.Token);
                marks[photo.Name] = pixel;
            }
            canvas.Commit(marks.TryGetValue(photo.Name, out var mark) ? mark : null);
            catalogue.CurrentRow!.Cells[1].Value = erase ? "" : "Saved";
            residualsDirty = true;
            feedback.Text = $"{(erase ? "Removed" : "Saved")} mark · {photo.Name}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            feedback.Text = error.Message;
        }
        finally
        {
            writing = false;
            catalogue.Enabled = true;
            UpdateActions();
        }
        await RefreshResidualsAsync();
    }

    private void UpdateActions()
    {
        canvas.CanPick = !writing && active is not null;
        save.Enabled = !writing && active is not null && canvas.Pending.HasValue;
        clear.Enabled = !writing && active is { } photo && marks.ContainsKey(photo.Name);
    }

    private async Task RefreshResidualsAsync()
    {
        if (tabs.SelectedTab != residualTab || measuring || !residualsDirty)
            return;
        measuring = true;
        residualsDirty = false;
        residualSummary.Text = "Measuring calibrated photo marks…";
        try
        {
            var rows = await measure(life.Token);
            if (IsDisposed)
                return;
            DisplayResiduals(rows);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or InvalidDataException or OperationCanceledException)
        {
            if (!IsDisposed)
                residualSummary.Text = error.Message;
        }
        finally { measuring = false; }
        if (!IsDisposed && residualsDirty)
            await RefreshResidualsAsync();
    }

    private void DisplayResiduals(IReadOnlyList<Residual> rows)
    {
        decimal width = xyUnit == LinearUnit.Meter
            ? CoordinateUnits.Convert(0.05m, LinearUnit.InternationalFoot, LinearUnit.Meter) : 0.05m;
        decimal metresPerUnit = CoordinateUnits.Convert(1m, xyUnit, LinearUnit.Meter);
        var counts = new SortedDictionary<decimal, int>();
        details.Rows.Clear();
        foreach (var row in rows)
        {
            if (row.HorizontalMetres is double horizontal && double.IsFinite(horizontal) && horizontal >= 0)
            {
                decimal bucket = decimal.Floor((decimal)horizontal / metresPerUnit / width + 0.0000000001m);
                counts[bucket] = counts.GetValueOrDefault(bucket) + 1;
            }
            details.Rows.Add(row.Image, InUnits(row.HorizontalMetres), InUnits(row.EastMetres), InUnits(row.NorthMetres),
                row.Issue ?? "Measured at GCP elevation");
        }
        bins.Rows.Clear();
        string pattern = xyUnit == LinearUnit.Meter ? "0.00000" : "0.00";
        foreach (var (bucket, count) in counts)
            bins.Rows.Add($"{Format(bucket * width)} to <{Format((bucket + 1) * width)}", count);
        int scored = counts.Values.Sum();
        if (rows.Count > scored)
            bins.Rows.Add("Pending or unscored", rows.Count - scored);
        string widthLabel = $"{Format(width)} {Unit(xyUnit)}";
        residualSummary.Text = $"{scored:N0} of {rows.Count:N0} marks measured · {widthLabel} bins · horizontal at surveyed GCP elevation";

        string Format(decimal value) => value.ToString(pattern, CultureInfo.CurrentCulture);
        string InUnits(double? value) => value is double metres && double.IsFinite(metres)
            ? ((decimal)metres / metresPerUnit).ToString("0.000", CultureInfo.CurrentCulture) : "";
    }

    private static string Unit(LinearUnit unit) => unit switch
    {
        LinearUnit.UsSurveyFoot => "ftUS", LinearUnit.InternationalFoot => "ft", _ => "m"
    };

    internal (string Range, int Photos)[] ReadResidualDisplayForSmoke(IReadOnlyList<Residual> rows)
    {
        DisplayResiduals(rows);
        if (bins.DefaultCellStyle.ForeColor != Color.Black || bins.ColumnHeadersDefaultCellStyle.ForeColor != Color.Black)
            throw new InvalidOperationException("The ground-control residual table should have black text.");
        return bins.Rows.Cast<DataGridViewRow>().Select(row =>
            row.Cells[0].Value is string range && row.Cells[1].Value is int count
                ? (range, count) : throw new InvalidOperationException("A residual bin has no range or count.")).ToArray();
    }

    private static DataGridView Grid() => new()
    {
        Dock = DockStyle.Fill, RowHeadersVisible = false, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AllowUserToResizeRows = false, MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, BackgroundColor = Color.White,
        DefaultCellStyle = new DataGridViewCellStyle { ForeColor = Color.Black, BackColor = Color.White,
            SelectionForeColor = Color.Black, SelectionBackColor = Color.AliceBlue },
        ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { ForeColor = Color.Black, BackColor = Color.Gainsboro },
        EnableHeadersVisualStyles = false
    };

    private sealed class ImageCanvas : Control
    {
        private Bitmap? bitmap;
        private Pix4dPixel? predicted;
        private Pix4dPixel? saved;
        private double zoom = 1;
        private PointF pan;
        private Point mouseDown;
        private PointF panDown;
        private bool dragging;
        public Pix4dPixel? Pending { get; private set; }
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool CanPick { get; set; }
        public event EventHandler? PointPicked;

        public ImageCanvas()
        {
            SetStyle(ControlStyles.Selectable, true);
            TabStop = true;
            DoubleBuffered = true;
            ResizeRedraw = true;
        }

        public void SetImage(Bitmap? value, Pix4dPixel? prediction, Pix4dPixel? mark)
        {
            bitmap?.Dispose();
            bitmap = value;
            predicted = prediction;
            Commit(mark);
            Fit();
        }

        public void Fit() { zoom = 1; pan = PointF.Empty; Invalidate(); }
        public void Commit(Pix4dPixel? value) { saved = value; Pending = null; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Color.FromArgb(232, 232, 232));
            if (bitmap is null)
                return;
            var rect = ImageBounds();
            e.Graphics.InterpolationMode = zoom > 3 ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBilinear;
            e.Graphics.DrawImage(bitmap, rect);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            DrawMark(predicted, true);
            DrawMark(Pending ?? saved, false);

            void DrawMark(Pix4dPixel? value, bool ring)
            {
                if (value is not { } pixel)
                    return;
                float x = rect.X + (float)pixel.X * rect.Width / bitmap.Width;
                float y = rect.Y + (float)pixel.Y * rect.Height / bitmap.Height;
                using var outline = new Pen(Color.White, 3.5f);
                using var main = new Pen(Color.Black, 1.5f);
                if (ring)
                {
                    e.Graphics.DrawEllipse(outline, x - 8, y - 8, 16, 16);
                    e.Graphics.DrawEllipse(main, x - 8, y - 8, 16, 16);
                    return;
                }
                e.Graphics.DrawLine(outline, x - 10, y, x + 10, y);
                e.Graphics.DrawLine(outline, x, y - 10, x, y + 10);
                e.Graphics.DrawLine(main, x - 10, y, x + 10, y);
                e.Graphics.DrawLine(main, x, y - 10, x, y + 10);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (bitmap is null || e.Button != MouseButtons.Left)
                return;
            Focus();
            Capture = true;
            mouseDown = e.Location;
            panDown = pan;
            dragging = false;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!Capture)
                return;
            int x = e.X - mouseDown.X, y = e.Y - mouseDown.Y;
            if (dragging || Math.Abs(x) + Math.Abs(y) > 5)
            {
                dragging = true;
                pan = new(panDown.X + x, panDown.Y + y);
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!Capture || e.Button != MouseButtons.Left)
                return;
            Capture = false;
            if (dragging || bitmap is null || !CanPick)
                return;
            var rectangle = ImageBounds();
            if (!rectangle.Contains(e.Location))
                return;
            Pending = new((e.X - rectangle.X) * bitmap.Width / rectangle.Width,
                (e.Y - rectangle.Y) * bitmap.Height / rectangle.Height);
            Invalidate();
            PointPicked?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (bitmap is null)
                return;
            var before = ImageBounds();
            zoom = Math.Clamp(zoom * Math.Pow(1.25, e.Delta / 120d), 0.8, 24);
            var after = ImageBounds();
            pan.X += e.X - (after.X + (e.X - before.X) / before.Width * after.Width);
            pan.Y += e.Y - (after.Y + (e.Y - before.Y) / before.Height * after.Height);
            Invalidate();
        }

        private RectangleF ImageBounds()
        {
            if (bitmap is null || Width == 0 || Height == 0)
                return RectangleF.Empty;
            double scale = Math.Min(Width / (double)bitmap.Width, Height / (double)bitmap.Height) * zoom;
            float w = (float)(bitmap.Width * scale), h = (float)(bitmap.Height * scale);
            return new((Width - w) / 2 + pan.X, (Height - h) / 2 + pan.Y, w, h);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                bitmap?.Dispose();
            base.Dispose(disposing);
        }
    }
}
