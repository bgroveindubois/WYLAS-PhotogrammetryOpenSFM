using System.Diagnostics;
using System.Text.Json;
using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private readonly TableLayoutPanel step1ProgressRow = new()
    {
        Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, RowCount = 1, ColumnCount = 4,
        Margin = new(0, 3, 0, 3), Visible = false, AccessibleName = "Step 1 progress"
    };
    private readonly Label step1ProgressStage = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true,
        AccessibleName = "Current Step 1 stage", ForeColor = DesktopTheme.TextColor
    };
    private readonly ProgressBar step1ProgressBar = new()
    {
        Dock = DockStyle.Fill, MinimumSize = new(100, 16), Height = 16, AccessibleName = "Completed Step 1 stages",
        Margin = new(5, 3, 5, 3), MarqueeAnimationSpeed = 35
    };
    private readonly Label step1ProgressCount = new()
    {
        AutoSize = true, Anchor = AnchorStyles.Left, Margin = new(5, 3, 2, 3), ForeColor = DesktopTheme.SecondaryText,
        AccessibleName = "Step 1 stage count"
    };
    private readonly Label step1ElapsedLabel = new()
    {
        AutoSize = true, Anchor = AnchorStyles.Left, Margin = new(11, 3, 2, 3), ForeColor = DesktopTheme.SecondaryText,
        AccessibleName = "Step 1 elapsed time"
    };
    private readonly Stopwatch step1Elapsed = new();
    private readonly System.Windows.Forms.Timer step1Clock = new() { Interval = 1000 };
    private readonly List<OpenSfmStep1Progress> step1SmokeTrace = [];
    private OpenSfmStep1Progress? latestStep1Progress;
    private int step1ProgressGeneration;

    private Control BuildStep1ProgressRow()
    {
        step1ProgressRow.ColumnStyles.Add(new(SizeType.Percent, 57));
        step1ProgressRow.ColumnStyles.Add(new(SizeType.Percent, 43));
        step1ProgressRow.ColumnStyles.Add(new(SizeType.AutoSize));
        step1ProgressRow.ColumnStyles.Add(new(SizeType.AutoSize));
        step1ProgressRow.Controls.Add(step1ProgressStage, 0, 0);
        step1ProgressRow.Controls.Add(step1ProgressBar, 1, 0);
        step1ProgressRow.Controls.Add(step1ProgressCount, 2, 0);
        step1ProgressRow.Controls.Add(step1ElapsedLabel, 3, 0);
        step1Clock.Tick += (_, _) => UpdateStep1Elapsed();
        step1ProgressRow.Disposed += (_, _) =>
        {
            step1Elapsed.Stop();
            step1Clock.Dispose();
        };
        tooltips.SetToolTip(step1ProgressBar, "Shows completed stages. Individual stages can take different amounts of time.");
        return step1ProgressRow;
    }

    private IProgress<OpenSfmStep1Progress> BeginStep1Progress(bool exactCameraPositionTrial = false)
    {
        int generation = ++step1ProgressGeneration;
        var currentOperation = operation;
        latestStep1Progress = null;
        step1SmokeTrace.Clear();
        ResetSurfaceMap();
        StartStep1WorkflowProgress(exactCameraPositionTrial);
        step1ProgressStage.Text = "Step 1 · Preparing…";
        step1ProgressCount.Text = "";
        step1ProgressBar.Style = ProgressBarStyle.Marquee;
        step1ProgressRow.Visible = true;
        step1Elapsed.Restart();
        UpdateStep1Elapsed();
        step1Clock.Start();

        return new Progress<OpenSfmStep1Progress>(update =>
        {
            if (IsDisposed || generation != step1ProgressGeneration || currentOperation != operation ||
                update.TotalStages < 1 || update.CompletedStages < 0 || update.CompletedStages > update.TotalStages ||
                latestStep1Progress is { } last && (update.TotalStages != last.TotalStages || update.CompletedStages < last.CompletedStages))
                return;

            latestStep1Progress = update;
            if (smokeMode)
                step1SmokeTrace.Add(update);
            step1ProgressStage.Text = update.CompletedStages == update.TotalStages ? update.Stage : $"Step 1 · {update.Stage}";
            step1ProgressCount.Text = $"{update.CompletedStages} of {update.TotalStages} stages complete";
            step1ProgressBar.Style = ProgressBarStyle.Continuous;
            step1ProgressBar.Maximum = update.TotalStages;
            step1ProgressBar.Value = update.CompletedStages;
            tooltips.SetToolTip(step1ProgressStage, update.Stage);
            PaintStep1Workflow(update.CompletedStages, update.CompletedStages < update.TotalStages);
            if (update.CompletedStages == update.TotalStages)
                StopStep1Clock();
        });
    }

    private void EndStep1Progress()
    {
        step1ProgressGeneration++;
        StopStep1Clock();
        step1ProgressRow.Visible = false;
    }

    private void FinishStep1Progress()
    {
        if (!Step1ProgressReachedReview)
        {
            if (latestStep1Progress is { } state)
                PaintStep1Workflow(state.CompletedStages, false);
            EndStep1Progress();
        }
        else
            step1ProgressGeneration++;
    }

    private void UpdateStep1Elapsed()
    {
        TimeSpan elapsed = step1Elapsed.Elapsed;
        step1ElapsedLabel.Text = $"Elapsed {(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    private void StopStep1Clock()
    {
        if (!step1Elapsed.IsRunning)
            return;
        step1Elapsed.Stop();
        step1Clock.Stop();
        UpdateStep1Elapsed();
    }

    private bool Step1ProgressReachedReview => latestStep1Progress is { } last &&
        last.CompletedStages == last.TotalStages && last.Stage == "Step 1 review saved" &&
        (!smokeMode || step1SmokeTrace.Select(item => item.CompletedStages).Distinct()
            .SequenceEqual(Enumerable.Range(0, last.TotalStages + 1)));

    private void WriteStep1ProgressSmokeTrace(string outputDirectory)
    {
        if (!smokeMode)
            return;
        string directory = Directory.CreateDirectory(Path.GetFullPath(outputDirectory)).FullName;
        File.WriteAllText(Path.Combine(directory, "step1-progress-smoke.json"), JsonSerializer.Serialize(new
        {
            ReviewSaved = Step1ProgressReachedReview,
            CurrentStage = step1ProgressStage.Text,
            DisplayedCount = step1ProgressCount.Text,
            Elapsed = step1ElapsedLabel.Text,
            ProgressValue = step1ProgressBar.Value,
            ProgressMaximum = step1ProgressBar.Maximum,
            Stages = step1SmokeTrace,
            WorkEvents = step1WorkSmokeTrace,
            MapTransitions = step1MapSmokeTrace,
            MapPhotos = FlightMapPhotoCount
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
