using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private async Task ShowProcessingOptionsAsync(int page = 1)
    {
        if (operation is not null)
            return;
        var project = current is { RtkIntake: not null } candidate && HasVerifiedStep1Photos() ? candidate : null;
        await RunAsync("Reading processing options…", async token =>
        {
            using var options = await CreateProcessingOptionsAsync(project, page, token);
            if (options.Window.ShowDialog(this) != DialogResult.OK)
            {
                status.Text = "Processing options closed.";
                return;
            }
            SaveProcessingOptions(project, options, ResourcePreferencesPath());
            status.Text = "Processing options saved. Run a single step or choose Run Steps 1–3.";
        });
    }

    private async Task<ProcessingOptionsDialog> CreateProcessingOptionsAsync(PhotogrammetryProject? project, int page,
        CancellationToken token)
    {
        OpenSfmDenseDetailPlanning? detail = null;
        OpenSfmRasterPlanning? raster = null;
        if (project is not null)
        {
            detail = await ReadDenseDetailForDialogAsync(project, token);
            try { raster = await OpenSfmSurfaceSession.ReadRasterPlanningAsync(project, token); }
            catch (Exception error) when (IsReviewError(error))
            {
                audit.AppendText($"\r\nRaster detail unavailable · {error.Message}");
            }
        }
        var grid = activeProjectGrid;
        if (project?.OutputReference?.HorizontalEpsg is int epsg && grid?.Epsg != epsg)
            grid = (await ProjectCoordinateTools.DefinePhotogrammetryProjectGridAsync(epsg, token)).Grid;
        LinearUnit units = grid?.NativeUnit ?? LinearUnit.Meter;
        var resourceEditor = new ResourceSettingsDialog(resourcePreferences, OpenSfmResourceLimits.Detect());
        if (project?.RtkIntake is not { } intake)
            return new ProcessingOptionsDialog(resourceEditor, null, null, null, null, units, page: 4, groundControlStatus: null);

        var initial = new Step1SettingsDialog(intake.Criteria, project.OutputReference,
            units, project.OutputReference?.HeightUnit ?? LinearUnit.Meter, ReadStage1Plan(project),
            ExactCameraPositionTrialAvailable(CanonicalRuntime()),
            intake.Photos.Where(photo => photo.Included && photo.Metadata is not null)
                .Select(photo => Math.Max(photo.Metadata!.Width, photo.Metadata.Height)).ToArray());
        var denseSettings = DensePlan(project);
        var rasterSettings = ReadStage3Plan(project) ?? OpenSfmProductSettings.ProjectDefault;
        var dense = new DenseReviewSettingsDialog(project.OutputReference, resourcePreferences?.MaximumGpuImageDimension,
            denseSettings, detail, units, sourceRelativeChoices: true);
        var products = new RasterReviewSettingsDialog(detail?.PhotoGsdMetres, units,
            rasterSettings, raster, ConfiguredDenseImageSize(project),
            workspaceName: standalone ? "WYLAS Photogrammetry" : "Studio");
        return new ProcessingOptionsDialog(resourceEditor, initial, dense, products, detail, units, page, GroundControlWorkflowDetail(),
            denseSettings.MergeCloudTiles, rasterSettings.MergeRasterTiles);
    }

    private void SaveProcessingOptions(PhotogrammetryProject? project, ProcessingOptionsDialog options, string resourcePath)
    {
        if (!options.Valid)
            throw new InvalidDataException("Review the highlighted processing options before saving.");
        var resources = options.Resources.Preferences;
        resources?.Validate();
        if (project is not null)
        {
            if (options.Initial is { } initial && initial.Plan != options.OpenedInitial)
                SaveStagePlan(project, 1, initial.Plan);
            if (options.DenseSettings is { } dense && dense != options.OpenedDense)
                SaveStagePlan(project, 2, dense);
            if (options.ProductSettings is { } products && products != options.OpenedProducts)
                SaveStagePlan(project, 3, products);
        }
        if (resources != options.OpenedResources)
        {
            WriteResourcePreferences(resourcePath, resources);
            resourcePreferences = resources;
        }
    }

    private async Task<OpenSfmDenseTargetSelection> ChooseDenseSettingsAsync(PhotogrammetryProject project,
        OpenSfmResourceLimits? resources, CancellationToken token)
    {
        var request = DensePlan(project) with { Resources = resources };
        var planning = request.MatchOrthoTarget ? await ReadDenseDetailForDialogAsync(project, token) : null;
        var target = ReadStage3Plan(project) ?? OpenSfmProductSettings.ProjectDefault;
        return OpenSfmDenseTargetSelection.Choose(request, target, planning);
    }

    private void RecordDenseTarget(OpenSfmDenseTargetSelection selection)
    {
        if (selection.Outcome == OpenSfmDenseTargetOutcome.Fixed)
            return;
        var description = DescribeDenseTarget(selection, activeProjectGrid?.NativeUnit ?? LinearUnit.Meter);
        audit.AppendText($"\r\n{description}");
        status.Text = description;
    }

    private static string DescribeDenseTarget(OpenSfmDenseTargetSelection selection, LinearUnit units)
    {
        string cap = selection.Settings.SourceResolution is { } preset
            ? selection.Estimate is { } estimate ? $"{preset} depth (up to {estimate.EffectiveImageSize:N0} px)" : $"{preset} depth"
            : $"{selection.EffectiveImageSize:N0} px";
        string expected = selection.Estimate?.EstimatedNativeSpacingMetres is double spacing ? DescribeRasterSpacing(spacing, units) : "";
        string desired = selection.TargetSpacingMetres is double target ? DescribeRasterSpacing(target, units) : "";
        return selection.Outcome switch
        {
            OpenSfmDenseTargetOutcome.EstimatedToMeetTarget => $"Target {desired} · Selects {cap} · Estimated native spacing {expected}.",
            OpenSfmDenseTargetOutcome.FinestEstimatedDetail => $"Target {desired} · Finest available choice {cap} · Estimated native spacing {expected}. Step 3 measures the actual spacing.",
            OpenSfmDenseTargetOutcome.NativeRasterRequested => $"Native output selected · Uses {cap}.",
            OpenSfmDenseTargetOutcome.EstimateUnavailable => $"Uses {cap} while a resolution estimate is unavailable.",
            _ => $"Fixed dense image limit {cap}."
        };
    }

    private static string DescribeDepthTime(TimeSpan duration) => duration.TotalDays >= 1 ? $"{duration.TotalDays:0.#} days" :
        duration.TotalHours >= 1 ? $"{duration.TotalHours:0.#} hr" :
        duration.TotalMinutes >= 1 ? $"{duration.TotalMinutes:0.#} min" : $"{duration.TotalSeconds:0.#} s";

    private sealed class ProcessingOptionsDialog : IDisposable
    {
        public readonly Form Window = new()
        {
            Text = "Processing Options", StartPosition = FormStartPosition.CenterParent,
            Size = new(880, 620), MinimumSize = new(760, 540), AutoScaleMode = AutoScaleMode.Dpi,
            Font = DesktopTheme.UiFont, ShowInTaskbar = false, MinimizeBox = false, MaximizeBox = false,
            ForeColor = DesktopTheme.TextColor, BackColor = Color.White
        };
        public readonly TabControl Tabs = new() { Dock = DockStyle.Fill, AccessibleName = "Processing settings" };
        public readonly ResourceSettingsDialog Resources;
        public readonly Step1SettingsDialog? Initial;
        public readonly DenseReviewSettingsDialog? Dense;
        public readonly RasterReviewSettingsDialog? Products;
        public readonly OpenSfmResourceLimits? OpenedResources;
        public readonly Step1Plan? OpenedInitial;
        public readonly OpenSfmDenseSettings? OpenedDense;
        public readonly OpenSfmProductSettings? OpenedProducts;
        private readonly CheckBox mergeCloud = new() { AutoSize = true, Text = "Merge LAS tiles into one point cloud" };
        private readonly CheckBox mergeRasters = new() { AutoSize = true, Text = "Merge DSM and orthomosaic tiles" };
        private readonly Label information = new() { AutoSize = true, Dock = DockStyle.Fill, ForeColor = DesktopTheme.SecondaryText };
        private readonly Button save = new() { Text = "Save choices", AutoSize = true, DialogResult = DialogResult.OK };

        public bool Valid => Resources.EditorValid && Initial?.EditorValid != false && Dense?.EditorValid != false && Products?.EditorValid != false;
        public OpenSfmDenseSettings? DenseSettings => Dense is null ? null : Dense.Settings with { MergeCloudTiles = mergeCloud.Checked };
        public OpenSfmProductSettings? ProductSettings => Products is null ? null : Products.Settings with { MergeRasterTiles = mergeRasters.Checked };

        public ProcessingOptionsDialog(ResourceSettingsDialog resources, Step1SettingsDialog? initial,
            DenseReviewSettingsDialog? dense, RasterReviewSettingsDialog? products, OpenSfmDenseDetailPlanning? planning,
            LinearUnit units, int page, string? groundControlStatus, bool mergeCloudTiles = true, bool mergeRasterTiles = true)
        {
            Resources = resources;
            Initial = initial;
            Dense = dense;
            Products = products;
            mergeCloud.Checked = mergeCloudTiles;
            mergeRasters.Checked = mergeRasterTiles;
            OpenedResources = resources.Preferences;
            OpenedInitial = initial?.Plan;
            OpenedDense = DenseSettings;
            OpenedProducts = ProductSettings;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new(12) };
            layout.RowStyles.Add(new(SizeType.Percent, 100));
            layout.RowStyles.Add(new(SizeType.AutoSize));
            layout.RowStyles.Add(new(SizeType.AutoSize));
            layout.Controls.Add(Tabs, 0, 0);
            information.Margin = new(3, 8, 3, 4);
            layout.Controls.Add(information, 0, 1);
            var close = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
            var footer = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
            footer.Controls.AddRange([close, save]);
            layout.Controls.Add(footer, 0, 2);
            Window.Controls.Add(layout);
            Window.AcceptButton = save;
            Window.CancelButton = close;

            if (initial is not null && dense is not null && products is not null)
            {
                AddTab("1. Camera calibration", initial.DetachEditor());
                AddTab("2. Dense detail", dense.DetachEditor());
                AddTab("3. DSM and orthomosaic", products.DetachEditor());
                initial.EditorChanged += (_, _) => Refresh();
                dense.EditorChanged += (_, _) => Refresh();
                products.EditorChanged += (_, _) => Refresh();
            }
            AddTab("Workstation resources", resources.DetachEditor());
            if (dense is not null && products is not null)
                AddTab("Exports", ExportOptions());
            resources.EditorChanged += (_, _) =>
            {
                dense?.SetPreviewGpuLimit(resources.Preferences?.MaximumGpuImageDimension);
                Refresh();
            };
            Tabs.SelectedIndex = Math.Clamp(page - 1, 0, Tabs.TabCount - 1);
            Tabs.SelectedIndexChanged += (_, _) => Refresh();
            Window.SizeChanged += (_, _) => information.MaximumSize = new(Math.Max(300, layout.ClientSize.Width - 26), 0);
            information.MaximumSize = new(Window.ClientSize.Width - 26, 0);
            Refresh();

            void AddTab(string title, Control editor)
            {
                var tab = new TabPage(title) { Padding = new(4), BackColor = Color.White };
                editor.Dock = DockStyle.Fill;
                tab.Controls.Add(editor);
                Tabs.TabPages.Add(tab);
            }

            Control ExportOptions()
            {
                var panel = new TableLayoutPanel { ColumnCount = 1, Padding = new(14), AutoScroll = true };
                panel.ColumnStyles.Add(new(SizeType.Percent, 100));
                Add("Step 2 · Point cloud", mergeCloud,
                    "Clear this option to keep separate LAS tiles and any selected LAZ copies in the project reference.");
                Add("Step 3 · DSM and orthomosaic", mergeRasters,
                    "Clear this option to keep separate GeoTIFF tiles for QGIS or another GIS.");
                return panel;

                void Add(string title, CheckBox choice, string detail)
                {
                    panel.Controls.Add(new Label { Text = title, AutoSize = true, Font = DesktopTheme.PaneTitleFont, Margin = new(3, 12, 3, 4) });
                    panel.Controls.Add(choice);
                    panel.Controls.Add(new Label { Text = detail, AutoSize = true, ForeColor = DesktopTheme.SecondaryText });
                }
            }

            void Refresh()
            {
                save.Enabled = Valid;
                OpenSfmDenseTargetSelection? target = null;
                if (dense is not null && products is not null)
                {
                    if (dense.EditorValid && products.EditorValid && resources.EditorValid && dense.Settings.MatchOrthoTarget)
                        target = OpenSfmDenseTargetSelection.Choose(dense.Settings with { Resources = resources.Preferences }, products.Settings, planning);
                    products.SetConfiguredImageSize(target?.EffectiveImageSize ?? dense.EffectiveImageSize);
                }
                if (!Valid)
                    information.Text = "Review the settings on each tab before saving.";
                else if (Tabs.SelectedIndex == 0 && groundControlStatus is not null)
                    information.Text = groundControlStatus;
                else if (Tabs.SelectedIndex is 1 or 2 && target is not null)
                    information.Text = DescribeDenseTarget(target, units);
                else
                    information.Text = "Save your choices, then start a step when ready.";
            }
        }

        public void Dispose()
        {
            Window.Dispose();
            Resources.Dispose();
            Initial?.Dispose();
            Dense?.Dispose();
            Products?.Dispose();
        }
    }
}
