using System.Text.Json;

namespace Wylas.Gnss.Core.Projects;

public static partial class ProjectCoordinateTools
{
    /// <summary>Resolves a grid in the image datum using the EPSG definition and its native units.</summary>
    public static Task<ProjectCrs> DefinePhotogrammetryOutputAsync(int epsg, string geographicCrs,
        CancellationToken token = default) => DefinePhotogrammetryOutputAsync(epsg, geographicCrs, [], token);

    public static async Task<ProjectCrs> DefinePhotogrammetryOutputAsync(int epsg, string geographicCrs,
        IReadOnlyList<(double Longitude, double Latitude)> locations, CancellationToken token)
    {
        if (geographicCrs is not ("EPSG:6319" or "EPSG:4979"))
            throw new InvalidDataException("Choose supported geographic image coordinates before selecting the project grid.");
        var output = await ReadPhotogrammetryGridAsync(epsg, locations, token).ConfigureAwait(false);
        if (output.GeographicCrs != geographicCrs)
            throw new InvalidDataException("Choose a projected CRS in the explicitly declared image datum realization.");
        return output.Grid;
    }

    /// <summary>Read a supported project grid and its geographic datum before the photo source is chosen.</summary>
    public static Task<(ProjectCrs Grid, string GeographicCrs)> DefinePhotogrammetryProjectGridAsync(int epsg,
        CancellationToken token = default) => ReadPhotogrammetryGridAsync(epsg, [], token);

    private static async Task<(ProjectCrs Grid, string GeographicCrs)> ReadPhotogrammetryGridAsync(int epsg,
        IReadOnlyList<(double Longitude, double Latitude)> locations, CancellationToken token)
    {
        using var definition = await ReadProjectedDefinitionAsync(epsg, token).ConfigureAwait(false);
        return ParsePhotogrammetryGrid(epsg, definition.RootElement, locations);
    }

    private static async Task<JsonDocument> ReadProjectedDefinitionAsync(int epsg, CancellationToken token)
    {
        if (epsg <= 0)
            throw new ArgumentOutOfRangeException(nameof(epsg));
        string definition = await RunAsync("projinfo.exe", ["-q", "-o", "PROJJSON", $"EPSG:{epsg}"], [], token)
            .ConfigureAwait(false);
        return JsonDocument.Parse(definition);
    }

    private static (ProjectCrs Grid, string GeographicCrs) ParsePhotogrammetryGrid(int epsg, JsonElement crs,
        IReadOnlyList<(double Longitude, double Latitude)> locations)
    {
        var unit = ProjectedUnit(crs);
        if (!crs.TryGetProperty("base_crs", out var baseCrs) || !baseCrs.TryGetProperty("id", out var id) ||
            !id.TryGetProperty("authority", out var authority) || authority.GetString() != "EPSG" ||
            !id.TryGetProperty("code", out var code) || !code.TryGetInt32(out int baseEpsg))
            throw new InvalidDataException("The grid has no supported geographic datum in the local EPSG registry.");
        string geographicCrs = baseEpsg switch
        {
            6318 => "EPSG:6319",
            4326 => "EPSG:4979",
            _ => throw new InvalidDataException("Choose a NAD83(2011) or WGS 84 projected grid for the photo workflow.")
        };
        if (locations.Count != 0)
        {
            var bounds = crs.GetProperty("bbox");
            double west = bounds.GetProperty("west_longitude").GetDouble();
            double east = bounds.GetProperty("east_longitude").GetDouble();
            double south = bounds.GetProperty("south_latitude").GetDouble();
            double north = bounds.GetProperty("north_latitude").GetDouble();
            if (locations.Any(point => !(point.Latitude >= south && point.Latitude <= north &&
                (west <= east ? point.Longitude >= west && point.Longitude <= east : point.Longitude >= west || point.Longitude <= east))))
                throw new InvalidDataException($"Choose a grid whose EPSG area of use covers all supplied positions. EPSG:{epsg} does not cover this block.");
        }
        return (new(epsg, crs.GetProperty("name").GetString()!, unit), geographicCrs);
    }

    internal static async Task<string> ReadPhotogrammetryWktAsync(ProjectCrs grid, CancellationToken token)
    {
        string wkt = await ReadCoordinateWktAsync($"EPSG:{grid.Epsg}", token).ConfigureAwait(false);
        return ValidateProjectedWkt(wkt);
    }

    internal static Task<string> ReadCoordinateWktAsync(string authority, CancellationToken token) =>
        RunAsync("projinfo.exe", ["-q", "-o", "WKT2:2019", authority], [], token);
}
