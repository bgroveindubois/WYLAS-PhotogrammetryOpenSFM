using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private Task RematchGroundControlAsync()
    {
        if (IsWorkspaceBusy || GroundControlRematchIssue() is not null || current is not { } project)
            return Task.CompletedTask;
        return ProcessInitialAsync(async (progress, token) =>
        {
            var plan = ReadStage1Plan(project) ?? DefaultStep1Plan();
            var rematch = plan with { ExactCameraPositionTrial = false };
            var runtime = ResolveStep1Runtime(rematch);
            var control = await PhotogrammetryGroundControl.OpenAsync(project, token);
            var prepared = await PhotogrammetryGcpRematchInput.PrepareAsync(project, control, token);
            string explanation = $"Rematch the photos and fit {prepared.Count:N0} surveyed GCPs using the weighted RTK camera priors. " +
                "Camera geolocation lock is off for this run. The project's lock choice is retained. Review the new calibration before running Step 2.";
            if (control.SiteRegistration is not null)
                explanation += " The earlier site shift is tied to its original calibration and will not be applied to the rematched run.";
            if (MessageBox.Show(TopLevelControl ?? this, explanation, "Rematch and optimize using GCPs", MessageBoxButtons.OKCancel,
                    MessageBoxIcon.Information) != DialogResult.OK)
                return initialReview!;
            Action<PhotogrammetryProcessingEvidence>? processingEvidence = null;
            return await OpenSfmStep1Session.RunAsync(project, runtime, rematch.Checkpoints, rematch.Limits, progress, token,
                rematch.CameraProfile, rematch.TiePointProfile, rematch.PnezdCheckpoints, resources: ActiveResourceLimits,
                stageProgress: BeginStep1Progress(false), workProgress: ObserveStep1Work(), fittingControl: prepared,
                processingEvidence: processingEvidence, featureResolution: FeatureResolutionFor(rematch),
                cameraGroups: ResolveCalibrationProfiles(rematch));
        });
    }

    private Task FitGroundControlSiteAsync()
    {
        if (IsWorkspaceBusy || !CanFitGroundControlSite || current is not { } project)
            return Task.CompletedTask;

        return RunAsync("Triangulating saved GCP photo marks…", async token =>
        {
            var control = await PhotogrammetryGroundControl.OpenAsync(project, token);
            var measurements = await PhotogrammetryGcpSiteRegistration.MeasureAsync(project, control, token);
            using var dialog = new GroundControlSiteFitDialog(control, measurements);
            if (dialog.ShowDialog(TopLevelControl ?? this) != DialogResult.OK)
            {
                status.Text = "GCP shift preview closed.";
                return;
            }

            token.ThrowIfCancellationRequested();
            status.Text = "Saving the GCP registration and preparing registered deliverables…";
            var saved = await control.ApplySiteRegistrationAsync(measurements, dialog.Excluded,
                dialog.AllowScale, dialog.AllowRotation, token);
            groundControl = saved;
            UpdateGroundControlWorkflow();
            await PublishGroundControlSiteRegistrationAsync(project, saved, token);
        });
    }

    private sealed class GroundControlSiteFitDialog : Form
    {
        private const int IncludedColumn = 0;
        private const int NorthColumn = 4;
        private const int EastColumn = 5;
        private const int HeightColumn = 6;
        private const int HorizontalColumn = 7;
        private const int ImageErrorColumn = 8;
        private const int StatusColumn = 9;

        private readonly PhotogrammetryGcpSiteMeasurements measurements;
        private readonly DataGridView table = new()
        {
            Name = "GroundControlSiteFitTable", Dock = DockStyle.Fill, AllowUserToAddRows = false,
            AllowUserToDeleteRows = false, AllowUserToResizeRows = false, RowHeadersVisible = false,
            MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            BackgroundColor = SystemColors.Window, ForeColor = SystemColors.WindowText
        };
        private readonly Label shift = new() { AutoSize = true, AccessibleName = "Registration shift" };
        private readonly Label explanation = new() { AutoSize = true };
        private readonly Label fitStatus = new() { AutoSize = true };
        private readonly CheckBox scale = new() { Text = "Allow horizontal scale", AutoSize = true };
        private readonly CheckBox rotation = new() { Text = "Allow horizontal rotation", AutoSize = true };
        private readonly Button apply = new() { Text = "Apply shift", AutoSize = true, Enabled = false };
        private readonly HashSet<PhotogrammetryGroundPointId> excluded = [];

        public IReadOnlySet<PhotogrammetryGroundPointId> Excluded => excluded;
        public bool AllowScale => scale.Checked;
        public bool AllowRotation => rotation.Checked;

        public GroundControlSiteFitDialog(PhotogrammetryGroundControl control, PhotogrammetryGcpSiteMeasurements measurements)
        {
            this.measurements = measurements;
            Text = "Fit dataset with single point shift";
            ClientSize = new Size(1040, 525);
            MinimumSize = new Size(830, 425);
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            ShowInTaskbar = false;
            explanation.MaximumSize = new Size(770, 0);
            fitStatus.MaximumSize = new Size(770, 0);

            string horizontal = CoordinateUnits.Symbol(measurements.HorizontalUnit);
            string height = CoordinateUnits.Symbol(measurements.HeightUnit);
            table.Columns.Add(new DataGridViewCheckBoxColumn
            {
                HeaderText = "Use", Name = "UsePoint", MinimumWidth = 42, FillWeight = 40,
                SortMode = DataGridViewColumnSortMode.Automatic
            });
            AddColumn("GCP", 75);
            AddColumn("Survey source", 116);
            AddColumn("Marks", 58, numeric: true, format: "0");
            AddColumn($"North ({horizontal})", 86, numeric: true, format: "0.0000");
            AddColumn($"East ({horizontal})", 80, numeric: true, format: "0.0000");
            AddColumn($"Elevation ({height})", 98, numeric: true, format: "0.0000");
            AddColumn($"Horizontal ({horizontal})", 100, numeric: true, format: "0.0000");
            AddColumn("Max image error (px)", 85, numeric: true, format: "0.00");
            AddColumn("Review", 192);
            table.Columns[ImageErrorColumn].ToolTipText = "Largest pixel error of the triangulated point across its marked photos.";

            var sourceNames = control.Sources.ToDictionary(source => source.Id, source => Path.GetFileName(source.SourcePath));
            foreach (var point in measurements.Points)
            {
                int index = table.Rows.Add(point.Measured is not null && !point.IsQcCheck, point.PointId.Name,
                    sourceNames[point.PointId.SourceId], (double)point.Marks);
                var row = table.Rows[index];
                row.Tag = point.PointId;
                row.Cells[IncludedColumn].ReadOnly = point.Measured is null || point.IsQcCheck;
                row.Cells[ImageErrorColumn].Value = point.ReprojectionPixels;
                string review = point.IsQcCheck ? "QC check · withheld" : "";
                if (point.Issue is { } issue)
                    review = point.IsQcCheck ? $"{review} · {issue}" : issue;
                row.Cells[StatusColumn].Value = review;
                row.Cells[StatusColumn].ToolTipText = review;
            }

            var options = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
            options.Controls.AddRange([scale, rotation]);
            var legend = new Label
            {
                AutoSize = true, MaximumSize = new Size(770, 0),
                Text = "Residuals show the adjusted photo point minus the surveyed point. QC checks are scored separately and stay out of the fit."
            };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
            CancelButton = cancel;
            apply.Click += (_, _) => DialogResult = DialogResult.OK;
            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.RightToLeft
            };
            buttons.Controls.AddRange([cancel, apply]);
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 7 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int row = 0; row < layout.RowCount; row++)
                layout.RowStyles.Add(new RowStyle(row == 4 ? SizeType.Percent : SizeType.AutoSize, row == 4 ? 100 : 0));
            layout.Controls.Add(shift, 0, 0);
            layout.Controls.Add(explanation, 0, 1);
            layout.Controls.Add(options, 0, 2);
            layout.Controls.Add(legend, 0, 3);
            layout.Controls.Add(table, 0, 4);
            layout.Controls.Add(fitStatus, 0, 5);
            layout.Controls.Add(buttons, 0, 6);
            Controls.Add(layout);
            table.CurrentCellDirtyStateChanged += (_, _) =>
            {
                if (table.IsCurrentCellDirty && table.CurrentCell is DataGridViewCheckBoxCell)
                    table.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            table.CellValueChanged += (_, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex != IncludedColumn ||
                    table.Rows[e.RowIndex] is not { Tag: PhotogrammetryGroundPointId id } row)
                    return;
                if (row.Cells[IncludedColumn].Value is true)
                    excluded.Remove(id);
                else
                    excluded.Add(id);
                Refit();
            };
            table.Sorted += (_, _) => table.ClearSelection();
            scale.CheckedChanged += (_, _) => Refit();
            rotation.CheckedChanged += (_, _) => Refit();
            Shown += (_, _) => table.ClearSelection();
            Refit();
        }

        private void AddColumn(string title, int weight, bool numeric = false, string format = "")
        {
            table.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = title, ReadOnly = true, FillWeight = weight,
                SortMode = DataGridViewColumnSortMode.Automatic,
                ValueType = numeric ? typeof(double) : typeof(string),
                DefaultCellStyle = new DataGridViewCellStyle
                {
                    Format = format, NullValue = "—",
                    Alignment = numeric ? DataGridViewContentAlignment.MiddleRight : DataGridViewContentAlignment.MiddleLeft
                }
            });
        }

        private void Refit()
        {
            var fit = PhotogrammetryGcpSiteRegistration.Fit(measurements, excluded, AllowScale, AllowRotation);
            string horizontal = CoordinateUnits.Symbol(measurements.HorizontalUnit);
            string height = CoordinateUnits.Symbol(measurements.HeightUnit);
            if (fit.Transform is { } transform)
            {
                shift.Text = $"Northing Δ {Signed(transform.DeltaNorth)} {horizontal}     " +
                    $"Easting Δ {Signed(transform.DeltaEast)} {horizontal}     Elevation Δ {Signed(transform.DeltaHeight)} {height}";
                explanation.Text = transform.IsLocalSite
                    ? $"Local Site · Scale {transform.Scale:0.00000000} · Rotation {transform.RotationDegrees:+0.0000000;-0.0000000;0.0000000}°     " +
                      $"Pivot N {transform.PivotNorthing:0.0000}, E {transform.PivotEasting:0.0000} {horizontal}"
                    : "Grid registration · Translation only";
            }
            else
            {
                shift.Text = "No shift available";
                explanation.Text = AllowScale || AllowRotation ? "Local Site fit" : "Grid registration · Translation only";
            }
            var residuals = fit.Residuals.ToDictionary(row => row.Point.PointId);
            foreach (DataGridViewRow row in table.Rows)
            {
                var id = (PhotogrammetryGroundPointId)row.Tag!;
                var residual = residuals.GetValueOrDefault(id)?.Residual;
                row.Cells[NorthColumn].Value = residual?.Y;
                row.Cells[EastColumn].Value = residual?.X;
                row.Cells[HeightColumn].Value = residual?.Z;
                row.Cells[HorizontalColumn].Value = residual is { } delta ? double.Hypot(delta.X, delta.Y) : null;
                bool included = residuals[id].Included;
                bool qc = residuals[id].Point.IsQcCheck;
                row.DefaultCellStyle.BackColor = qc ? Color.LightYellow : included ? SystemColors.Window : SystemColors.Control;
                row.DefaultCellStyle.ForeColor = included || qc ? SystemColors.WindowText : SystemColors.GrayText;
                row.DefaultCellStyle.SelectionBackColor = included ? SystemColors.Highlight : row.DefaultCellStyle.BackColor;
                row.DefaultCellStyle.SelectionForeColor = included ? SystemColors.HighlightText : row.DefaultCellStyle.ForeColor;
            }
            int qcCount = measurements.Points.Count(point => point.IsQcCheck);
            int qcScored = fit.Residuals.Count(row => row.Point.IsQcCheck && row.Residual is not null);
            string checks = qcCount > 0 ? $" QC checks scored {qcScored:N0}/{qcCount:N0}." : "";
            fitStatus.Text = fit.Issue ?? $"{fit.IncludedCount:N0} of {measurements.Points.Count - qcCount:N0} fitting GCPs used.{checks} " +
                "Applying this fit releases shifted LAS/LAZ, DSM and orthomosaic products as they become available. Original runs stay internal.";
            apply.Enabled = fit.Transform is not null;
        }

        internal void VerifyControlsForSmoke()
        {
            if (table.Rows.Count != 1 || AllowScale || AllowRotation || !apply.Enabled ||
                table.Rows[0].Cells[HorizontalColumn].Value is not double residual || residual > 1e-8)
                throw new InvalidOperationException("The initial site-fit preview should use only the marked GCP with translation.");
            var row = table.Rows[0];
            row.Cells[IncludedColumn].Value = false;
            if (apply.Enabled || Excluded.Count != 1 || row.DefaultCellStyle.ForeColor != SystemColors.GrayText ||
                row.Cells[HorizontalColumn].Value is not null)
                throw new InvalidOperationException("Excluding the only tagged GCP should gray the row and clear the fit.");
            row.Cells[IncludedColumn].Value = true;
            scale.Checked = true;
            if (apply.Enabled || !AllowScale || AllowRotation)
                throw new InvalidOperationException("One marked GCP cannot determine horizontal scale.");
            scale.Checked = false;
            rotation.Checked = true;
            if (apply.Enabled || !AllowRotation)
                throw new InvalidOperationException("One marked GCP cannot determine horizontal rotation.");
            rotation.Checked = false;
            if (!apply.Enabled || Excluded.Count != 0)
                throw new InvalidOperationException("Restoring translation should recover the preview.");
        }

        internal void VerifyWithheldForSmoke()
        {
            if (table.Rows.Count != 1 || apply.Enabled || table.Rows[0].Cells[IncludedColumn] is not { ReadOnly: true, Value: false } ||
                table.Rows[0].Cells[StatusColumn].Value is not string review || !review.Contains("QC check · withheld", StringComparison.Ordinal))
                throw new InvalidOperationException("A QC check without any fitting control must be visibly withheld and cannot produce a shift.");
        }

        private static string Signed(double number) => number.ToString("+0.0000;-0.0000;0.0000");
    }
}
