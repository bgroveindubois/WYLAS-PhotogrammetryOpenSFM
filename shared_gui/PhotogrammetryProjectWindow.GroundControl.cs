using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private PhotogrammetryGroundControl? groundControl;
    private string? groundControlIssue;

    private bool CanImportGroundControl => operation is null && current?.OutputReference?.HorizontalEpsg is not null;

    private async Task RestoreGroundControlAsync(PhotogrammetryProject project, CancellationToken token)
    {
        groundControl = null;
        groundControlIssue = null;
        if (project.OutputReference?.HorizontalEpsg is not null)
        {
            try { groundControl = await PhotogrammetryGroundControl.OpenAsync(project, token); }
            catch (Exception error) when (IsReviewError(error)) { groundControlIssue = error.Message; }
        }
        RefreshImportedMapLayers();
        UpdateGroundControlWorkflow();
    }

    private void ImportGroundControl()
    {
        if (!CanImportGroundControl || current is not { } project)
            return;
        using var picker = new OpenFileDialog
        {
            Title = "Import PNEZD ground control in the saved project reference",
            Filter = "PNEZD point files|*.csv;*.pnezd;*.txt|All files|*.*", CheckFileExists = true
        };
        if (picker.ShowDialog(TopLevelControl ?? this) != DialogResult.OK)
            return;
        string path = picker.FileName;
        _ = RunAsync("Importing surveyed ground control…", token => ImportGroundControlFileAsync(project, path, token));
    }

    private async Task ImportGroundControlFileAsync(PhotogrammetryProject project, string path, CancellationToken token)
    {
        var saved = await PhotogrammetryGroundControl.OpenAsync(project, token);
        groundControl = await saved.ImportPnezdAsync(path, token);
        groundControlIssue = null;
        imageryViews.SelectedTab = flightMapView;
        RefreshImportedMapLayers();
        FitVisibleMap();
        UpdateGroundControlWorkflow();
        var source = groundControl.Sources[^1];
        status.Text = $"Imported {source.Points.Count:N0} points · {Path.GetFileName(source.SourcePath)}. See GCP marks in the workflow.";
    }

    private Task SetGroundPointQcFlagAsync(PhotogrammetryGroundPoint point, bool flagged)
    {
        if (IsWorkspaceBusy || current is not { } project)
            return Task.CompletedTask;
        return RunAsync("Saving GCP quality-control status…", async token =>
        {
            var saved = await PhotogrammetryGroundControl.OpenAsync(project, token);
            groundControl = await saved.SetQcFlagAsync(point.Id, flagged, token);
            ApplyFlightMapLayers();
            UpdateGroundControlWorkflow();
            status.Text = flagged ? $"{point.Name} · QC check held out of future GCP fits" : $"{point.Name} · QC flag cleared";
        });
    }

    private Task TagGroundPointAsync(PhotogrammetryGroundPointId id)
    {
        if (operation is not null || current is not { RtkIntake: not null } project)
            return Task.CompletedTask;
        return RunAsync("Finding photos for the surveyed point…", async token =>
        {
            var saved = await PhotogrammetryGroundControl.OpenAsync(project, token);
            var point = saved.Points.SingleOrDefault(item => item.Id == id)
                ?? throw new InvalidDataException("This point is unavailable in the current ground-control roster.");
            var location = new PhotogrammetryGcpPoint(point.Name, point.Easting, point.Northing, point.Height);
            var suggested = await PhotogrammetryGcpPhotoCandidates.FindAsync(project, location, token);
            var photos = suggested.Candidates.Select(item => new PhotogrammetryGroundMarkDialog.Photo(item.ImageName,
                item.SourcePath, item.SourceSha256, item.Width, item.Height, item.Pixel)).ToList();
            var photoNames = photos.Select(photo => photo.Name).ToHashSet(StringComparer.Ordinal);
            var pointMarks = saved.Marks.Where(mark => mark.PointId == id).ToArray();
            var verified = rtkAudits.Values.Where(row => row is { Issue: null, VerifiedPath: not null } && row.Photo.Included)
                .ToDictionary(row => row.Photo.ImageName, StringComparer.Ordinal);
            foreach (var mark in pointMarks)
            {
                if (!photoNames.Contains(mark.ImageName) && verified.TryGetValue(mark.ImageName, out var row) &&
                    row.Photo.Sha256 == mark.ImageSha256)
                    photos.Add(new(mark.ImageName, row.VerifiedPath!, mark.ImageSha256, mark.Width, mark.Height, null));
            }
            var sourceHashes = photos.ToDictionary(photo => photo.Name, photo => photo.Sha256, StringComparer.Ordinal);
            var existing = pointMarks.Where(mark => sourceHashes.TryGetValue(mark.ImageName, out string? sha) &&
                sha.Equals(mark.ImageSha256, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(mark => mark.ImageName, mark => mark.Pixel, StringComparer.Ordinal);
            using var dialog = new PhotogrammetryGroundMarkDialog(point.Name, point.Description, photos, existing,
                suggested.Mode == PhotogrammetryGcpCandidateMode.CalibratedProjection, suggested.HorizontalUnit,
                async (photo, pixel, ct) =>
                {
                    saved = await saved.SetMarkAsync(id, photo.Name, photo.Sha256, pixel, ct);
                    groundControl = saved;
                    ApplyFlightMapLayers();
                },
                async (image, ct) =>
                {
                    saved = await saved.RemoveMarkAsync(id, image, ct);
                    groundControl = saved;
                    ApplyFlightMapLayers();
                },
                async ct =>
                {
                    var marks = saved.Marks.Where(mark => mark.PointId == id)
                        .Select(mark => new PhotogrammetryGcpPixelMark(mark.ImageName, mark.ImageSha256, mark.Pixel)).ToArray();
                    if (marks.Length == 0)
                        return [];
                    var measured = await PhotogrammetryGcpPhotoCandidates.MeasureMarksAsync(project, location, marks, ct);
                    return measured.Marks.Select(row => new PhotogrammetryGroundMarkDialog.Residual(row.Mark.ImageName,
                        row.EastResidualMetres, row.NorthResidualMetres, row.HorizontalResidualMetres, row.Issue)).ToArray();
                });
            dialog.ShowDialog(TopLevelControl ?? this);
            groundControl = saved;
            RefreshImportedMapLayers();
            UpdateGroundControlWorkflow();
            status.Text = $"{point.Name} · {saved.Marks.Count(mark => mark.PointId == id):N0} saved photo marks" +
                (CanFitGroundControlSite ? " · Right-click GCP marks to preview a site shift." : "");
        });
    }
}
