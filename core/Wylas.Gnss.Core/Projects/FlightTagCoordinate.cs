using Wylas.Gnss.Core.Processing;

namespace Wylas.Gnss.Core.Projects;

/// <summary>WGS84 ellipsoid geometry. A frame realization and coordinate epoch must be tracked separately.</summary>
public readonly record struct FlightTagCoordinate(double Longitude, double Latitude, double EllipsoidMetres)
{
    private const double MajorAxis = 6378137;
    internal const double Wgs84EccentricitySquared = 0.0066943799901413165;
    private const double Radians = Math.PI / 180;

    public ProjectMapPosition Map => new(Longitude, Latitude);

    public EcefPosition ToEcef() => ToEcef(Wgs84EccentricitySquared);

    internal EcefPosition ToEcef(double eccentricitySquared)
    {
        if (!Map.Valid || !double.IsFinite(EllipsoidMetres) || Math.Abs(EllipsoidMetres) > 100_000)
            throw new InvalidDataException("Expected longitude, latitude and ellipsoidal height in metres.");
        var (sinLat, cosLat) = Math.SinCos(Latitude * Radians);
        var (sinLon, cosLon) = Math.SinCos(Longitude * Radians);
        double radius = PrimeVertical(sinLat, eccentricitySquared);
        double horizontal = (radius + EllipsoidMetres) * cosLat;
        return new(horizontal * cosLon, horizontal * sinLon,
            (radius * (1 - eccentricitySquared) + EllipsoidMetres) * sinLat);
    }

    public static FlightTagCoordinate FromEcef(EcefPosition position) => FromEcef(position, Wgs84EccentricitySquared);

    internal static FlightTagCoordinate FromEcef(EcefPosition position, double eccentricitySquared)
    {
        ProjectMapPosition map = GnssProjectImports.MapFromEcef(position.XMeters, position.YMeters, position.ZMeters, eccentricitySquared)
            ?? throw new InvalidDataException("The adjusted camera position is outside valid Earth-centered coordinates.");
        var (sinLat, cosLat) = Math.SinCos(map.Latitude * Radians);
        double radius = PrimeVertical(sinLat, eccentricitySquared);
        double height = Math.Abs(cosLat) > 0.5
            ? double.Hypot(position.XMeters, position.YMeters) / cosLat - radius
            : position.ZMeters / sinLat - radius * (1 - eccentricitySquared);
        return new(map.Longitude, map.Latitude, height);
    }

    public EcefPosition EastNorthUpToEcef(double east, double north, double up)
    {
        if (!Map.Valid || !double.IsFinite(east) || !double.IsFinite(north) || !double.IsFinite(up))
            throw new ArgumentException("Choose finite shift components and a valid local origin.");
        var (sinLat, cosLat) = Math.SinCos(Latitude * Radians);
        var (sinLon, cosLon) = Math.SinCos(Longitude * Radians);
        double meridian = -north * sinLat + up * cosLat;
        return new(meridian * cosLon - east * sinLon, meridian * sinLon + east * cosLon,
            north * cosLat + up * sinLat);
    }

    private static double PrimeVertical(double sinLatitude, double eccentricitySquared) => MajorAxis /
        Math.Sqrt(1 - eccentricitySquared * sinLatitude * sinLatitude);
}
