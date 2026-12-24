using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private RtkPhotoNormalization? rtkNormalization;
    private RtkPhotoProjectCoordinates? gridCameraPositions;
    private ProjectCrs? activeProjectGrid;
    private bool importDefaultsToWgs84;

    internal bool CanConfirmProjectSave => current is not null && !IsWorkspaceBusy;
    internal event EventHandler? ProjectSaveAvailabilityChanged;

    internal Task ConfirmProjectSaveAsync()
    {
        if (!CanConfirmProjectSave || current is not { } project)
            return Task.CompletedTask;
        return RunAsync("Checking the saved project…", async token =>
        {
            try
            {
                await project.VerifySavedRevisionAsync(token);
                for (int stage = 1; stage <= 3; stage++)
                    _ = StagePlanModifiedUtc(project, stage);
            }
            catch (Exception error) when (IsReviewError(error))
            {
                projectReferenceStatus.Text = "Saved settings need attention · " + error.Message;
                tooltips.SetToolTip(projectReferenceStatus, projectReferenceStatus.Text);
                throw;
            }
            await ShowProjectReferenceAsync(project, token);
            status.Text = $"Project settings saved and verified · {Path.GetFileName(project.Path)}";
        });
    }

    internal void OpenRtkInputFolder(string? projectFolder, string photoFolder)
    {
        if (current?.CanConfigureRtkReference == true)
            StartImportRtkPhotos(photoFolder);
        else
            StartRtkProject(projectFolder, photoFolder);
    }

    internal void StartRtkProject(string? projectFolder = null, string? photoFolder = null)
    {
        if (IsWorkspaceBusy || !TrySelectRtkProjectReference(null, out var reference))
            return;

        try
        {
            string? folder = DefaultProjectFolder(projectFolder);
            using var save = new SaveFileDialog
            {
                Filter = ProjectFilter, DefaultExt = "pwylas", AddExtension = true,
                OverwritePrompt = false, Title = "Save the RTK photogrammetry project",
                InitialDirectory = folder ?? string.Empty
            };
            if (save.ShowDialog(TopLevelControl ?? this) != DialogResult.OK)
                return;
            if (!Path.GetExtension(save.FileName).Equals(PhotogrammetryProjectLayout.ProjectExtension, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Use the .PWYLAS file extension when saving the RTK project.");
            string destination = Path.GetDirectoryName(save.FileName)!;
            var layout = PhotogrammetryProjectLayout.Resolve(destination, Path.GetFileNameWithoutExtension(save.FileName), destination);
            _ = SaveRtkProjectAsync(layout, reference!, photoFolder);
        }
        catch (Exception error) when (IsReviewError(error))
        {
            MessageBox.Show(TopLevelControl ?? this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static string? DefaultProjectFolder(string? selectedFolder)
    {
        if (!Directory.Exists(selectedFolder))
            return null;
        string? root = PhotogrammetryProjectLayout.FindWylasProjectRoot(selectedFolder);
        return root is null ? selectedFolder : Path.Combine(root, "001_Survey", "002_Photogrammetry");
    }

    private async Task SaveRtkProjectAsync(PhotogrammetryProjectLayout layout, PhotogrammetryOutputReference reference,
        string? photoFolder)
    {
        PhotogrammetryProject? saved = null;
        await RunAsync("Saving RTK project reference…", async token =>
        {
            saved = await PhotogrammetryProject.CreateConfiguredRtkAsync(layout, reference, token);
            SaveNewSurfaceExportPlans(saved);
            await ReviewAsync(saved, token);
        });
        if (!IsDisposed && saved is not null && ReferenceEquals(current, saved) && photoFolder is not null)
            StartImportRtkPhotos(photoFolder);
    }

    private void SaveNewSurfaceExportPlans(PhotogrammetryProject project)
    {
        SaveStagePlan(project, 2, DensePlan(project) with { MergeCloudTiles = false });
        SaveStagePlan(project, 3, OpenSfmProductSettings.ProjectDefault with { MergeRasterTiles = false });
    }

    private void EditRtkProjectReference()
    {
        if (!setProjectReference.Enabled || IsWorkspaceBusy || current is not { CanConfigureRtkReference: true } project ||
            !TrySelectRtkProjectReference(project.OutputReference, out var reference))
            return;
        _ = RunAsync("Saving project coordinate settings…", async token =>
        {
            var updated = await project.UpdateConfiguredRtkReferenceAsync(reference!, token);
            await ReviewAsync(updated, token);
        });
    }

    private void StartImportRtkPhotos(string? photoFolder = null)
    {
        if (IsWorkspaceBusy || current is not { CanConfigureRtkReference: true } project)
            return;
        using var wizard = new RtkPhotoIntakeDialog(project, importDefaultsToWgs84, resolvedProjectGrid: activeProjectGrid);
        wizard.SeedWorkspace(null, photoFolder);
        if (wizard.ShowDialog(this) != DialogResult.OK || wizard.Intake is not { } intake)
            return;
        bool confirmExclusions = wizard.ConfirmExclusions;
        _ = RunAsync("Importing the reviewed RTK photos into the project…", async token =>
        {
            var updated = await project.AttachRtkIntakeAsync(intake, confirmExclusions, token);
            await ReviewAsync(updated, token);
        });
    }

    private bool TrySelectRtkProjectReference(PhotogrammetryOutputReference? existing, out PhotogrammetryOutputReference? reference)
    {
        using var selector = new PhotogrammetryReferenceSelector(ProjectReferenceOptions(existing));
        reference = null;
        if (selector.ShowDialog(this) != DialogResult.OK || selector.Selection is not { Epsg: int epsg } selected)
            return false;
        reference = new(epsg, selected.HeightUnit, selected.Geoid, selected.HeightUnitOverride);
        return true;
    }

    private static PhotogrammetryReferenceOptions ProjectReferenceOptions(PhotogrammetryOutputReference? existing) => new(
        "Project coordinate system",
        "Choose the grid for project coordinates and exports. Project heights follow the grid units by default. Choose the height reference on the Geoid tab.",
        [], [ProjectGeoid.NoneEllipsoidal, ProjectGeoid.Geoid18Navd88], existing?.HorizontalEpsg,
        existing?.Geoid ?? ProjectGeoid.Geoid18Navd88, existing?.HeightUnit ?? LinearUnit.Meter,
        LoadCoordinateSystems: async token => (await ProjectCoordinateTools.CatalogAsync(token))
            .Where(choice => choice.Name.StartsWith("NAD83(2011) /", StringComparison.OrdinalIgnoreCase) ||
                             choice.Name.StartsWith("WGS 84 /", StringComparison.OrdinalIgnoreCase))
            .Select(choice => PhotogrammetryCrsOption.FromProjectedCatalog(choice.Epsg, choice.Name)).ToArray(),
        DefineProjectedCrs: async (epsg, token) => (await ProjectCoordinateTools.DefinePhotogrammetryProjectGridAsync(epsg, token)).Grid,
        ApplyText: "Use project reference",
        SelectionIssue: selection => selection.Geoid == ProjectGeoid.Geoid18Navd88 &&
                                     !selection.CrsName.StartsWith("NAD83(2011) /", StringComparison.OrdinalIgnoreCase)
            ? "Choose a NAD83(2011) project grid to use NAVD88 / GEOID18 CONUS." : null,
        MatchHeightToGrid: true, InitialHeightUnitOverride: existing?.HeightUnitOverride == true);

    private async Task ShowProjectReferenceAsync(PhotogrammetryProject project, CancellationToken token)
    {
        activeProjectGrid = null;
        importDefaultsToWgs84 = false;
        string reference = project.OutputReference is null && !project.IsRtkProject
            ? "Calibration review" : SurfaceOutputDescription(project.OutputReference);
        if (project.OutputReference?.HorizontalEpsg is int epsg)
        {
            try
            {
                var (grid, geographicCrs) = await ProjectCoordinateTools.DefinePhotogrammetryProjectGridAsync(epsg, token);
                activeProjectGrid = grid;
                importDefaultsToWgs84 = geographicCrs == "EPSG:4979";
            }
            catch (Exception error) when (IsReviewError(error))
            {
                reference += " · " + error.Message;
            }
        }
        if (activeProjectGrid is { } displayGrid && project.OutputReference is { } output)
        {
            reference += $" · {displayGrid.Name} · XY {PhotoUnits.UnitLabel(displayGrid.NativeUnit)}" +
                $" · Z {PhotoUnits.UnitLabel(output.HeightUnit)}";
            if (output.HeightUnitOverride || output.HeightUnit != displayGrid.NativeUnit)
                reference += " (height override)";
        }
        projectReferenceStatus.Text = "Saved project reference · " + reference;
        tooltips.SetToolTip(projectReferenceStatus, projectReferenceStatus.Text);
    }

    private async Task ShowImportedCameraCoordinatesAsync(PhotogrammetryProject project, RtkPhotoIntake intake, CancellationToken token)
    {
        try
        {
            rtkNormalization = await intake.NormalizeCameraPositionsAsync(token);
            audit.Lines = [.. audit.Lines, $"Image normalization · {rtkNormalization.Operation}"];
            if (rtkNormalization.GridSha256 is { } sourceGrid)
                audit.Lines = [.. audit.Lines, $"Source height grid · {rtkNormalization.Grid} · SHA-256 {sourceGrid}"];
            if (project.OutputReference is not { HorizontalEpsg: not null } delivery)
                return;
            gridCameraPositions = await delivery.TransformCameraPositionsAsync(intake.Criteria, rtkNormalization, token);
            var xy = PhotoUnits.UnitLabel(gridCameraPositions.Grid.NativeUnit);
            var z = PhotoUnits.UnitLabel(gridCameraPositions.HeightUnit);
            cameras.Columns[13].HeaderText = $"Project Easting ({xy})";
            cameras.Columns[14].HeaderText = $"Project Northing ({xy})";
            cameras.Columns[15].HeaderText = $"Project Height ({z})";
            ToggleRtkColumns(true);
            if (gridCameraPositions.GridSha256 is { } deliveryGrid)
                audit.Lines = [.. audit.Lines, $"Project height grid · {ProjectCoordinateTools.Geoid18ConusGridName} · undulations in metres · SHA-256 {deliveryGrid}"];
        }
        catch (Exception error) when (IsReviewError(error))
        {
            audit.Lines = [.. audit.Lines, $"Coordinate preview unavailable · {error.Message}"];
        }
    }
}
