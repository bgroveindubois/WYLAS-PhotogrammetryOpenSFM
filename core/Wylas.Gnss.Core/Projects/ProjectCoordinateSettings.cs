namespace Wylas.Gnss.Core.Projects;

public enum LinearUnit { Meter, UsSurveyFoot, InternationalFoot }

public enum CoordinateHeightType { Ellipsoidal, Orthometric }

public enum GeographicAngleFormat { DecimalDegrees, DegreesMinutesSeconds }

/// <summary>A user-declared coordinate reference. An omitted epoch records an unknown epoch.</summary>
public sealed record CoordinateReference(
    string Crs, string Datum, decimal? CoordinateEpoch, CoordinateHeightType HeightType, string? VerticalReference);

public sealed record GridCoordinateConvention(CoordinateReference Reference, LinearUnit HorizontalUnit, LinearUnit HeightUnit);

public sealed record GlobalCoordinateConvention(
    CoordinateReference Reference, GeographicAngleFormat AngleFormat, LinearUnit HeightUnit);

/// <summary>The project's working references and independently chosen display units.</summary>
public sealed record ProjectCoordinateSettings(
    string ProjectName, GridCoordinateConvention? Grid, GlobalCoordinateConvention? Global,
    LinearUnit DisplayHorizontalUnit, LinearUnit DisplayHeightUnit)
{
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ProjectName);
        if (Grid is null && Global is null)
            throw new ArgumentException("Declare at least one working coordinate reference.");
        if (Grid is not null)
            CoordinateConventions.Validate(Grid);
        if (Global is not null)
            CoordinateConventions.Validate(Global);
        CoordinateUnits.RequireKnown(DisplayHorizontalUnit);
        CoordinateUnits.RequireKnown(DisplayHeightUnit);
    }
}

/// <summary>Converts only linear units. Coordinate and vertical references are unchanged by this calculation.</summary>
public static class CoordinateUnits
{
    public static string Symbol(LinearUnit unit) => unit switch
    {
        LinearUnit.Meter => "m",
        LinearUnit.UsSurveyFoot => "ftUS",
        LinearUnit.InternationalFoot => "ft",
        _ => throw new ArgumentOutOfRangeException(nameof(unit))
    };

    public static decimal Convert(decimal value, LinearUnit source, LinearUnit target)
    {
        RequireKnown(source);
        RequireKnown(target);
        if (source == target)
            return value;
        decimal metres = source switch
        {
            LinearUnit.UsSurveyFoot => value / 3937m * 1200m,
            LinearUnit.InternationalFoot => value * 0.3048m,
            _ => value
        };
        return target switch
        {
            LinearUnit.UsSurveyFoot => metres / 1200m * 3937m,
            LinearUnit.InternationalFoot => metres / 0.3048m,
            _ => metres
        };
    }

    internal static void RequireKnown(LinearUnit unit)
    {
        if (!Enum.IsDefined(unit))
            throw new ArgumentOutOfRangeException(nameof(unit));
    }
}

internal static class CoordinateConventions
{
    public static void Validate(GridCoordinateConvention convention)
    {
        ArgumentNullException.ThrowIfNull(convention);
        Validate(convention.Reference);
        CoordinateUnits.RequireKnown(convention.HorizontalUnit);
        CoordinateUnits.RequireKnown(convention.HeightUnit);
    }

    public static void Validate(GlobalCoordinateConvention convention)
    {
        ArgumentNullException.ThrowIfNull(convention);
        Validate(convention.Reference);
        if (convention.AngleFormat is not (GeographicAngleFormat.DecimalDegrees or GeographicAngleFormat.DegreesMinutesSeconds))
            throw new ArgumentOutOfRangeException(nameof(convention), "Choose the source angular format explicitly.");
        CoordinateUnits.RequireKnown(convention.HeightUnit);
    }

    private static void Validate(CoordinateReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference.Crs);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference.Datum);
        if (reference.CoordinateEpoch is < 1 or > 9999)
            throw new ArgumentOutOfRangeException(nameof(reference), "A declared coordinate epoch must be a decimal calendar year.");
        if (reference.HeightType is not (CoordinateHeightType.Ellipsoidal or CoordinateHeightType.Orthometric))
            throw new ArgumentOutOfRangeException(nameof(reference), "Choose an ellipsoidal or orthometric height type.");
        if (reference.HeightType == CoordinateHeightType.Orthometric && string.IsNullOrWhiteSpace(reference.VerticalReference))
            throw new ArgumentException("Declare a vertical reference for orthometric heights.", nameof(reference));
    }
}
