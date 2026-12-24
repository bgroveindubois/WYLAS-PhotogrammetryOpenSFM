using System.Diagnostics;
using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private async Task OpenDeliverablesAsync()
    {
        if (current is not { } project || !openDeliverables.Enabled)
            return;
        await RunAsync("Finding the project deliverables…", async token =>
        {
            var results = await OpenSfmSurfaceSession.StatusAsync(project, token);
            var notices = new List<string>();
            foreach (var run in new[] { results.Step2, results.Step3 })
            {
                if (run is null || !CanOpenSurfaceReview(run) ||
                    await PhotogrammetryDeliverables.PublishedPathAsync(project, run.Receipt.Stage, token) is not null)
                    continue;
                if (await PublishSurfaceDeliverableAsync(project, run, token, publishRegistration: false) is { } issue)
                    notices.Add(issue);
            }
            if (!CanOpenSurfaceReview(results.Step3) &&
                await PhotogrammetryDeliverables.PublishedRevisionAsync(project, 3, token) is not null)
                notices.Add("The published orthomosaic is from an earlier run. Finish the current Step 3 to update the delivery.");
            if (!CanOpenSurfaceReview(results.Step2) &&
                await PhotogrammetryDeliverables.PublishedRevisionAsync(project, 2, token) is not null)
                notices.Add("The published point cloud is from an earlier run. Finish the current Step 2 to update the delivery.");

            string directory = await PhotogrammetryRegisteredDeliverables.PublishAsync(project, initialRuntime, token)
                ?? PhotogrammetryDeliverables.DirectoryFor(project);
            if (groundControl?.SiteRegistration is { } registration && !registration.MatchesStep1(results.Step1))
                notices.Add("The saved GCP fit belongs to an earlier Step 1 run. Preview and apply a new fit for this reconstruction.");
            if (!Directory.Exists(directory))
                throw new IOException(notices.Count > 0 ? notices[0] : "Complete Step 2 or Step 3 to create project deliverables.");
            if (!smokeMode)
            {
                if (notices.Count > 0)
                    MessageBox.Show(this, string.Join("\n\n", notices), "Project Deliverables", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true })?.Dispose();
            }
            status.Text = notices.Count > 0 ? notices[0] : $"Project Deliverables · {directory}";
        });
    }

    private async Task PublishGroundControlSiteRegistrationAsync(PhotogrammetryProject project,
        PhotogrammetryGroundControl control, CancellationToken token)
    {
        string? path = await PhotogrammetryRegisteredDeliverables.PublishAsync(project, initialRuntime, token);
        string frame = control.SiteRegistration?.IsLocalSite == true ? "Local Site" : "Registered Grid";
        status.Text = path is null ? $"{frame} registration saved." : $"{frame} registration and available deliverables saved.";
        audit.AppendText($"\r\n{frame} registration · {path ?? Path.Combine(Path.GetDirectoryName(project.Path)!, "000_PhotogrammetryProjectInfo.html")}");
    }

    private async Task<string?> PublishSurfaceDeliverableAsync(PhotogrammetryProject project, OpenSfmSurfaceRun run,
        CancellationToken token, bool publishRegistration = true)
    {
        if (!CanOpenSurfaceReview(run))
            return null;
        string previousStatus = status.Text;
        int stage = run.Receipt.Stage;
        string name = PhotogrammetryDeliverables.IsTiled(run)
            ? stage == 2 ? "Point-cloud tiles" : "DSM and orthomosaic tiles"
            : stage == 2 ? "Dense.las" : "Orthomosaic.tif";
        status.Text = $"Publishing {name} to Deliverables…";
        try
        {
            string path = await PhotogrammetryDeliverables.PublishAsync(project, stage, run, token);
            status.Text = $"{name} ready in Deliverables";
            audit.AppendText($"\r\nStep {stage} deliverable · {path}");
            await PhotogrammetryProjectDeliveryHistory.PublishGridAsync(project, run, token);
            if (publishRegistration && await PhotogrammetryRegisteredDeliverables.PublishAsync(project, initialRuntime, token) is { } registered)
            {
                status.Text = $"Step {stage} registered deliverables ready";
                audit.AppendText($"\r\nStep {stage} registered deliverables · {registered}");
            }
            return null;
        }
        catch (Exception error) when (IsReviewError(error))
        {
            string issue = $"{name} could not be published. {error.Message}";
            audit.AppendText($"\r\n{previousStatus}\r\n{issue}");
            status.Text = issue;
            return issue;
        }
    }

    private Task OpenProjectDeliveryHistoryAsync()
    {
        if (current is not { RtkIntake: not null } project || IsWorkspaceBusy)
            return Task.CompletedTask;
        return RunAsync("Reading project delivery history…", async token =>
        {
            string index = await PhotogrammetryProjectDeliveryHistory.IndexAsync(project, token);
            var surfaces = await OpenSfmSurfaceSession.StatusAsync(project, token);
            foreach (var run in new[] { surfaces.Step2, surfaces.Step3 })
                if (run is not null && CanOpenSurfaceReview(run))
                    await PhotogrammetryProjectDeliveryHistory.PublishGridAsync(project, run, token);
            await PhotogrammetryRegisteredDeliverables.PublishAsync(project, initialRuntime, token);
            var versions = await PhotogrammetryProjectDeliveryHistory.VersionsAsync(project, token);
            using var dialog = new Form { Text = "Project info and export history", ClientSize = new(1030, 475),
                MinimumSize = new(775, 350), StartPosition = FormStartPosition.CenterParent };
            var rows = new DataGridView { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
                AllowUserToDeleteRows = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
                RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
            foreach (string label in new[] { "Version", "Project", "Product", "Reference", "Stored file or folder" })
                rows.Columns.Add(label, label);
            rows.Columns[0].FillWeight = 62;
            rows.Columns[4].FillWeight = 185;
            foreach (var version in versions.Reverse())
            {
                string product = version.IsTileSet ? $"{version.Kind} ({version.TileCount:N0} tiles)" : version.Kind;
                int row = rows.Rows.Add(version.Stamp, version.ProjectFile, product, version.Frame, version.RelativePath);
                rows.Rows[row].Tag = version;
            }
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new(8) };
            var open = new Button { Text = "Open project info HTML", AutoSize = true };
            var export = new Button { Text = "Export selected version…", AutoSize = true, Enabled = versions.Count > 0 };
            var potree = new Button { Text = "View selected cloud in Potree…", AutoSize = true };
            var newVersion = new Button { Text = "Create project version…", AutoSize = true };
            var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
            buttons.Controls.AddRange([open, export, potree, newVersion, close]);
            dialog.Controls.AddRange([rows, buttons]);
            dialog.CancelButton = close;
            bool CanViewLas() => initialRuntime is not null && rows.CurrentRow?.Tag is PhotogrammetryDeliveryVersion version &&
                !version.IsTileSet && Path.GetExtension(version.RelativePath).ToLowerInvariant() is ".las" or ".laz";
            potree.Enabled = CanViewLas();
            rows.SelectionChanged += (_, _) => potree.Enabled = CanViewLas();
            potree.Click += async (_, _) =>
            {
                if (!CanViewLas() || rows.CurrentRow?.Tag is not PhotogrammetryDeliveryVersion selected || initialRuntime is not { } runtime)
                    return;
                export.Enabled = potree.Enabled = newVersion.Enabled = close.Enabled = dialog.ControlBox = rows.Enabled = false;
                dialog.Text = $"Preparing Potree preview · {selected.Stamp}";
                using var wait = new CancellationTokenSource();
                var stop = new Button { Text = "Cancel preview", AutoSize = true };
                buttons.Controls.Add(stop);
                stop.Click += (_, _) => wait.Cancel();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(wait.Token, token);
                try { await OpenPotreePreviewAsync(project, selected, runtime, dialog, linked.Token); }
                catch (OperationCanceledException) when (linked.IsCancellationRequested) { status.Text = "Potree preview cancelled."; }
                catch (Exception error) when (IsReviewError(error))
                { MessageBox.Show(dialog, error.Message, "Potree preview", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                finally
                {
                    buttons.Controls.Remove(stop);
                    stop.Dispose();
                    dialog.Text = "Project info and export history";
                    export.Enabled = newVersion.Enabled = close.Enabled = dialog.ControlBox = rows.Enabled = true;
                    potree.Enabled = CanViewLas();
                }
            };
            newVersion.Click += (_, _) =>
            {
                if (MessageBox.Show(dialog, "Create and open a new project version using the same admitted photographs and processing settings. " +
                    "It starts with a fresh calibration and ground-control review.", "Create project version", MessageBoxButtons.OKCancel,
                    MessageBoxIcon.Information) == DialogResult.OK)
                    dialog.DialogResult = DialogResult.Retry;
            };
            open.Click += (_, _) => Process.Start(new ProcessStartInfo(index) { UseShellExecute = true })?.Dispose();
            export.Click += async (_, _) =>
            {
                if (rows.CurrentRow?.Tag is not PhotogrammetryDeliveryVersion selected)
                    return;
                string? target = ChooseDeliveryDestination(selected);
                if (target is null)
                    return;
                export.Enabled = potree.Enabled = newVersion.Enabled = close.Enabled = rows.Enabled = false;
                dialog.ControlBox = false;
                try
                {
                    await PhotogrammetryProjectDeliveryHistory.ExportCopyAsync(project, selected, target, token);
                    status.Text = $"Exported {selected.Stamp} · {target}";
                    dialog.Text = $"Project info and export history · Exported {selected.Stamp}";
                }
                catch (Exception error) when (IsReviewError(error))
                {
                    MessageBox.Show(dialog, error.Message, "Export version", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally
                {
                    export.Enabled = newVersion.Enabled = close.Enabled = dialog.ControlBox = rows.Enabled = true;
                    potree.Enabled = CanViewLas();
                }
            };

            string? ChooseDeliveryDestination(PhotogrammetryDeliveryVersion selected)
            {
                string root = PhotogrammetryProjectDeliveryHistory.FolderFor(project);
                string name = Path.GetFileName(selected.RelativePath);
                if (selected.IsTileSet)
                {
                    using var folder = new FolderBrowserDialog
                    {
                        Description = $"Choose the parent folder for the {name} tile set", UseDescriptionForTitle = true,
                        InitialDirectory = root
                    };
                    return folder.ShowDialog(dialog) == DialogResult.OK ? Path.Combine(folder.SelectedPath, name) : null;
                }
                using var file = new SaveFileDialog { FileName = name, InitialDirectory = root, AddExtension = true,
                    DefaultExt = Path.GetExtension(name), OverwritePrompt = false, Title = "Export a versioned delivery copy" };
                return file.ShowDialog(dialog) == DialogResult.OK ? file.FileName : null;
            }

            if (dialog.ShowDialog(TopLevelControl ?? this) == DialogResult.Retry)
            {
                status.Text = "Creating the versioned project…";
                var initial = ReadStage1Plan(project);
                var dense = ReadStage2Plan(project);
                var products = ReadStage3Plan(project);
                var copy = await PhotogrammetryProjectDeliveryHistory.CreateProjectVersionAsync(project, token);
                if (initial is not null)
                    SaveStagePlan(copy, 1, initial);
                if (dense is not null)
                    SaveStagePlan(copy, 2, dense);
                if (products is not null)
                    SaveStagePlan(copy, 3, products);
                await ReviewAsync(copy, token);
            }
        });
    }
}
