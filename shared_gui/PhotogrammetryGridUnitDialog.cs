using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed class PhotogrammetryGridUnitDialog : Form
{
    private readonly ComboBox alternatives = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill,
        AccessibleName = "Verified EPSG grid units" };

    internal ProjectCrs Selection => ((UnitOption)alternatives.SelectedItem!).Grid;

    internal PhotogrammetryGridUnitDialog(ProjectCrs current, IReadOnlyList<ProjectCrs> candidates)
    {
        Text = "Change project horizontal units";
        Font = DesktopTheme.UiFont;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimumSize = new(490, 190);
        MaximizeBox = MinimizeBox = false;
        var rows = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 4, Padding = new(12) };
        rows.Controls.Add(new Label { Text = $"Current grid · {new UnitOption(current)}", AutoSize = true }, 0, 0);
        alternatives.Items.AddRange(candidates.Select(candidate => new UnitOption(candidate)).ToArray());
        alternatives.SelectedIndex = 0;
        rows.Controls.Add(alternatives, 0, 1);
        rows.Controls.Add(new Label { Text = "Studio saves the selected EPSG variant with its native XY units.", AutoSize = true,
            ForeColor = DesktopTheme.SecondaryText }, 0, 2);
        var apply = new Button { Text = "Use selected units", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        actions.Controls.AddRange([cancel, apply]);
        rows.Controls.Add(actions, 0, 3);
        Controls.Add(rows);
        AcceptButton = apply;
        CancelButton = cancel;
    }

    internal bool RunSelectionSmoke(IWin32Window owner, LinearUnit unit)
    {
        Shown += (_, _) =>
        {
            alternatives.SelectedItem = alternatives.Items.OfType<UnitOption>().SingleOrDefault(option => option.Grid.NativeUnit == unit);
            DialogResult = alternatives.SelectedIndex >= 0 ? DialogResult.OK : DialogResult.Cancel;
        };
        return ShowDialog(owner) == DialogResult.OK;
    }

    internal static async Task<ProjectCrs[]> VerifyAlternativesAsync(int currentEpsg, string currentName, LinearUnit currentUnit,
        IEnumerable<PhotogrammetryCrsOption> catalog, CancellationToken token)
    {
        string gridName = WithoutUnitSuffix(currentName);
        var verified = new List<ProjectCrs>();
        foreach (var candidate in catalog)
        {
            if (candidate.Epsg is not int code || code == currentEpsg || candidate.NativeHorizontalUnit is not { } unit || unit == currentUnit ||
                !WithoutUnitSuffix(candidate.Name).Equals(gridName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (await ProjectCoordinateTools.VerifyPhotogrammetryGridUnitVariantAsync(currentEpsg, code, unit, token) is { } grid)
                verified.Add(grid);
        }
        return verified.OrderBy(grid => grid.NativeUnit).ThenBy(grid => grid.Epsg).ToArray();
    }

    private static string WithoutUnitSuffix(string name)
    {
        foreach (string suffix in new[] { " (ft)", " (ftUS)", " (m)" })
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return name[..^suffix.Length];
        return name;
    }

    private sealed record UnitOption(ProjectCrs Grid)
    {
        public override string ToString() => $"{Grid.NativeUnit switch
        {
            LinearUnit.Meter => "Metres (m)",
            LinearUnit.UsSurveyFoot => "US survey feet (ftUS)",
            LinearUnit.InternationalFoot => "International feet (ft)",
            _ => throw new InvalidDataException("Unsupported project grid unit.")
        }} · EPSG:{Grid.Epsg}";
    }
}
