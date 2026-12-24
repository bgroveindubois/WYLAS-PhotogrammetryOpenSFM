namespace Wylas.Gnss.Desktop.Mapping;

internal sealed partial class SurveyMapWorkspace
{
    private sealed class MapEntryForm : Form
    {
        private readonly TextBox entry = new() { Dock = DockStyle.Fill };
        private readonly NumericUpDown value;
        public string Query => entry.Text.Trim();
        public decimal Number => value.Value;

        public MapEntryForm(string caption, string prompt, string example, string? numberLabel, decimal initial, decimal minimum,
            decimal maximum, string? fixedQuery = null)
        {
            Text = caption;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            ClientSize = new(560, numberLabel is null ? 112 : 150);
            Font = DesktopTheme.UiFont;
            MinimizeBox = MaximizeBox = false;
            var layout = FormLayout();
            entry.PlaceholderText = example;
            entry.ReadOnly = fixedQuery is not null;
            entry.Text = fixedQuery ?? "";
            value = new() { Minimum = minimum, Maximum = maximum, Value = initial, Dock = DockStyle.Left, ThousandsSeparator = true };
            Add(layout, 0, prompt, entry);
            if (numberLabel is not null)
                Add(layout, 1, numberLabel, value);
            var accept = new Button { Text = fixedQuery is null ? "Find" : "Apply", AutoSize = true };
            accept.Click += (_, _) => { if (Query.Length > 0) DialogResult = DialogResult.OK; };
            AddButtons(this, layout, numberLabel is null ? 1 : 2, accept);
            Controls.Add(layout);
        }
    }

    private sealed class PlssScopeForm : Form
    {
        private readonly ComboBox mode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        private readonly ComboBox layer = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        private readonly TextBox township = new() { Dock = DockStyle.Fill, PlaceholderText = "T41NR108W, WY" };
        private readonly NumericUpDown section = new() { Minimum = 0, Maximum = 36, Width = 90 };
        private readonly ToolTip hints = new();
        public string Scope => mode.SelectedIndex switch { 1 => "Point", 2 => "Area", _ => "Township" };
        public PlssLayer Layer => (PlssLayer)(layer.SelectedIndex + 1);
        public int? Section => section.Value == 0 || Layer == PlssLayer.Township || Scope != "Township" ? null : (int)section.Value;
        public string TownshipQuery => township.Text.Trim();

        public PlssScopeForm(PlssScope? prior)
        {
            Text = "Download national PLSS";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            ClientSize = new(580, 242);
            Font = DesktopTheme.UiFont;
            MinimizeBox = MaximizeBox = false;
            var layout = FormLayout();
            mode.Items.AddRange(["Township and range", "Pick a map point", "Select a rectangle on the map"]);
            mode.SelectedIndex = prior?.Mode switch { "Point" => 1, "Area" => 2, _ => 0 };
            layer.Items.AddRange(["Township", "Section", "Intersected / QQ"]);
            layer.SelectedIndex = (int)(prior?.Layer ?? PlssLayer.Township) - 1;
            section.Value = prior?.Section ?? 0;
            hints.SetToolTip(township, "Enter T41NR108W, WY to narrow a nationwide search to Wyoming. Omit the state to show all matches.");
            hints.SetToolTip(section, "Set 0 for all sections or choose a section from 1 to 36.");
            Add(layout, 0, "Search area", mode);
            Add(layout, 1, "Download layer", layer);
            Add(layout, 2, "Township / range", township);
            Add(layout, 3, "Section (0 = all)", section);
            var note = new Label { AutoSize = true, Text = "BLM Cadastral National Spatial Data Infrastructure",
                ForeColor = DesktopTheme.SecondaryText };
            layout.Controls.Add(note, 1, 4);
            var accept = new Button { Text = "Continue", AutoSize = true };
            accept.Click += (_, _) =>
            {
                if (Scope != "Township" || TownshipQuery.Length > 0)
                    DialogResult = DialogResult.OK;
                else
                    township.Focus();
            };
            AddButtons(this, layout, 5, accept);
            Controls.Add(layout);
            void UpdateMode()
            {
                township.Enabled = Scope == "Township";
                section.Enabled = township.Enabled && Layer != PlssLayer.Township;
            }
            mode.SelectedIndexChanged += (_, _) => UpdateMode();
            layer.SelectedIndexChanged += (_, _) => UpdateMode();
            UpdateMode();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                hints.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class MapResultsForm : Form
    {
        private readonly ListBox options = new() { Dock = DockStyle.Fill, HorizontalScrollbar = true };
        public int SelectedIndex => options.SelectedIndex;

        public MapResultsForm(string caption, string[] labels)
        {
            Text = caption;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new(730, 340);
            Font = DesktopTheme.UiFont;
            var layout = FormLayout();
            layout.RowCount = 2;
            layout.RowStyles.Add(new(SizeType.Percent, 100));
            layout.RowStyles.Add(new(SizeType.AutoSize));
            options.Items.AddRange(labels);
            options.SelectedIndex = 0;
            layout.Controls.Add(options, 0, 0);
            layout.SetColumnSpan(options, 2);
            var accept = new Button { Text = "Use selection", DialogResult = DialogResult.OK, AutoSize = true };
            options.DoubleClick += (_, _) => { if (SelectedIndex >= 0) DialogResult = DialogResult.OK; };
            AddButtons(this, layout, 1, accept);
            Controls.Add(layout);
        }
    }

    private static TableLayoutPanel FormLayout()
    {
        var layout = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, Padding = new Padding(12) };
        layout.ColumnStyles.Add(new(SizeType.Absolute, 136));
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        return layout;
    }

    private static void Add(TableLayoutPanel panel, int row, string prompt, Control value)
    {
        panel.Controls.Add(new Label { Text = prompt, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        panel.Controls.Add(value, 1, row);
    }

    private static void AddButtons(Form form, TableLayoutPanel panel, int row, Button accept)
    {
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([accept, cancel]);
        panel.Controls.Add(buttons, 1, row);
        form.AcceptButton = accept;
        form.CancelButton = cancel;
    }
}
