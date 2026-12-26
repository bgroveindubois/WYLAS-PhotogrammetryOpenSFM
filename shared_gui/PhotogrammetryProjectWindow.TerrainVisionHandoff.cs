using System.Diagnostics;
using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private readonly TreeNode workDeliverablesNode = new("Step 4 · Work deliverables");
    private string? terrainVisionExecutable;

    private bool CanCreateTerrainVisionProject => HasAppliedShift && current?.RtkIntake is not null &&
        initialReview?.HasTerrainVisionExport == true && CanOpenSurfaceReview(surfaceStatus?.Step2) &&
        CanOpenSurfaceReview(surfaceStatus?.Step3) && !HasTiledSurfaceDelivery;

    private bool HasTiledSurfaceDelivery =>
        surfaceStatus?.Step2 is { } dense && PhotogrammetryDeliverables.IsTiled(dense) ||
        surfaceStatus?.Step3 is { } raster && PhotogrammetryDeliverables.IsTiled(raster);

    private void UpdateWorkDeliverables()
    {
        if (current?.RtkIntake is null)
        {
            workDeliverablesNode.Remove();
            return;
        }
        if (workDeliverablesNode.TreeView is null)
            productsNode.TreeView?.Nodes.Add(workDeliverablesNode);
        workDeliverablesNode.Text = CanCreateTerrainVisionProject ? "Step 4 · Work deliverables · Ready" : "Step 4 · Work deliverables";
        workDeliverablesNode.Tag = CanCreateTerrainVisionProject
            ? "Right-click to create a Terrain Vision project or open project info and export history."
            : !HasAppliedShift ? ShiftNotice()
            : HasTiledSurfaceDelivery ? "Open the tile folders from Results. The automatic Terrain Vision handoff uses a single LAS and orthomosaic."
            : initialReview?.Receipt.TerrainVision?.Issue ?? "Complete Steps 1–3 with a verified camera bundle to create a Terrain Vision project.";
    }

    private Task CreateTerrainVisionProjectAsync()
    {
        if (current is not { } project || IsWorkspaceBusy || !CanCreateTerrainVisionProject)
            return Task.CompletedTask;

        using var target = new SaveFileDialog
        {
            Title = "Create WYLAS Terrain Vision project", Filter = "WYLAS Terrain Vision project (*.wylas)|*.wylas",
            DefaultExt = "wylas", AddExtension = true, CheckPathExists = true,
            InitialDirectory = Path.GetDirectoryName(project.Path),
            FileName = project.Name + " - Registered.wylas",
            OverwritePrompt = false
        };
        if (target.ShowDialog(TopLevelControl ?? this) != DialogResult.OK)
            return Task.CompletedTask;

        string? executable = DiscoverTerrainVisionExecutable();
        if (executable is null)
        {
            using var program = new OpenFileDialog
            {
                Title = "Select WYLAS_Terrain_Vision.exe to open the new project",
                Filter = "WYLAS Terrain Vision (WYLAS_Terrain_Vision.exe)|WYLAS_Terrain_Vision.exe",
                CheckFileExists = true
            };
            if (program.ShowDialog(TopLevelControl ?? this) == DialogResult.OK)
                executable = terrainVisionExecutable = program.FileName;
        }

        string path = target.FileName;
        return RunAsync("Verifying cameras, original photos and surface products…", async token =>
        {
            var result = await TerrainVisionProjectHandoff.CreateAsync(project, path, registered: true, token);
            status.Text = $"Terrain Vision project saved with {result.MatchedPhotos:N0} matched photos · {result.ProjectPath}";
            audit.AppendText($"\r\nTerrain Vision project · {result.ProjectPath}");
            string? launchIssue = null;
            if (executable is not null && !smokeMode)
            {
                var start = new ProcessStartInfo(executable) { UseShellExecute = false };
                start.ArgumentList.Add(result.ProjectPath);
                try { Process.Start(start)?.Dispose(); }
                catch (Exception error) when (IsReviewError(error)) { launchIssue = error.Message; }
            }
            try
            {
                await PhotogrammetryProjectDeliveryHistory.RecordTerrainVisionAsync(project, result.ProjectPath, result.Frame,
                    $"{result.Step1Revision} / {result.Step2Revision} / {result.Step3Revision}", token);
            }
            catch (Exception error) when (IsReviewError(error))
            {
                throw new IOException($"The Terrain Vision project was saved at {result.ProjectPath}. " +
                    $"Project history could not be updated. {error.Message}", error);
            }
            if (launchIssue is not null)
                throw new IOException($"The Terrain Vision project was saved at {result.ProjectPath}. Windows could not open it. {launchIssue}");
        });
    }

    private string? DiscoverTerrainVisionExecutable()
    {
        string? configured = Environment.GetEnvironmentVariable("WYLAS_TERRAIN_VISION_EXE");
        return new[]
        {
            terrainVisionExecutable, configured,
            Path.Combine(AppContext.BaseDirectory, "WYLAS_Terrain_Vision", "WYLAS_Terrain_Vision.exe"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "WYLAS_Terrain_Vision", "WYLAS_Terrain_Vision.exe"))
        }.FirstOrDefault(path => path is not null && Path.IsPathFullyQualified(path) && File.Exists(path));
    }
}
