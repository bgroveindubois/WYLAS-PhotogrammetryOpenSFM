namespace Wylas.Gnss.Desktop;

internal static class DesktopTheme
{
    public static readonly Color Navy = Color.FromArgb(23, 49, 77);
    public static readonly Color Accent = Color.FromArgb(40, 168, 158);
    public static readonly Color TextColor = Color.FromArgb(27, 48, 67);
    public static readonly Color SecondaryText = Color.FromArgb(69, 89, 108);
    public static readonly Color PanelColor = Color.FromArgb(243, 247, 250);
    public static readonly Color RuleColor = Color.FromArgb(223, 232, 239);
    public static readonly Font UiFont = new("Segoe UI", 9);
    public static readonly Font WindowTitleFont = new("Segoe UI", 13, FontStyle.Bold);
    public static readonly Font PaneTitleFont = new("Segoe UI", 11, FontStyle.Bold);

    public static Label PaneHeading(string title) => new()
    {
        Dock = DockStyle.Fill, Text = title, TextAlign = ContentAlignment.MiddleLeft, Font = PaneTitleFont, ForeColor = TextColor
    };

    public static TextBox ReadOnlyText(string name) => new()
    {
        AccessibleName = name, Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, Margin = Padding.Empty,
        ScrollBars = ScrollBars.Both, WordWrap = false, BackColor = Color.White
    };

    public static DataGridView ReadOnlyGrid(string name) => new()
    {
        AccessibleName = name, Dock = DockStyle.Fill, Margin = Padding.Empty, ReadOnly = true, RowHeadersVisible = false,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false, MultiSelect = false,
        BackgroundColor = Color.White, GridColor = RuleColor, BorderStyle = BorderStyle.FixedSingle,
        EnableHeadersVisualStyles = false, ColumnHeadersDefaultCellStyle = { BackColor = PanelColor, ForeColor = TextColor },
        DefaultCellStyle = { SelectionBackColor = Navy, SelectionForeColor = Color.White }
    };

    public static DataGridViewTextBoxColumn Column(string text, int width, bool alignRight = false) => new()
    {
        HeaderText = text, Width = width, MinimumWidth = 38, SortMode = DataGridViewColumnSortMode.NotSortable,
        DefaultCellStyle = { Alignment = alignRight ? DataGridViewContentAlignment.MiddleRight : DataGridViewContentAlignment.MiddleLeft }
    };
}
