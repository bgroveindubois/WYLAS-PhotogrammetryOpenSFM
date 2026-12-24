using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wylas.Gnss.Core.Projects;

public static partial class ProjectCoordinateTools
{
    private static readonly ProjectCrs[] Embedded =
    [
        new(6340, "NAD83(2011) / UTM zone 11N", LinearUnit.Meter),
        new(6452, "NAD83(2011) / Idaho West", LinearUnit.Meter),
        new(6453, "NAD83(2011) / Idaho West (ftUS)", LinearUnit.UsSurveyFoot),
        new(6615, "NAD83(2011) / Wyoming West", LinearUnit.Meter),
        new(6616, "NAD83(2011) / Wyoming West (ftUS)", LinearUnit.UsSurveyFoot),
        new(6617, "NAD83(2011) / Wyoming West Central", LinearUnit.Meter),
        new(6618, "NAD83(2011) / Wyoming West Central (ftUS)", LinearUnit.UsSurveyFoot)
    ];
    private sealed record Installation(string Bin, string ProjData, string GdalData);
    private static readonly Lazy<Installation?> Local = new(FindInstallation);
    public static bool IsAvailable => Local.Value is not null;
    public static string? GeospatialBinDirectory => Local.Value?.Bin;

    public static async Task<IReadOnlyList<(int Epsg, string Name)>> CatalogAsync(CancellationToken token = default)
    {
        if (Local.Value is null)
            return Embedded.Select(crs => (crs.Epsg, crs.Name)).ToArray();
        string listing = await RunAsync("projinfo.exe", ["--list-crs", "projected", "--authority", "EPSG"], [], token);
        var rows = new List<(int, string)>();
        foreach (string line in listing.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int space = line.IndexOf(' ');
            if (space > 5 && line.StartsWith("EPSG:", StringComparison.Ordinal)
                && int.TryParse(line.AsSpan(5, space - 5), NumberStyles.None, CultureInfo.InvariantCulture, out int id))
                rows.Add((id, line[(space + 1)..].Trim('"')));
        }
        return rows;
    }

    public static async Task<ProjectCrs> DefineAsync(int epsg, CancellationToken token = default)
    {
        if (epsg <= 0)
            throw new ArgumentOutOfRangeException(nameof(epsg));
        if (Local.Value is null)
            return Embedded.FirstOrDefault(crs => crs.Epsg == epsg)
                ?? throw new InvalidOperationException("Expanded EPSG selection requires a local PROJ/GDAL installation.");
        string text = await RunAsync("projinfo.exe", ["-q", "-o", "PROJJSON", $"EPSG:{epsg}"], [], token);
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        return new(epsg, root.GetProperty("name").GetString()!, ProjectedUnit(root));
    }

    public static async Task<LinearUnit> Pix4dHorizontalUnitAsync(string wkt, CancellationToken token = default)
    {
        wkt = ValidateProjectedWkt(wkt);
        string text = await RunAsync("projinfo.exe", ["-q", "-o", "PROJJSON", wkt], [], token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(text);
        return ProjectedUnit(document.RootElement);
    }

    private static LinearUnit ProjectedUnit(JsonElement root)
    {
        if (root.GetProperty("type").GetString() != "ProjectedCRS")
            throw new InvalidDataException("PNEZD workspaces require a projected coordinate system.");
        var axes = root.GetProperty("coordinate_system").GetProperty("axis");
        if (axes.GetArrayLength() != 2
            || axes.EnumerateArray().Select(axis => axis.GetProperty("direction").GetString()).ToHashSet()
                .SetEquals(["east", "north"]) == false)
            throw new InvalidDataException("This projected CRS does not have conventional east and north axes.");
        var unit = ParseUnit(axes[0].GetProperty("unit"));
        if (unit != ParseUnit(axes[1].GetProperty("unit")))
            throw new InvalidDataException("This coordinate system uses different units on its horizontal axes.");
        return unit;
    }

    public static async Task<(decimal East, decimal North)[]> TransformAsync(int from, int? to,
        IReadOnlyList<(decimal East, decimal North)> coordinates, CancellationToken token = default)
    {
        if (from <= 0 || to <= 0)
            throw new ArgumentOutOfRangeException(nameof(from));
        if (coordinates.Count == 0 || from == to)
            return coordinates.ToArray();
        var rows = coordinates.Select(row =>
            string.Create(CultureInfo.InvariantCulture, $"{row.East} {row.North}")).ToArray();
        string text = await RunAsync("gdaltransform.exe",
            ["-s_srs", $"EPSG:{from}", "-t_srs", to is null ? "OGC:CRS84" : $"EPSG:{to}",
                "-to", "ALLOW_BALLPARK=NO", "-to", "ONLY_BEST=YES"], rows, token);
        var output = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (output.Length != rows.Length)
            throw new InvalidDataException("The transformation did not return every coordinate. Check CRS area and installed datum grids.");
        return output.Select(line =>
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !decimal.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out decimal e)
                || !decimal.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out decimal n))
                throw new InvalidDataException("The coordinate transformation produced an invalid point.");
            return (e, n);
        }).ToArray();
    }

    public static async Task<(decimal[] HeightsMetres, string GridSha256)?> Egm96ToEllipsoidAsync(
        IReadOnlyList<(ProjectMapPosition Place, decimal HeightMetres)> positions, CancellationToken token = default)
    {
        if (Local.Value is not { } install || positions.Count == 0)
            return null;
        string grid = Path.Combine(install.ProjData, "us_nga_egm96_15.tif");
        if (!File.Exists(grid))
            return null;
        if (positions.Any(point => !point.Place.Valid))
            throw new InvalidDataException("Vertical transformation requires valid longitude and latitude.");
        await using var file = File.OpenRead(grid);
        string digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
        string[] input = positions.Select(item => FormattableString.Invariant(
            $"{item.Place.Longitude:G17} {item.Place.Latitude:G17} {item.HeightMetres}")).ToArray();
        string text = await RunAsync("gdaltransform.exe",
            ["-s_srs", "EPSG:4326+5773", "-t_srs", "EPSG:4979", "-to", "ALLOW_BALLPARK=NO", "-to", "ONLY_BEST=YES"],
            input, token).ConfigureAwait(false);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != input.Length)
            throw new InvalidDataException("The vertical operation did not return every height.");
        var heights = new decimal[lines.Length];
        for (int i = 0; i < heights.Length; i++)
        {
            var fields = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 3 || !double.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double lon)
                || !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double lat)
                || !decimal.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out decimal height)
                || !double.IsFinite(lon) || !double.IsFinite(lat)
                || Math.Abs(lon - positions[i].Place.Longitude) > 1e-7 || Math.Abs(lat - positions[i].Place.Latitude) > 1e-7
                || Math.Abs(height - positions[i].HeightMetres) > 150)
                throw new InvalidDataException("The result did not preserve horizontal position or returned an invalid EGM96 height.");
            heights[i] = height;
        }
        return (heights, digest);
    }

    /// <summary>Uses a documented projected Pix4D output CRS, with separately verified ellipsoidal Z in metres.</summary>
    public static async Task<FlightTagCoordinate> Pix4dEllipsoidToGeographicAsync(string wkt, double x, double y,
        double ellipsoidMetres, CancellationToken token = default)
    {
        var (lon, lat) = await TransformFlightPairAsync(ValidateProjectedWkt(wkt), "OGC:CRS84", x, y, token)
            .ConfigureAwait(false);
        var location = new FlightTagCoordinate(lon, lat, ellipsoidMetres);
        _ = location.ToEcef();
        return location;
    }

    public static Task<(double East, double North)> GeographicToPix4dAsync(string wkt, ProjectMapPosition position,
        CancellationToken token = default) =>
        TransformFlightPairAsync("OGC:CRS84", ValidateProjectedWkt(wkt), position.Longitude, position.Latitude, token);

    private static string ValidateProjectedWkt(string wkt)
    {
        wkt = wkt.Trim();
        int bracket = wkt.IndexOf('[');
        string type = bracket > 0 ? wkt[..bracket].Trim() : "";
        if (wkt.Length > 12_000 || !(type.Equals("PROJCS", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("PROJCRS", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Use the projected WKT for the verified Pix4D horizontal output.");
        return wkt;
    }

    private static async Task<(double X, double Y)> TransformFlightPairAsync(string from, string to, double x, double y,
        CancellationToken token)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
            throw new InvalidDataException("Use finite Pix4D coordinates.");
        string text = await RunAsync("gdaltransform.exe",
            ["-s_srs", from, "-t_srs", to, "-to", "ALLOW_BALLPARK=NO", "-to", "ONLY_BEST=YES"],
            [FormattableString.Invariant($"{x:G17} {y:G17}")], token).ConfigureAwait(false);
        var fields = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 3 || !double.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double lon)
            || !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double lat))
            throw new InvalidDataException("PROJ/GDAL could not map the calibrated feature to a geographic coordinate.");
        return (lon, lat);
    }

    private static LinearUnit ParseUnit(JsonElement unit)
    {
        if (unit.ValueKind == JsonValueKind.String && unit.GetString() == "metre")
            return LinearUnit.Meter;
        if (unit.ValueKind == JsonValueKind.Object && unit.TryGetProperty("conversion_factor", out var factor))
        {
            double value = factor.GetDouble();
            if (Math.Abs(value - 1200d / 3937d) < 1e-12)
                return LinearUnit.UsSurveyFoot;
            if (Math.Abs(value - 0.3048d) < 1e-12)
                return LinearUnit.InternationalFoot;
            if (Math.Abs(value - 1d) < 1e-12)
                return LinearUnit.Meter;
        }
        throw new InvalidDataException("The coordinate system does not use metres, US survey feet or international feet.");
    }

    private static Installation? FindInstallation()
    {
        string draftingRuntime = Path.Combine(AppContext.BaseDirectory, "runtime", "geospatial");
        if (Directory.Exists(draftingRuntime))
            return Inspect(Path.Combine(draftingRuntime, "Library", "bin"));
        string? configured = Environment.GetEnvironmentVariable("WYLAS_GEOSPATIAL_BIN");
        if (!string.IsNullOrWhiteSpace(configured))
            return Inspect(configured);
        var portable = Inspect(Path.Combine(AppContext.BaseDirectory, "runtime", "opensfm", "runtime", "Library", "bin"));
        if (portable is not null)
            return portable;
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (string.IsNullOrEmpty(programs) || !Directory.Exists(programs))
            return null;
        return Directory.EnumerateDirectories(programs, "QGIS*").OrderDescending(StringComparer.OrdinalIgnoreCase)
            .Select(root => Inspect(Path.Combine(root, "bin"))).FirstOrDefault(install => install is not null);
    }

    private static Installation? Inspect(string bin)
    {
        if (!Path.IsPathFullyQualified(bin))
            return null;
        string root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(bin))!;
        string proj = Path.Combine(root, "share", "proj");
        string? gdal = new[] { Path.Combine(root, "share", "gdal"), Path.Combine(root, "apps", "gdal", "share", "gdal") }
            .FirstOrDefault(Directory.Exists);
        return File.Exists(Path.Combine(bin, "projinfo.exe")) && File.Exists(Path.Combine(bin, "gdaltransform.exe"))
            && File.Exists(Path.Combine(proj, "proj.db")) && gdal is not null ? new(bin, proj, gdal) : null;
    }

    private static async Task<string> RunAsync(string program, string[] args, string[] lines, CancellationToken token)
    {
        var install = Local.Value
            ?? throw new InvalidOperationException("Install local QGIS or configure its GDAL/PROJ bin folder for transformations.");
        var start = new ProcessStartInfo(Path.Combine(install.Bin, program))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["PROJ_DATA"] = install.ProjData;
        start.Environment["GDAL_DATA"] = install.GdalData;
        start.Environment["PROJ_NETWORK"] = "OFF";
        start.Environment.TryGetValue("PATH", out var inheritedPath);
        start.Environment["PATH"] = string.Join(Path.PathSeparator, install.Bin, inheritedPath);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {program}.");
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            foreach (string line in lines)
                await process.StandardInput.WriteLineAsync(line.AsMemory(), timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string error = (await errors.ConfigureAwait(false)).Trim();
            if (process.ExitCode != 0 || error.Contains("failed", StringComparison.OrdinalIgnoreCase) || error.StartsWith("ERROR", StringComparison.Ordinal))
                throw new InvalidOperationException(error.Length == 0 ? $"{program} failed with exit code {process.ExitCode}." : error);
            return await output.ConfigureAwait(false);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }
}
