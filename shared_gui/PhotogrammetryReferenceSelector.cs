using System.Globalization;
using System.Text.Json;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed record PhotogrammetryCrsOption(int? Epsg, string Name, bool IsGeographic = false, LinearUnit? NativeHorizontalUnit = null)
{
    // WGS 84 and NAD83(2011) listings mark foot grids by suffix, except the named Iowa and Kansas regional systems.
    // The selector verifies native axes from the resolved EPSG definition on Apply.
    internal static PhotogrammetryCrsOption FromProjectedCatalog(int epsg, string name)
    {
        LinearUnit unit = name.EndsWith("(ft)", StringComparison.OrdinalIgnoreCase) ? LinearUnit.InternationalFoot
            : name.EndsWith("(ftUS)", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("NAD83(2011) / IaRCS zone ", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("NAD83(2011) / KS RCS zone ", StringComparison.OrdinalIgnoreCase)
                ? LinearUnit.UsSurveyFoot : LinearUnit.Meter;
        return new(epsg, name, NativeHorizontalUnit: unit);
    }
}

internal sealed record PhotogrammetryReferenceSelection(int? Epsg, string CrsName, bool IsGeographic,
    LinearUnit? HorizontalUnit, LinearUnit HeightUnit, ProjectGeoid Geoid, bool HeightUnitOverride = false);

internal sealed record PhotogrammetryReferenceOptions(string Title, string Description,
    IReadOnlyList<PhotogrammetryCrsOption> CoordinateSystems, IReadOnlyList<ProjectGeoid> GeoidModels,
    int? InitialEpsg = null, ProjectGeoid InitialGeoid = ProjectGeoid.NoneEllipsoidal,
    LinearUnit InitialHeightUnit = LinearUnit.Meter, bool AllowHeightUnitSelection = true,
    Func<CancellationToken, Task<IReadOnlyList<PhotogrammetryCrsOption>>>? LoadCoordinateSystems = null,
    Func<int, CancellationToken, Task<ProjectCrs>>? DefineProjectedCrs = null, string ApplyText = "Apply",
    Func<PhotogrammetryReferenceSelection, string?>? SelectionIssue = null,
    bool MatchHeightToGrid = false, bool InitialHeightUnitOverride = false);

internal sealed class PhotogrammetryReferenceSelector : Form
{
    internal const string Geoid18UnitNote = "GEOID18 grid corrections are in metres. Studio converts heights to the declared unit after applying the grid correction.";
    private readonly PhotogrammetryReferenceOptions options;
    private readonly TextBox crsSearch = Search("Search CRS by EPSG code or name");
    private readonly TextBox geoidSearch = Search("Search height models");
    private readonly ListBox crsResults = Results("Coordinate systems");
    private readonly ListBox geoidResults = Results("Height models");
    private readonly ComboBox horizontalUnits = ChoiceList("Filter by horizontal unit");
    private readonly ComboBox heightUnits = ChoiceList("Height unit");
    private readonly CheckBox overrideHeightUnit = new() { Text = "Override project height units", AutoSize = true };
    private readonly Button changeHorizontalUnits = new() { Text = "Change XY units…", AutoSize = true };
    private readonly CheckBox favoritesOnly = new() { Text = "Favorites only", AutoSize = true };
    private readonly Label horizontalLabel = new() { AutoSize = true, ForeColor = DesktopTheme.SecondaryText };
    private readonly Label projectUnitNote = new() { AutoSize = true, ForeColor = DesktopTheme.SecondaryText, MaximumSize = new(570, 0) };
    private readonly Label geoidUnitNote = new() { AutoSize = true, ForeColor = DesktopTheme.SecondaryText, MaximumSize = new(570, 0) };
    private readonly Label selectionLabel = new() { AutoEllipsis = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label status = new() { AutoSize = true, MaximumSize = new(710, 0), ForeColor = DesktopTheme.SecondaryText };
    private readonly Button apply = new() { Enabled = false, AutoSize = true };
    private readonly Button cancel = new() { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill, AccessibleName = "Coordinate and height reference" };
    private readonly ContextMenuStrip crsMenu = new();
    private readonly ToolStripMenuItem favorite = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly string? favoritesPath;
    private readonly bool isolatedFavorites;
    private HashSet<int> favorites = [];
    private PhotogrammetryCrsOption[] crsChoices;
    private int? preferredEpsg;
    private bool hasPreferredCrs;
    private ProjectGeoid preferredGeoid;
    private bool inferSavedHeightOverride;
    private bool loading;
    private bool applying;
    private Task? catalogLoad;

    internal PhotogrammetryReferenceSelection? Selection { get; private set; }

    internal PhotogrammetryReferenceSelector(PhotogrammetryReferenceOptions options, string? favoritesPath = null)
    {
        this.options = options;
        this.favoritesPath = favoritesPath ?? DefaultFavoritesPath();
        isolatedFavorites = favoritesPath is not null;
        crsChoices = [.. options.CoordinateSystems];
        preferredEpsg = options.InitialEpsg;
        hasPreferredCrs = preferredEpsg.HasValue || crsChoices.Any(choice => choice.Epsg is null);
        preferredGeoid = options.InitialGeoid;
        inferSavedHeightOverride = options.MatchHeightToGrid && options.InitialEpsg.HasValue && !options.InitialHeightUnitOverride;

        Text = options.Title;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new(780, 520);
        MinimumSize = new(650, 440);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = DesktopTheme.UiFont;
        ForeColor = DesktopTheme.TextColor;
        BackColor = Color.White;
        apply.Text = options.ApplyText;
        PhotoUnits.AddUnits(heightUnits);
        heightUnits.SelectedIndex = (int)options.InitialHeightUnit;
        overrideHeightUnit.Checked = options.InitialHeightUnitOverride;
        heightUnits.Enabled = options.AllowHeightUnitSelection;
        PopulateHorizontalUnits();
        LoadFavorites();

        var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 5, Dock = DockStyle.Fill, Padding = new(12) };
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.Absolute, 27));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        if (!string.IsNullOrWhiteSpace(options.Description))
            layout.Controls.Add(new Label { Text = options.Description, AutoSize = true, MaximumSize = new(710, 0) }, 0, 0);
        tabs.TabPages.AddRange([BuildCrsPage(), BuildGeoidPage()]);
        layout.Controls.Add(tabs, 0, 1);
        layout.Controls.Add(selectionLabel, 0, 2);
        layout.Controls.Add(status, 0, 3);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.AddRange([cancel, apply]);
        layout.Controls.Add(buttons, 0, 4);
        Controls.Add(layout);
        AcceptButton = apply;
        CancelButton = cancel;

        crsMenu.Items.Add(favorite);
        crsResults.ContextMenuStrip = crsMenu;
        crsResults.MouseDown += (_, args) =>
        {
            if (args.Button == MouseButtons.Right)
                crsResults.SelectedIndex = crsResults.IndexFromPoint(args.Location);
        };
        crsMenu.Opening += (_, args) =>
        {
            args.Cancel = crsResults.SelectedItem is not CrsRow { Option.Epsg: int };
            if (crsResults.SelectedItem is CrsRow { Option.Epsg: int epsg })
                favorite.Text = favorites.Contains(epsg) ? "Remove from favorites" : "Add to favorites";
        };
        favorite.Click += (_, _) => ToggleFavorite();
        crsSearch.TextChanged += (_, _) => FilterCrs();
        horizontalUnits.SelectedIndexChanged += (_, _) => FilterCrs();
        favoritesOnly.CheckedChanged += (_, _) => FilterCrs();
        crsResults.SelectedIndexChanged += (_, _) => UpdateSelection();
        geoidSearch.TextChanged += (_, _) => FilterGeoids();
        geoidResults.SelectedIndexChanged += (_, _) => UpdateSelection();
        heightUnits.SelectedIndexChanged += (_, _) => UpdateSelection();
        overrideHeightUnit.CheckedChanged += (_, _) => UpdateSelection();
        changeHorizontalUnits.Click += async (_, _) => await ChangeProjectGridUnitsAsync();
        Shown += async (_, _) => await (catalogLoad ??= LoadCatalogAsync());
        apply.Click += async (_, _) => await ApplyAsync();
        FormClosing += (_, _) => lifetime.Cancel();
        FilterCrs();
        FilterGeoids();
    }

    internal bool RunSelectionSmoke(IWin32Window owner, int epsg, LinearUnit? heightUnit, ProjectGeoid? geoid = null,
        LinearUnit? horizontalUnit = null, bool verifyFavorites = false, bool useGridUnits = false, int? previousEpsg = null,
        LinearUnit? changeHorizontalUnitsTo = null)
    {
        if (verifyFavorites && !isolatedFavorites)
            throw new InvalidOperationException("The favorite smoke requires a private settings path.");
        Shown += async (_, _) =>
        {
            await (catalogLoad ??= LoadCatalogAsync());
            if (previousEpsg is int previous)
                crsSearch.Text = $"EPSG:{previous}";
            if (horizontalUnit is { } unit)
                horizontalUnits.SelectedItem = horizontalUnits.Items.OfType<UnitFilter>().Single(choice => choice.Unit == unit);
            crsSearch.Text = $"EPSG:{epsg}";
            if (useGridUnits)
                overrideHeightUnit.Checked = false;
            if (heightUnit is { } manual)
            {
                overrideHeightUnit.Checked = options.MatchHeightToGrid;
                heightUnits.SelectedIndex = (int)manual;
            }
            if (geoid is { } model)
                geoidResults.SelectedItem = geoidResults.Items.OfType<GeoidRow>().SingleOrDefault(row => row.Geoid == model);
            int? expectedEpsg = changeHorizontalUnitsTo is { } requested ? await ChangeProjectGridUnitsAsync(requested) : epsg;
            bool heightEditorMatchesPolicy = !options.MatchHeightToGrid || heightUnits.Enabled == overrideHeightUnit.Checked;
            if (options.MatchHeightToGrid && crsResults.SelectedItem is CrsRow { Option.NativeHorizontalUnit: { } native })
                heightEditorMatchesPolicy &= heightUnits.Items[(int)native] is string nativeLabel &&
                    horizontalLabel.Text.Contains(nativeLabel, StringComparison.Ordinal) &&
                    (overrideHeightUnit.Checked || heightUnits.SelectedIndex == (int)native);
            if (options.MatchHeightToGrid && geoidResults.SelectedItem is GeoidRow { Geoid: ProjectGeoid.Geoid18Navd88 })
                heightEditorMatchesPolicy &= heightUnits.SelectedItem is string outputUnit &&
                    geoidUnitNote.Text.Contains("in metres", StringComparison.Ordinal) &&
                    geoidUnitNote.Text.Contains(outputUnit, StringComparison.Ordinal);
            if (expectedEpsg is not null && (crsResults.SelectedItem as CrsRow)?.Option.Epsg == expectedEpsg && heightEditorMatchesPolicy &&
                (!verifyFavorites || CheckFavoriteSmoke(expectedEpsg.Value)))
                await ApplyAsync();
            if (Selection is not null)
                return;
            Console.Error.WriteLine(status.Text);
            DialogResult = DialogResult.Cancel;
        };
        return ShowDialog(owner) == DialogResult.OK;
    }

    private bool CheckFavoriteSmoke(int epsg)
    {
        try
        {
            bool prior = favorites.Contains(epsg);
            if (!ClickFavoriteMenu())
                return false;
            bool toggled = ReadFavorites(favoritesPath!).Contains(epsg) != prior;
            return ClickFavoriteMenu() && toggled && ReadFavorites(favoritesPath!).Contains(epsg) == prior;
        }
        catch (Exception error) when (IsReferenceError(error))
        {
            status.Text = error.Message;
            return false;
        }

        bool ClickFavoriteMenu()
        {
            var anchor = crsResults.GetItemRectangle(crsResults.SelectedIndex);
            crsMenu.Show(crsResults, anchor.Location);
            if (!crsMenu.Visible)
                return false;
            favorite.PerformClick();
            crsMenu.Close();
            return true;
        }
    }

    private TabPage BuildCrsPage()
    {
        var page = new TabPage("CRS");
        var grid = PageGrid(options.MatchHeightToGrid ? 7 : 5);
        grid.RowStyles.Add(new(SizeType.AutoSize));
        grid.RowStyles.Add(new(SizeType.AutoSize));
        grid.RowStyles.Add(new(SizeType.Percent, 100));
        grid.RowStyles.Add(new(SizeType.AutoSize));
        grid.RowStyles.Add(new(SizeType.AutoSize));
        grid.Controls.Add(crsSearch, 0, 0);
        var filters = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = Padding.Empty };
        filters.Controls.Add(new Label { Text = "Horizontal units", AutoSize = true, Margin = new(0, 7, 7, 0) });
        horizontalUnits.Dock = DockStyle.None;
        horizontalUnits.Width = 174;
        filters.Controls.Add(horizontalUnits);
        filters.Controls.Add(favoritesOnly);
        grid.Controls.Add(filters, 0, 1);
        grid.Controls.Add(crsResults, 0, 2);
        if (options.MatchHeightToGrid)
        {
            var nativeUnits = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
            horizontalLabel.Margin = new(0, 7, 7, 0);
            nativeUnits.Controls.AddRange([horizontalLabel, changeHorizontalUnits]);
            grid.Controls.Add(nativeUnits, 0, 3);
            grid.Controls.Add(BuildHeightUnitRow(), 0, 4);
            grid.Controls.Add(projectUnitNote, 0, 5);
            grid.RowStyles.Add(new(SizeType.AutoSize));
            grid.RowStyles.Add(new(SizeType.AutoSize));
        }
        else
            grid.Controls.Add(horizontalLabel, 0, 3);
        grid.Controls.Add(new Label { Text = "Right-click a coordinate system to add or remove a favorite.", AutoSize = true,
            ForeColor = DesktopTheme.SecondaryText }, 0, grid.RowCount - 1);
        page.Controls.Add(grid);
        return page;
    }

    private TabPage BuildGeoidPage()
    {
        var page = new TabPage("Geoid");
        var grid = PageGrid(4);
        grid.RowStyles.Add(new(SizeType.AutoSize));
        grid.RowStyles.Add(new(SizeType.Percent, 100));
        grid.RowStyles.Add(new(SizeType.AutoSize));
        grid.RowStyles.Add(new(SizeType.AutoSize));
        grid.Controls.Add(geoidSearch, 0, 0);
        grid.Controls.Add(geoidResults, 0, 1);
        grid.Controls.Add(options.MatchHeightToGrid
            ? new Label { Text = "Project height units are set on the CRS tab.", AutoSize = true, ForeColor = DesktopTheme.SecondaryText }
            : BuildHeightUnitRow(), 0, 2);
        grid.Controls.Add(geoidUnitNote, 0, 3);
        page.Controls.Add(grid);
        return page;
    }

    private FlowLayoutPanel BuildHeightUnitRow()
    {
        var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        row.Controls.Add(new Label { Text = options.MatchHeightToGrid ? "Project height units" : "Height units", AutoSize = true,
            Margin = new(0, 7, 7, 0) });
        heightUnits.Width = 174;
        row.Controls.Add(heightUnits);
        if (options.MatchHeightToGrid)
            row.Controls.Add(overrideHeightUnit);
        return row;
    }

    private void PopulateHorizontalUnits()
    {
        var previous = horizontalUnits.SelectedItem as UnitFilter;
        horizontalUnits.Items.Clear();
        var degrees = new UnitFilter("Degrees (geographic)", Geographic: true);
        if (options.LoadCoordinateSystems is null && crsChoices.All(choice => choice.IsGeographic))
        {
            horizontalUnits.Items.Add(degrees);
            horizontalUnits.SelectedIndex = 0;
            horizontalUnits.Enabled = false;
            return;
        }
        horizontalUnits.Items.AddRange([new UnitFilter("Any native unit"), new UnitFilter("Metres (m)", LinearUnit.Meter),
            new UnitFilter("US survey feet (ftUS)", LinearUnit.UsSurveyFoot),
            new UnitFilter("International feet (ft)", LinearUnit.InternationalFoot)]);
        if (crsChoices.Any(choice => choice.IsGeographic))
            horizontalUnits.Items.Add(degrees);
        horizontalUnits.SelectedItem = previous;
        if (horizontalUnits.SelectedIndex < 0)
            horizontalUnits.SelectedIndex = 0;
    }

    private async Task LoadCatalogAsync()
    {
        if (options.LoadCoordinateSystems is not { } load)
            return;
        loading = true;
        status.Text = "Reading the local EPSG registry…";
        UpdateSelection();
        try
        {
            var loaded = await load(lifetime.Token);
            if (IsDisposed || lifetime.IsCancellationRequested)
                return;
            var choices = options.CoordinateSystems.Concat(loaded).DistinctBy(choice => choice.Epsg).ToArray();
            if (inferSavedHeightOverride && options.InitialEpsg is int initial &&
                choices.Any(choice => choice.Epsg == initial) && options.DefineProjectedCrs is { } define)
            {
                var definition = await define(initial, lifetime.Token);
                if (IsDisposed || lifetime.IsCancellationRequested)
                    return;
                choices = WithResolvedHorizontalUnit(choices, definition);
            }
            crsChoices = choices;
            PopulateHorizontalUnits();
            FilterCrs();
            status.Text = "";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsReferenceError(error))
        {
            if (!IsDisposed)
                status.Text = error.Message;
        }
        finally
        {
            loading = false;
            if (!IsDisposed)
                UpdateSelection();
        }
    }

    private void FilterCrs()
    {
        if (crsResults.SelectedItem is CrsRow old)
        {
            preferredEpsg = old.Option.Epsg;
            hasPreferredCrs = true;
        }
        string query = crsSearch.Text.Replace("EPSG:", "", StringComparison.OrdinalIgnoreCase).Trim();
        var unit = horizontalUnits.SelectedItem as UnitFilter;
        var matches = crsChoices.Where(choice =>
            (unit is null || (unit.Geographic ? choice.IsGeographic :
                unit.Unit is null || !choice.IsGeographic && choice.NativeHorizontalUnit == unit.Unit))
            && (!favoritesOnly.Checked || choice.Epsg is int epsg && favorites.Contains(epsg))
            && Matches(query, $"{choice.Epsg?.ToString(CultureInfo.InvariantCulture)} {choice.Name}"))
            .Select(choice => new CrsRow(choice, choice.Epsg is int epsg && favorites.Contains(epsg)))
            .OrderByDescending(row => row.IsFavorite).ThenBy(row => row.Option.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        crsResults.BeginUpdate();
        crsResults.Items.Clear();
        crsResults.Items.AddRange(matches);
        CrsRow? exact = int.TryParse(query, NumberStyles.None, CultureInfo.InvariantCulture, out int code)
            ? matches.FirstOrDefault(row => row.Option.Epsg == code) : null;
        crsResults.SelectedItem = exact ?? (hasPreferredCrs
            ? matches.FirstOrDefault(row => row.Option.Epsg == preferredEpsg) : null);
        if (crsResults.SelectedIndex < 0 && query.Length != 0 && matches.Length == 1)
            crsResults.SelectedIndex = 0;
        crsResults.EndUpdate();
        UpdateSelection();
    }

    private void FilterGeoids()
    {
        if (geoidResults.SelectedItem is GeoidRow previous)
            preferredGeoid = previous.Geoid;
        var matches = options.GeoidModels.Distinct().Select(geoid => new GeoidRow(geoid, GeoidName(geoid)))
            .Where(row => Matches(geoidSearch.Text, row.Name)).ToArray();
        geoidResults.BeginUpdate();
        geoidResults.Items.Clear();
        geoidResults.Items.AddRange(matches);
        geoidResults.SelectedItem = matches.FirstOrDefault(row => row.Geoid == preferredGeoid) ?? matches.FirstOrDefault();
        geoidResults.EndUpdate();
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var crs = (crsResults.SelectedItem as CrsRow)?.Option;
        if (options.MatchHeightToGrid)
        {
            if (inferSavedHeightOverride && crs?.Epsg is int epsg && epsg == options.InitialEpsg &&
                crs.NativeHorizontalUnit is { } initialUnit)
            {
                inferSavedHeightOverride = false;
                if (initialUnit != options.InitialHeightUnit)
                {
                    overrideHeightUnit.Checked = true;
                    heightUnits.SelectedIndex = (int)options.InitialHeightUnit;
                }
            }
            heightUnits.Enabled = options.AllowHeightUnitSelection && overrideHeightUnit.Checked;
            if (!overrideHeightUnit.Checked)
            {
                int automatic = crs?.NativeHorizontalUnit is { } unit ? (int)unit : -1;
                if (heightUnits.SelectedIndex != automatic)
                    heightUnits.SelectedIndex = automatic;
            }
        }
        if (crs is not null)
            horizontalLabel.Text = crs.IsGeographic ? "Horizontal coordinates use degrees."
                : crs.NativeHorizontalUnit is { } unit
                    ? $"Native horizontal units · {heightUnits.Items[(int)unit]}"
                    : "The selected EPSG definition supplies the native horizontal units.";
        else
            horizontalLabel.Text = crsResults.Items.Count == 0 ? "No matching coordinate systems." : "Select a coordinate system.";
        apply.Enabled = !loading && !applying && crs is not null && geoidResults.SelectedItem is GeoidRow &&
            (!options.MatchHeightToGrid || crs.NativeHorizontalUnit is not null && heightUnits.SelectedIndex >= 0);
        changeHorizontalUnits.Enabled = options.MatchHeightToGrid && !loading && !applying && crs is
            { Epsg: not null, IsGeographic: false, NativeHorizontalUnit: not null };
        if (crs is not null && geoidResults.SelectedItem is GeoidRow selectedGeoid)
        {
            string unitPolicy = !options.MatchHeightToGrid ? "" : overrideHeightUnit.Checked ? " (height override)" : " (matches grid)";
            selectionLabel.Text = $"{crs.Name}   ·   {selectedGeoid.Name}   ·   {heightUnits.SelectedItem}{unitPolicy}";
        }
        else
            selectionLabel.Text = "";
        bool usesGeoid18 = geoidResults.SelectedItem is GeoidRow { Geoid: ProjectGeoid.Geoid18Navd88 };
        string? outputHeightUnit = heightUnits.SelectedItem as string;
        string projectConversion = usesGeoid18 && outputHeightUnit is not null
            ? $"GEOID18 grid corrections are in metres. NAVD88 project heights are delivered in {outputHeightUnit}." : "";
        if (options.MatchHeightToGrid)
        {
            string mixed = crs?.NativeHorizontalUnit is { } xy && heightUnits.SelectedIndex >= 0 && heightUnits.SelectedIndex != (int)xy
                ? $"Height override active · XY uses {heightUnits.Items[(int)xy]}. Z uses {outputHeightUnit}." : "";
            projectUnitNote.Text = mixed.Length == 0 ? projectConversion : projectConversion.Length == 0 ? mixed : $"{mixed}\n{projectConversion}";
            projectUnitNote.Visible = projectUnitNote.Text.Length > 0;
        }
        geoidUnitNote.Text = usesGeoid18
            ? options.MatchHeightToGrid ? (projectConversion.Length == 0 ? Geoid18UnitNote : projectConversion)
                : "GEOID18 grid corrections are in metres. Declare the units of the source heights separately."
            : "";
    }

    private static PhotogrammetryCrsOption[] WithResolvedHorizontalUnit(PhotogrammetryCrsOption[] choices, ProjectCrs definition) => choices
        .Select(choice => choice.Epsg == definition.Epsg ? choice with { NativeHorizontalUnit = definition.NativeUnit } : choice).ToArray();

    private async Task<int?> ChangeProjectGridUnitsAsync(LinearUnit? smokeUnit = null)
    {
        if (!changeHorizontalUnits.Enabled || crsResults.SelectedItem is not CrsRow
            { Option: { Epsg: int epsg, NativeHorizontalUnit: { } unit } current })
            return null;
        applying = true;
        tabs.Enabled = false;
        UpdateSelection();
        status.Text = "Checking for registered EPSG grids with the same projection…";
        try
        {
            var candidates = await PhotogrammetryGridUnitDialog.VerifyAlternativesAsync(epsg, current.Name, unit, crsChoices, lifetime.Token);
            if (IsDisposed || lifetime.IsCancellationRequested)
                return null;
            if (candidates.Length == 0)
            {
                status.Text = "No verified EPSG variant in another unit is available for this grid.";
                return null;
            }
            status.Text = "";
            using var dialog = new PhotogrammetryGridUnitDialog(new(epsg, current.Name, unit), candidates);
            bool accepted = smokeUnit is { } requested ? dialog.RunSelectionSmoke(this, requested) : dialog.ShowDialog(this) == DialogResult.OK;
            if (!accepted)
                return null;
            var selected = dialog.Selection;
            crsChoices = WithResolvedHorizontalUnit(crsChoices, selected);
            if (horizontalUnits.SelectedItem is UnitFilter { Unit: { } filter } && filter != selected.NativeUnit)
                horizontalUnits.SelectedIndex = 0;
            if (favoritesOnly.Checked && !favorites.Contains(selected.Epsg))
                favoritesOnly.Checked = false;
            crsSearch.Text = $"EPSG:{selected.Epsg}";
            return selected.Epsg;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error) when (IsReferenceError(error))
        {
            status.Text = error.Message;
            return null;
        }
        finally
        {
            applying = false;
            if (!IsDisposed)
            {
                tabs.Enabled = true;
                UpdateSelection();
            }
        }
    }

    private async Task ApplyAsync()
    {
        if (!apply.Enabled || crsResults.SelectedItem is not CrsRow item || geoidResults.SelectedItem is not GeoidRow model)
            return;
        applying = true;
        tabs.Enabled = false;
        UpdateSelection();
        try
        {
            var token = lifetime.Token;
            var choice = item.Option;
            var nativeUnit = choice.NativeHorizontalUnit;
            string name = choice.Name;
            if (!choice.IsGeographic && choice.Epsg is int epsg && options.DefineProjectedCrs is { } define)
            {
                status.Text = "Verifying the projected coordinate system…";
                var definition = await define(epsg, token);
                token.ThrowIfCancellationRequested();
                if (definition.Epsg != epsg)
                    throw new InvalidDataException("The selected EPSG code did not match its resolved definition.");
                if (options.MatchHeightToGrid && nativeUnit != definition.NativeUnit)
                {
                    crsChoices = WithResolvedHorizontalUnit(crsChoices, definition);
                    FilterCrs();
                    status.Text = "The verified grid uses different units than the catalog preview. Review the units and apply again.";
                    return;
                }
                if (horizontalUnits.SelectedItem is UnitFilter { Unit: LinearUnit requested } && requested != definition.NativeUnit)
                    throw new InvalidDataException($"EPSG:{epsg} defines {PhotoUnits.UnitLabel(definition.NativeUnit)}. Choose the variant with the required units.");
                nativeUnit = definition.NativeUnit;
                name = definition.Name;
            }
            bool manualHeight = options.MatchHeightToGrid && overrideHeightUnit.Checked;
            var heightUnit = options.MatchHeightToGrid && !manualHeight
                ? nativeUnit ?? throw new InvalidDataException("The native grid units could not be verified.")
                : (LinearUnit)heightUnits.SelectedIndex;
            var selection = new PhotogrammetryReferenceSelection(choice.Epsg, name, choice.IsGeographic, nativeUnit,
                heightUnit, model.Geoid, manualHeight);
            if (options.SelectionIssue?.Invoke(selection) is string issue)
            {
                status.Text = issue;
                return;
            }
            Selection = selection;
            DialogResult = DialogResult.OK;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsReferenceError(error))
        {
            if (!IsDisposed)
                status.Text = error.Message;
        }
        finally
        {
            applying = false;
            if (!IsDisposed)
            {
                tabs.Enabled = true;
                UpdateSelection();
            }
        }
    }

    private void LoadFavorites()
    {
        if (favoritesPath is null)
            return;
        try { favorites = ReadFavorites(favoritesPath); }
        catch (Exception error) when (IsReferenceError(error))
        {
            status.Text = $"Coordinate system favorites could not be loaded. {error.Message}";
        }
    }

    private void ToggleFavorite()
    {
        if (crsResults.SelectedItem is not CrsRow { Option.Epsg: int epsg })
            return;
        try
        {
            if (favoritesPath is null)
                throw new IOException("The per-user Windows settings folder is unavailable.");
            // Merge edits from another viewer that saved after this dialog was opened.
            var next = ReadFavorites(favoritesPath);
            if (favorites.Contains(epsg))
                next.Remove(epsg);
            else
                next.Add(epsg);
            SaveFavorites(favoritesPath, next);
            favorites = next;
            FilterCrs();
            status.Text = "";
        }
        catch (Exception error) when (IsReferenceError(error))
        {
            status.Text = $"Coordinate system favorites could not be saved. {error.Message}";
        }
    }

    private static string? DefaultFavoritesPath()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(local) ? null : Path.Combine(local, "WYLAS", "GNSS Suite", "crs-favorites-v1.json");
    }

    private static HashSet<int> ReadFavorites(string path)
    {
        if (!File.Exists(path))
            return [];
        using var input = File.OpenRead(path);
        return (JsonSerializer.Deserialize<int[]>(input) ?? []).Where(code => code > 0).ToHashSet();
    }

    private static void SaveFavorites(string path, HashSet<int> favorites)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = File.Open(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, favorites.Order().ToArray());
            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    private static bool Matches(string query, string value) =>
        query.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .All(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));

    internal static string GeoidName(ProjectGeoid geoid) => geoid switch
    {
        ProjectGeoid.NoneEllipsoidal => "Ellipsoidal height (zero geoid correction)",
        ProjectGeoid.Geoid18Navd88 => "NAVD88 / GEOID18 CONUS",
        ProjectGeoid.Egm96 => "EGM96 orthometric height",
        _ => throw new ArgumentOutOfRangeException(nameof(geoid))
    };

    private static bool IsReferenceError(Exception error) => error is IOException or InvalidDataException or InvalidOperationException
        or UnauthorizedAccessException or ArgumentException or TimeoutException or System.ComponentModel.Win32Exception or JsonException;

    private static TextBox Search(string name) => new() { Dock = DockStyle.Fill, AccessibleName = name, PlaceholderText = name };
    private static ListBox Results(string name) => new() { Dock = DockStyle.Fill, AccessibleName = name, HorizontalScrollbar = true };
    private static ComboBox ChoiceList(string name) => new() { AccessibleName = name, DropDownStyle = ComboBoxStyle.DropDownList };
    private static TableLayoutPanel PageGrid(int rows) =>
        new() { ColumnCount = 1, RowCount = rows, Dock = DockStyle.Fill, Padding = new(7) };

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            lifetime.Cancel();
            lifetime.Dispose();
            crsMenu.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed record UnitFilter(string Name, LinearUnit? Unit = null, bool Geographic = false)
    {
        public override string ToString() => Name;
    }

    private sealed record GeoidRow(ProjectGeoid Geoid, string Name)
    {
        public override string ToString() => Name;
    }

    private sealed record CrsRow(PhotogrammetryCrsOption Option, bool IsFavorite)
    {
        public override string ToString() => $"{(IsFavorite ? "★  " : "")}" +
            (Option.Epsg is int epsg ? $"EPSG:{epsg.ToString(CultureInfo.InvariantCulture)}  {Option.Name}" : Option.Name);
    }
}
