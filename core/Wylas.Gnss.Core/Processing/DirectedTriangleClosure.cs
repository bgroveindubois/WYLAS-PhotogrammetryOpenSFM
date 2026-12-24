namespace Wylas.Gnss.Core.Processing;

/// <summary>An Earth-centered, Earth-fixed position in metres.</summary>
public readonly record struct EcefPosition(double XMeters, double YMeters, double ZMeters)
{
    internal bool IsFinite => double.IsFinite(XMeters) && double.IsFinite(YMeters) && double.IsFinite(ZMeters);
}

/// <summary>The GRS80 geodetic angles of the anchor for the local east, north and up axes.</summary>
public readonly record struct Grs80LocalBasis(double LatitudeDegrees, double LongitudeDegrees);

/// <summary>The indirect endpoint minus the direct endpoint, expressed at the anchor.</summary>
public readonly record struct DirectedTriangleClosureResult(double EastMeters, double NorthMeters, double UpMeters)
{
    public double HorizontalMeters => double.Hypot(EastMeters, NorthMeters);
    public double EastUsSurveyFeet => EastMeters / DirectedTriangleClosure.MetersPerUsSurveyFoot;
    public double NorthUsSurveyFeet => NorthMeters / DirectedTriangleClosure.MetersPerUsSurveyFoot;
    public double UpUsSurveyFeet => UpMeters / DirectedTriangleClosure.MetersPerUsSurveyFoot;
    public double HorizontalUsSurveyFeet => HorizontalMeters / DirectedTriangleClosure.MetersPerUsSurveyFoot;

    public bool MeetsJointTolerance =>
        HorizontalMeters <= DirectedTriangleClosure.HorizontalLimitUsSurveyFeet * DirectedTriangleClosure.MetersPerUsSurveyFoot &&
        Math.Abs(UpMeters) <= DirectedTriangleClosure.VerticalLimitUsSurveyFeet * DirectedTriangleClosure.MetersPerUsSurveyFoot;
}

public static class DirectedTriangleClosure
{
    public const double MetersPerUsSurveyFoot = 1200.0 / 3937.0;
    public const double HorizontalLimitUsSurveyFeet = 0.08;
    public const double VerticalLimitUsSurveyFeet = 0.10;

    /// <summary>Compare two estimates of the same destination in a common ECEF frame and epoch.</summary>
    /// <remarks>The caller supplies the verified endpoint provenance and anchor basis. Closure measures internal agreement.</remarks>
    public static DirectedTriangleClosureResult Compare(EcefPosition directEndpoint, EcefPosition viaEndpoint,
        Grs80LocalBasis anchorBasis)
    {
        if (!directEndpoint.IsFinite || !viaEndpoint.IsFinite)
            throw new ArgumentException("Both endpoint positions must contain finite ECEF coordinates.");
        if (!double.IsFinite(anchorBasis.LatitudeDegrees) || anchorBasis.LatitudeDegrees is < -90 or > 90 ||
            !double.IsFinite(anchorBasis.LongitudeDegrees) || anchorBasis.LongitudeDegrees is < -180 or > 180)
            throw new ArgumentOutOfRangeException(nameof(anchorBasis), "Expected latitude and longitude in degrees.");

        double x = viaEndpoint.XMeters - directEndpoint.XMeters;
        double y = viaEndpoint.YMeters - directEndpoint.YMeters;
        double z = viaEndpoint.ZMeters - directEndpoint.ZMeters;
        var (sinLatitude, cosLatitude) = Math.SinCos(anchorBasis.LatitudeDegrees * Math.PI / 180);
        var (sinLongitude, cosLongitude) = Math.SinCos(anchorBasis.LongitudeDegrees * Math.PI / 180);
        double meridian = cosLongitude * x + sinLongitude * y;
        double east = -sinLongitude * x + cosLongitude * y;
        double north = -sinLatitude * meridian + cosLatitude * z;
        double up = cosLatitude * meridian + sinLatitude * z;
        if (!double.IsFinite(east) || !double.IsFinite(north) || !double.IsFinite(up))
            throw new ArgumentException("The endpoint difference must be finite in the local basis.");

        return new(east, north, up);
    }
}
