using System.Globalization;
using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed class PhotogrammetryOutputReferenceDialog : Form
{
    private static readonly Choice Automatic = new(null, "Automatic local UTM", LinearUnit.Meter);
    private readonly TextBox search = new() { Dock = DockStyle.Fill, PlaceholderText = "Search by EPSG number or name" };
    private readonly ListBox results = new() { Dock = DockStyle.Fill, HorizontalScrollbar = true };
    private readonly ComboBox heightModel = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox heightUnits = new() { Width = 174, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox overrideHeightUnit = new() { Text = "Override height units", AutoSize = true };
    private readonly Button changeHorizontalUnits = new() { Text = "Change XY units…", AutoSize = true };
    private readonly Label gridUnits = new() { AutoSize = true, ForeColor = DesktopTheme.SecondaryText };
    private readonly Label status = new() { AutoSize = true, MaximumSize = new(535, 0), ForeColor = DesktopTheme.SecondaryText };
    private readonly Button apply = new() { Text = "Create project", AutoSize = true };
    private readonly Button back = new() { Text = "Back", AutoSize = true, DialogResult = DialogResult.Cancel };
    private readonly RtkIntakeCriteria criteria;
    private readonly (double Longitude, double Latitude)[] locations;
    private readonly bool geoidEligible;
    private readonly bool coordinateToolsAvailable = ProjectCoordinateTools.IsAvailable;
    private Choice[] catalog = [Automatic];
    private Task? catalogLoad;
    private bool defining;

    public PhotogrammetryOutputReference? OutputReference { get; private set; }

    public PhotogrammetryOutputReferenceDialog(RtkPhotoIntake intake)
    {
        criteria = intake.Criteria;
        locations = intake.Photos.Where(photo => photo.Included).Select(photo =>
        {
            var position = criteria.SourcePosition(photo.Metadata!)!;
            return (position.LongitudeDegrees, position.LatitudeDegrees);
        }).ToArray();
        geoidEligible = coordinateToolsAvailable && criteria.CoordinateReference == RtkPhotoCoordinateReference.Nad83_2011 &&
            criteria.CoordinateEpoch == 2010m;
        Text = "Project coordinate system";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new(710, 485);
        MinimumSize = new(665, 425);
        Font = DesktopTheme.UiFont;

        search.AccessibleName = "Find projected coordinate system";
        results.AccessibleName = "Projected output coordinate systems";
        heightModel.AccessibleName = "Output height reference";
        heightUnits.AccessibleName = "Output height units";
        heightModel.Items.Add("Ellipsoidal height");
        if (geoidEligible)
            heightModel.Items.Add("NAVD88 / GEOID18 CONUS");
        heightModel.SelectedIndex = geoidEligible ? 1 : 0;
        heightModel.Enabled = geoidEligible;
        PhotoUnits.AddUnits(heightUnits);
        heightUnits.SelectedIndex = (int)LinearUnit.Meter;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(14), ColumnCount = 2, RowCount = 9 };
        layout.ColumnStyles.Add(new(SizeType.Absolute, 142));
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        for (int row = 0; row < layout.RowCount; row++)
            layout.RowStyles.Add(row == 2 ? new(SizeType.Percent, 100) : new(SizeType.AutoSize));
        var input = new Label
        {
            Text = $"{criteria.CoordinateDescription}. Camera adjustment uses ellipsoid metres.",
            AutoSize = true, MaximumSize = new(535, 0), Padding = new(0, 2, 0, 5)
        };
        AddRow(layout, 0, "Image reference", input);
        AddRow(layout, 1, "Find projected CRS", search);
        AddRow(layout, 2, "Output grid", results);
        var horizontalSettings = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        gridUnits.Margin = new(0, 7, 7, 0);
        horizontalSettings.Controls.AddRange([gridUnits, changeHorizontalUnits]);
        AddRow(layout, 3, "Horizontal units (XY)", horizontalSettings);
        AddRow(layout, 4, "Height reference", heightModel);
        var heightSettings = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        heightSettings.Controls.AddRange([heightUnits, overrideHeightUnit]);
        AddRow(layout, 5, "Height units (Z)", heightSettings);
        var explanation = new Label
        {
            Text = !coordinateToolsAvailable
                ? "Automatic UTM and ellipsoid metres are available. A local GDAL/PROJ installation enables other delivery settings."
                : "Height units follow the selected grid unless overridden. " +
                (geoidEligible ? PhotogrammetryReferenceSelector.Geoid18UnitNote :
                "GEOID18 requires a verified NAD83(2011) epoch 2010.0 source."),
            AutoSize = true, MaximumSize = new(535, 0), ForeColor = DesktopTheme.SecondaryText
        };
        layout.Controls.Add(explanation, 1, 6);
        layout.Controls.Add(status, 1, 7);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        actions.Controls.AddRange([back, apply]);
        layout.Controls.Add(actions, 1, 8);
        Controls.Add(layout);
        AcceptButton = apply;
        CancelButton = back;

        search.TextChanged += (_, _) => Filter();
        results.SelectedIndexChanged += (_, _) => UpdateUnitControls();
        overrideHeightUnit.CheckedChanged += (_, _) => UpdateUnitControls();
        changeHorizontalUnits.Click += async (_, _) => await ChangeProjectGridUnitsAsync();
        apply.Click += async (_, _) => await ApplyAsync();
        Shown += async (_, _) => await (catalogLoad ??= LoadCatalogAsync());
        FormClosing += (_, args) => { if (defining) args.Cancel = true; };
        Filter();
    }

    internal bool RunSelectionSmoke(IWin32Window owner, int epsg, LinearUnit? heightUnit)
    {
        Shown += async (_, _) =>
        {
            await (catalogLoad ??= LoadCatalogAsync());
            search.Text = $"EPSG:{epsg}";
            if (results.SelectedItem is not Choice choice || choice.Epsg != epsg || heightModel.SelectedIndex != 1)
            {
                DialogResult = DialogResult.Cancel;
                return;
            }
            if (heightUnit is { } explicitUnit)
            {
                overrideHeightUnit.Checked = true;
                heightUnits.SelectedIndex = (int)explicitUnit;
            }
            else if (heightUnits.Enabled || heightUnits.SelectedIndex != (int)choice.NativeUnit)
            {
                DialogResult = DialogResult.Cancel;
                return;
            }
            await ApplyAsync();
            if (DialogResult != DialogResult.OK)
            {
                Console.Error.WriteLine(status.Text);
                DialogResult = DialogResult.Cancel;
            }
        };
        return ShowDialog(owner) == DialogResult.OK;
    }

    private async Task LoadCatalogAsync()
    {
        if (!coordinateToolsAvailable)
            return;
        status.Text = "Reading the local EPSG registry…";
        try
        {
            string datumPrefix = criteria.CoordinateReference == RtkPhotoCoordinateReference.Nad83_2011 ? "NAD83(2011) /" : "WGS 84 /";
            var choices = await ProjectCoordinateTools.CatalogAsync();
            if (IsDisposed)
                return;
            catalog = [Automatic, .. choices.Where(row => row.Name.StartsWith(datumPrefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
                .Select(row => new Choice(row.Epsg, row.Name, PhotogrammetryCrsOption.FromProjectedCatalog(row.Epsg, row.Name).NativeHorizontalUnit!.Value))];
            Filter();
            status.Text = "";
        }
        catch (Exception error) when (IsCoordinateError(error))
        {
            if (!IsDisposed)
                status.Text = error.Message;
        }
    }

    private void Filter()
    {
        int? selectedEpsg = (results.SelectedItem as Choice)?.Epsg;
        string[] terms = search.Text.Replace("EPSG:", "", StringComparison.OrdinalIgnoreCase).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var matches = catalog.Where(choice => terms.All(term => choice.ToString().Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
        results.BeginUpdate();
        results.Items.Clear();
        results.Items.AddRange(matches);
        results.SelectedItem = matches.FirstOrDefault(choice => choice.Epsg == selectedEpsg) ?? matches.FirstOrDefault();
        results.EndUpdate();
        UpdateUnitControls();
    }

    private void UpdateUnitControls()
    {
        var choice = results.SelectedItem as Choice;
        gridUnits.Text = choice is null ? "Select an output grid." : $"{heightUnits.Items[(int)choice.NativeUnit]} (native grid)";
        if (!overrideHeightUnit.Checked && choice is not null)
            heightUnits.SelectedIndex = (int)choice.NativeUnit;
        apply.Enabled = !defining && choice is not null;
        changeHorizontalUnits.Enabled = !defining && coordinateToolsAvailable && choice?.Epsg is not null;
        overrideHeightUnit.Enabled = !defining && coordinateToolsAvailable && choice is not null;
        heightUnits.Enabled = overrideHeightUnit.Enabled && overrideHeightUnit.Checked;
    }

    private async Task ChangeProjectGridUnitsAsync()
    {
        if (!changeHorizontalUnits.Enabled || results.SelectedItem is not Choice { Epsg: int epsg } current)
            return;
        defining = true;
        back.Enabled = search.Enabled = results.Enabled = heightModel.Enabled = false;
        status.Text = "Checking for registered EPSG grids with the same projection…";
        UpdateUnitControls();
        try
        {
            var candidates = await PhotogrammetryGridUnitDialog.VerifyAlternativesAsync(epsg, current.Name, current.NativeUnit,
                catalog.Select(choice => new PhotogrammetryCrsOption(choice.Epsg, choice.Name, NativeHorizontalUnit: choice.NativeUnit)), CancellationToken.None);
            if (candidates.Length == 0)
            {
                status.Text = "No verified EPSG variant in another unit is available for this grid.";
                return;
            }
            status.Text = "";
            using var dialog = new PhotogrammetryGridUnitDialog(new(epsg, current.Name, current.NativeUnit), candidates);
            if (dialog.ShowDialog(this) == DialogResult.OK)
                search.Text = $"EPSG:{dialog.Selection.Epsg}";
        }
        catch (Exception error) when (IsCoordinateError(error))
        {
            status.Text = error.Message;
        }
        finally
        {
            defining = false;
            back.Enabled = search.Enabled = results.Enabled = true;
            heightModel.Enabled = geoidEligible;
            UpdateUnitControls();
        }
    }

    private async Task ApplyAsync()
    {
        if (defining || results.SelectedItem is not Choice choice)
            return;
        defining = true;
        back.Enabled = search.Enabled = results.Enabled = heightModel.Enabled = false;
        UpdateUnitControls();
        try
        {
            var nativeUnit = choice.NativeUnit;
            if (choice.Epsg is int epsg)
            {
                status.Text = "Verifying the projected coordinate system…";
                var definition = await ProjectCoordinateTools.DefinePhotogrammetryOutputAsync(epsg, criteria.CoordinateCrs, locations, CancellationToken.None);
                nativeUnit = definition.NativeUnit;
            }
            var outputUnit = overrideHeightUnit.Checked ? (LinearUnit)heightUnits.SelectedIndex : nativeUnit;
            OutputReference = coordinateToolsAvailable ? new(choice.Epsg, outputUnit,
                heightModel.SelectedIndex == 1 ? ProjectGeoid.Geoid18Navd88 : ProjectGeoid.NoneEllipsoidal,
                HeightUnitOverride: overrideHeightUnit.Checked) : null;
            defining = false;
            DialogResult = DialogResult.OK;
        }
        catch (Exception error) when (IsCoordinateError(error))
        {
            status.Text = error.Message;
        }
        finally
        {
            defining = false;
            back.Enabled = search.Enabled = results.Enabled = true;
            heightModel.Enabled = geoidEligible;
            UpdateUnitControls();
        }
    }

    private static bool IsCoordinateError(Exception error) => error is IOException or InvalidDataException or InvalidOperationException or
        UnauthorizedAccessException or ArgumentException or TimeoutException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException;

    private static void AddRow(TableLayoutPanel layout, int row, string caption, Control control)
    {
        layout.Controls.Add(new Label { Text = caption, AutoSize = true, Anchor = AnchorStyles.Top | AnchorStyles.Left, Padding = new(0, 4, 0, 0) }, 0, row);
        layout.Controls.Add(control, 1, row);
    }

    private sealed record Choice(int? Epsg, string Name, LinearUnit NativeUnit)
    {
        public override string ToString() => Epsg is int epsg ? $"EPSG:{epsg.ToString(CultureInfo.InvariantCulture)}  {Name}" : Name;
    }
}
