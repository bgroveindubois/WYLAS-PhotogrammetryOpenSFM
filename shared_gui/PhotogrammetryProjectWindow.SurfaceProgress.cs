using System.Diagnostics;
using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private readonly TableLayoutPanel surfaceProgressRow = new()
    {
        Dock = DockStyle.Fill, RowCount = 1, ColumnCount = 4, AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new(0, 3, 0, 3), Visible = false,
        AccessibleName = "Surface processing progress"
    };
    private readonly Label surfaceProgressStage = new()
    {
        TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill, AutoEllipsis = true,
        ForeColor = DesktopTheme.TextColor, AccessibleName = "Current surface processing operation"
    };
    private readonly ProgressBar surfaceProgressBar = new()
    {
        Dock = DockStyle.Fill, MinimumSize = new(100, 16), Height = 16, Margin = new(5, 3, 5, 3),
        AccessibleName = "Completed surface processing operations", MarqueeAnimationSpeed = 35
    };
    private readonly Label surfaceProgressCount = new()
    {
        AutoSize = true, Anchor = AnchorStyles.Left, Margin = new(5, 3, 2, 3),
        ForeColor = DesktopTheme.SecondaryText, AccessibleName = "Surface processing work counters"
    };
    private readonly Label surfaceElapsedLabel = new()
    {
        AutoSize = true, Anchor = AnchorStyles.Left, Margin = new(11, 3, 2, 3),
        ForeColor = DesktopTheme.SecondaryText, AccessibleName = "Surface processing elapsed time"
    };
    private readonly Stopwatch surfaceElapsed = new();
    private readonly System.Windows.Forms.Timer surfaceClock = new() { Interval = 1000 };
    private readonly HashSet<string> rejectedSurfaceViews = new(StringComparer.Ordinal);
    private readonly List<SurfaceSmokeUpdate> surfaceSmokeTrace = [];
    private PhotogrammetrySurfaceProgress? latestSurfaceProgress;
    private string? latestSurfaceProgressProjectPath;
    private int surfaceProgressGeneration;

    private Control BuildProcessingProgress()
    {
        var rows = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, AutoSize = true, Margin = Padding.Empty
        };
        rows.RowStyles.Add(new(SizeType.AutoSize));
        rows.RowStyles.Add(new(SizeType.AutoSize));
        rows.Controls.Add(BuildStep1ProgressRow(), 0, 0);
        rows.Controls.Add(surfaceProgressRow, 0, 1);
        surfaceProgressRow.ColumnStyles.Add(new(SizeType.Percent, 57));
        surfaceProgressRow.ColumnStyles.Add(new(SizeType.Percent, 43));
        surfaceProgressRow.ColumnStyles.Add(new(SizeType.AutoSize));
        surfaceProgressRow.ColumnStyles.Add(new(SizeType.AutoSize));
        surfaceProgressRow.Controls.Add(surfaceProgressStage, 0, 0);
        surfaceProgressRow.Controls.Add(surfaceProgressBar, 1, 0);
        surfaceProgressRow.Controls.Add(surfaceProgressCount, 2, 0);
        surfaceProgressRow.Controls.Add(surfaceElapsedLabel, 3, 0);
        surfaceClock.Tick += (_, _) => UpdateSurfaceElapsed();
        surfaceProgressRow.Disposed += (_, _) => surfaceClock.Dispose();
        tooltips.SetToolTip(surfaceProgressBar, "Counts completed operations. Operations can take different amounts of time.");
        return rows;
    }

    private async Task<OpenSfmSurfaceRun> RunObservedSurfaceAsync(int stage,
        Func<IProgress<PhotogrammetrySurfaceProgress>, Task<OpenSfmSurfaceRun>> run, CancellationToken token)
    {
        runningSurfaceStage = stage;
        var progress = BeginSurfaceProgress(stage);
        UpdateProductCommands(idle: false);
        bool saved = false;
        try
        {
            var result = await run(progress);
            saved = result.Receipt is { State: OpenSfmSurfaceState.Review, ReportSha256: not null };
            return result;
        }
        finally
        {
            FinishSurfaceProgress(stage, saved, token.IsCancellationRequested);
            runningSurfaceStage = null;
        }
    }

    private IProgress<PhotogrammetrySurfaceProgress> BeginSurfaceProgress(int stage)
    {
        EndStep1Progress();
        int generation = ++surfaceProgressGeneration;
        var activeOperation = operation;
        latestSurfaceProgress = null;
        latestSurfaceProgressProjectPath = current?.Path;
        if (stage == 2)
            ResetSurfaceMap();
        else
            flightMap.ClearFlightOrthomosaicTiles();
        UpdateSurfaceLayerNames();
        surfaceProgressStage.Text = $"Step {stage} · Preparing…";
        surfaceProgressCount.Text = "";
        surfaceProgressBar.Style = ProgressBarStyle.Marquee;
        surfaceProgressRow.Visible = true;
        surfaceElapsed.Restart();
        PaintSurfaceWorkflow(stage, 0);
        (stage == 2 ? denseNode : productsNode).Expand();
        UpdateSurfaceElapsed();
        surfaceClock.Start();
        if (flightPhotoMarkers.Count > 0)
            imageryViews.SelectedTab = flightMapView;

        return new Progress<PhotogrammetrySurfaceProgress>(update =>
        {
            if (IsDisposed || generation != surfaceProgressGeneration || activeOperation != operation ||
                update.Stage != runningSurfaceStage || update.TotalOperations < 1 || update.CompletedOperations < 0 ||
                update.CompletedOperations > update.TotalOperations ||
                latestSurfaceProgress is { } prior && (update.TotalOperations != prior.TotalOperations ||
                    update.CompletedOperations < prior.CompletedOperations))
                return;
            ApplySurfaceProgress(update);
        });
    }

    private void ApplySurfaceProgress(PhotogrammetrySurfaceProgress update)
    {
        latestSurfaceProgress = update;
        int totalOperations = update.TotalOperations;
        surfaceProgressBar.Style = ProgressBarStyle.Continuous;
        surfaceProgressBar.Maximum = totalOperations;
        surfaceProgressBar.Value = update.CompletedOperations;
        surfaceProgressStage.Text = $"Step {update.Stage} · {update.Operation}";
        surfaceProgressCount.Text = $"{update.CompletedOperations} of {totalOperations} operations";
        if (update.CompletedItems is int done && update.TotalItems is int total && total > 0 && done >= 0 && done <= total)
            surfaceProgressCount.Text += $" · {done:N0}/{total:N0} {update.ItemUnit}";
        else if (update.CompletedItems is int count && count > 0 && !string.IsNullOrWhiteSpace(update.ItemUnit))
            surfaceProgressCount.Text += $" · {count:N0} {update.ItemUnit}";
        tooltips.SetToolTip(surfaceProgressStage, surfaceProgressStage.Text);
        var node = update.Stage == 2 ? denseNode : productsNode;
        PaintSurfaceWorkflow(update.Stage, update.CompletedOperations, update);
        node.Text = $"Step {update.Stage} · {update.CompletedOperations}/{totalOperations} complete";
        node.Tag = $"{update.Operation}{Environment.NewLine}{surfaceProgressCount.Text}";
        node.ToolTipText = (string)node.Tag;
        if (node.IsSelected)
            stageDetail.Text = (string)node.Tag;

        foreach (var view in update.DepthViews ?? [])
        {
            if (view.State == PhotogrammetrySurfaceViewState.NoUsefulDepth)
            {
                rejectedSurfaceViews.Add(view.ImageName);
                flightMap.RemoveFlightDepthView(view.ImageName);
            }
            else if (!rejectedSurfaceViews.Contains(view.ImageName) && flightPhotoNames.TryGetValue(view.ImageName, out var photo))
                flightMap.RecordFlightDepthView(view.ImageName, photo.Location);
        }
        if (update.OrthoTile is { } tile)
            flightMap.AddFlightOrthomosaicTile(tile);
        if (update.DenseSamples is { Count: > 0 } samples)
            flightMap.RecordFlightDenseSamples(samples);
        UpdateSurfaceLayerNames();
        if (smokeMode)
            surfaceSmokeTrace.Add(new(update.Stage, update.Operation, update.CompletedOperations, totalOperations,
                update.CompletedItems, update.TotalItems, flightMap.FlightCompletedDepthViewCount,
                flightMap.FlightOrthomosaicTileCount, update.OrthoTile?.Composited == true));
    }

    private void FinishSurfaceProgress(int stage, bool saved, bool cancelled)
    {
        ++surfaceProgressGeneration;
        surfaceElapsed.Stop();
        surfaceClock.Stop();
        UpdateSurfaceElapsed();
        if (saved)
        {
            surfaceProgressBar.Style = ProgressBarStyle.Continuous;
            surfaceProgressBar.Value = surfaceProgressBar.Maximum;
            surfaceProgressStage.Text = $"Step {stage} review saved";
            surfaceProgressCount.Text = $"{surfaceProgressBar.Maximum} operations complete";
        }
        else
        {
            PaintSurfaceWorkflow(stage, latestSurfaceProgress?.CompletedOperations ?? 0);
            surfaceProgressBar.Style = ProgressBarStyle.Continuous;
            surfaceProgressStage.Text = cancelled ? $"Step {stage} · Cancelled" : $"Step {stage} · Stopped";
        }
        tooltips.SetToolTip(surfaceProgressStage, surfaceProgressStage.Text);
    }

    private void UpdateSurfaceElapsed()
    {
        TimeSpan elapsed = surfaceElapsed.Elapsed;
        surfaceElapsedLabel.Text = $"Elapsed {(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    private void ResetSurfaceMap()
    {
        flightMap.ClearFlightDepthViews();
        flightMap.ClearFlightOrthomosaicTiles();
        flightMap.ClearFlightDenseSamples();
        rejectedSurfaceViews.Clear();
        UpdateSurfaceLayerNames();
    }

    private sealed record SurfaceSmokeUpdate(int Stage, string Operation, int Completed, int Total,
        int? Items, int? ItemTotal, int MappedViews, int MappedTiles, bool Composited);
}
