using System.Text.Json.Serialization;

namespace Wylas.Gnss.Core.Projects;

public sealed record ProjectCrs(int Epsg, string Name, LinearUnit NativeUnit)
{
    public override string ToString() => $"EPSG:{Epsg}  {Name}";
}

public enum ProjectGeoid { NoneEllipsoidal, Geoid18Navd88, Egm96 }
public sealed record ProjectGnssSettings(string Name, ProjectCrs Crs, LinearUnit Units, ProjectGeoid Geoid,
    int[] FavoriteEpsg,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LinearUnit? HeightUnitOverride = null)
{
    [JsonIgnore]
    public LinearUnit HeightUnit => HeightUnitOverride ?? Units;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Crs is null || Crs.Epsg <= 0 || string.IsNullOrWhiteSpace(Crs.Name)
            || !Enum.IsDefined(Geoid) || FavoriteEpsg is null || FavoriteEpsg.Any(id => id <= 0))
            throw new InvalidDataException("A project name, projected coordinate system, units and height model are required.");
        CoordinateUnits.RequireKnown(Units);
        CoordinateUnits.RequireKnown(HeightUnit);
        CoordinateUnits.RequireKnown(Crs.NativeUnit);
    }
}

public readonly record struct ProjectMapPosition(double Longitude, double Latitude)
{
    public bool Valid => double.IsFinite(Longitude) && double.IsFinite(Latitude)
        && Math.Abs(Longitude) <= 180 && Math.Abs(Latitude) <= 90;
}

