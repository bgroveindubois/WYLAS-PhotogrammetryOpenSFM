using System.Globalization;

namespace Wylas.Gnss.Core.Projects;

public enum CoordinateSystemKind { Geographic2D, Geographic3D, Projected2D }

public enum CoordinateAxisUnit { Degree, Meter, UsSurveyFoot, InternationalFoot }

public sealed record CoordinateAxis(string Name, string Direction, CoordinateAxisUnit Unit);

public sealed record CoordinateSystemDefinition(
    int EpsgCode, string Name, CoordinateSystemKind Kind, int DatumEpsgCode, string Datum,
    IReadOnlyList<CoordinateAxis> NativeAxes)
{
    public string Identifier => $"EPSG:{EpsgCode}";
}

/// <summary>Offline reference metadata verified against the EPSG entries distributed with PROJ 9.5.1.</summary>
public static class CoordinateSystemCatalog
{
    private const int Nad83_2011DatumCode = 1116;
    private const string Nad83_2011Datum = "NAD83 (National Spatial Reference System 2011)";
    private static readonly CoordinateAxis Latitude = new("Geodetic latitude", "north", CoordinateAxisUnit.Degree);
    private static readonly CoordinateAxis Longitude = new("Geodetic longitude", "east", CoordinateAxisUnit.Degree);

    private static readonly IReadOnlyList<CoordinateSystemDefinition> Definitions = Array.AsReadOnly<CoordinateSystemDefinition>(
    [
        new(6318, "NAD83(2011)", CoordinateSystemKind.Geographic2D, Nad83_2011DatumCode, Nad83_2011Datum,
            Array.AsReadOnly([Latitude, Longitude])),
        new(6319, "NAD83(2011)", CoordinateSystemKind.Geographic3D, Nad83_2011DatumCode, Nad83_2011Datum,
            Array.AsReadOnly([Latitude, Longitude, new("Ellipsoidal height", "up", CoordinateAxisUnit.Meter)])),
        Projected(6340, "NAD83(2011) / UTM zone 11N", CoordinateAxisUnit.Meter),
        Projected(6408, "NAD83(2011) / Arizona West", CoordinateAxisUnit.Meter),
        Projected(6409, "NAD83(2011) / Arizona West (ft)", CoordinateAxisUnit.InternationalFoot),
        Projected(6452, "NAD83(2011) / Idaho West", CoordinateAxisUnit.Meter),
        Projected(6453, "NAD83(2011) / Idaho West (ftUS)", CoordinateAxisUnit.UsSurveyFoot)
    ]);

    public static CoordinateSystemDefinition? FindByEpsg(int code) => Definitions.FirstOrDefault(item => item.EpsgCode == code);

    public static IReadOnlyList<CoordinateSystemDefinition> Search(string? query = null)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Definitions;

        var terms = query.Trim();
        if (terms.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase))
            terms = terms[5..].Trim();
        if (int.TryParse(terms, NumberStyles.None, CultureInfo.InvariantCulture, out var code))
            return FindByEpsg(code) is { } match ? Array.AsReadOnly([match]) : [];

        var words = terms.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var matches = Definitions.Where(item => words.All(word => item.Name.Contains(word, StringComparison.OrdinalIgnoreCase)));
        return Array.AsReadOnly(matches.ToArray());
    }

    private static CoordinateSystemDefinition Projected(int code, string name, CoordinateAxisUnit unit) =>
        new(code, name, CoordinateSystemKind.Projected2D, Nad83_2011DatumCode, Nad83_2011Datum,
            Array.AsReadOnly<CoordinateAxis>([new("Easting", "east", unit), new("Northing", "north", unit)]));
}
