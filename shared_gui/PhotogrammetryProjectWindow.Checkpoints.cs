using System.Globalization;
using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private sealed class ProjectedCheckpointDialog : Form
    {
        private readonly TextBox pnezd = new() { ReadOnly = true, AccessibleName = "Withheld PNEZD source", Dock = DockStyle.Fill };
        private readonly TextBox observations = new() { ReadOnly = true, AccessibleName = "Checkpoint image observations JSON", Dock = DockStyle.Fill };
        private readonly TextBox epsg = new() { AccessibleName = "PNEZD source EPSG code", PlaceholderText = "For example, 6409 for Arizona West (ft)", Dock = DockStyle.Fill };
        private readonly ComboBox horizontal = UnitSelector("PNEZD horizontal units");
        private readonly ComboBox elevation = UnitSelector("PNEZD elevation units");
        private readonly Button apply = new() { Text = "Use checkpoints", AutoSize = true };
        private readonly Label feedback = new() { AutoSize = true, MaximumSize = new(490, 0), ForeColor = DesktopTheme.SecondaryText };
        private bool validating;
        public OpenSfmPnezdCheckpoints? Source { get; private set; }

        public ProjectedCheckpointDialog(PhotogrammetryOutputReference? outputReference, LinearUnit projectHorizontalUnit,
            OpenSfmPnezdCheckpoints? previous)
        {
            Text = "Withheld GEOID18 PNEZD checkpoints";
            ClientSize = new(680, 350);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            Font = DesktopTheme.UiFont;
            int? initialEpsg = previous?.HorizontalEpsg ?? outputReference?.HorizontalEpsg;
            epsg.Text = initialEpsg?.ToString(CultureInfo.InvariantCulture) ?? "";
            pnezd.Text = previous?.PnezdPath ?? "";
            observations.Text = previous?.ObservationsPath ?? "";
            elevation.SelectedIndex = (int)(previous?.HeightUnit ?? outputReference?.HeightUnit ?? LinearUnit.Meter);
            horizontal.SelectedIndex = (int)(previous?.HorizontalUnit ?? projectHorizontalUnit);

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(12), ColumnCount = 2 };
            layout.ColumnStyles.Add(new(SizeType.Absolute, 154));
            layout.ColumnStyles.Add(new(SizeType.Percent, 100));
            Add("PNEZD", FilePicker(pnezd, "PNEZD point files|*.csv;*.txt;*.pnezd|All files|*.*", false), 0);
            Add("Image marks (optional)", FilePicker(observations, "Checkpoint marks JSON|*.json", true), 1);
            Add("Source projected EPSG", epsg, 2);
            Add("Source grid units", horizontal, 3);
            Add("Source elevation units", elevation, 4);
            Add("Vertical reference", new Label { Text = "NAVD88 / GEOID18 CONUS", AutoSize = true }, 5);
            layout.Controls.Add(new Label
            {
                AutoSize = true, MaximumSize = new(490, 0), Padding = new(0, 6, 0, 6),
                Text = "Choose the coordinate system and units used by the controller export. Use grid Northing/Easting. " +
                    "Studio converts the elevations to ellipsoid metres for checkpoint comparison. Points without marks stay unscored."
            }, 1, 6);
            layout.Controls.Add(feedback, 1, 7);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
            actions.Controls.AddRange([apply, cancel]);
            layout.Controls.Add(actions, 1, 8);
            Controls.Add(layout);
            AcceptButton = apply;
            CancelButton = cancel;
            apply.Click += async (_, _) => await ApplyAsync();
            FormClosing += (_, args) => { if (validating) args.Cancel = true; };

            void Add(string title, Control control, int row)
            {
                layout.Controls.Add(new Label { Text = title, AutoSize = true }, 0, row);
                layout.Controls.Add(control, 1, row);
            }
        }

        private async Task ApplyAsync()
        {
            if (validating)
                return;
            if (!File.Exists(pnezd.Text) || observations.Text.Length > 0 && !File.Exists(observations.Text))
            {
                feedback.Text = "Select the PNEZD source and any optional marks file.";
                return;
            }
            string code = epsg.Text.Trim();
            if (code.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase))
                code = code[5..].Trim();
            if (!int.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out int sourceEpsg) || sourceEpsg <= 0)
            {
                feedback.Text = "Enter the NAD83(2011) projected EPSG code used by the controller.";
                return;
            }

            var selected = new OpenSfmPnezdCheckpoints(pnezd.Text, observations.Text.Length == 0 ? null : observations.Text,
                sourceEpsg, (LinearUnit)horizontal.SelectedIndex, (LinearUnit)elevation.SelectedIndex);
            try
            {
                validating = true;
                apply.Enabled = false;
                feedback.Text = "Verifying the projected grid reference…";
                await ProjectCoordinateTools.DefinePhotogrammetryOutputAsync(sourceEpsg, "EPSG:6319");
                Source = selected;
            }
            catch (Exception error) when (IsReviewError(error))
            {
                feedback.Text = error.Message;
            }
            finally
            {
                validating = false;
                apply.Enabled = true;
            }
            if (Source is not null)
                DialogResult = DialogResult.OK;
        }

        private Control FilePicker(TextBox box, string filter, bool clearable)
        {
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = clearable ? 3 : 2, AutoSize = true };
            layout.ColumnStyles.Add(new(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new(SizeType.AutoSize));
            var browse = new Button { Text = "Browse…", AutoSize = true };
            browse.Click += (_, _) =>
            {
                using var picker = new OpenFileDialog { Filter = filter };
                if (picker.ShowDialog(this) == DialogResult.OK)
                    box.Text = picker.FileName;
            };
            layout.Controls.Add(box, 0, 0);
            layout.Controls.Add(browse, 1, 0);
            if (clearable)
            {
                var clear = new Button { Text = "Clear", AutoSize = true };
                clear.Click += (_, _) => box.Clear();
                layout.Controls.Add(clear, 2, 0);
            }
            return layout;
        }

        private static ComboBox UnitSelector(string name)
        {
            var units = new ComboBox { AccessibleName = name, Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
            PhotoUnits.AddUnits(units);
            return units;
        }
    }
}
