using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualBasic.FileIO;
namespace Wylas.Gnss.Core.Projects;

public static class GnssProjectImports
{
    internal sealed record PnezdInputPoint(string Name, decimal North, decimal East, decimal Height, string Description);

    internal static List<PnezdInputPoint> ReadPnezdPoints(Stream input, int maximumPoints, CancellationToken token)
    {
        using var parser = new TextFieldParser(input, Encoding.UTF8, detectEncoding: true, leaveOpen: true);
        parser.SetDelimiters(",");
        var parsed = new List<PnezdInputPoint>();
        int row = 0;
        while (!parser.EndOfData)
        {
            token.ThrowIfCancellationRequested();
            row++;
            string[] fields;
            try { fields = parser.ReadFields() ?? []; }
            catch (MalformedLineException ex) { throw new InvalidDataException($"Invalid PNEZD CSV row {row}.", ex); }
            if (row == 1 && fields.Length == 5 && Header(fields))
                continue;
            if (fields.Length != 5 || string.IsNullOrWhiteSpace(fields[0])
                || !Coordinate(fields[1], out decimal north) || !Coordinate(fields[2], out decimal east)
                || !Coordinate(fields[3], out decimal h))
                throw new InvalidDataException($"PNEZD row {row} must contain Point, Northing, Easting, Elevation and Description.");
            parsed.Add(new(fields[0], north, east, h, fields[4]));
            if (parsed.Count > maximumPoints)
                throw new InvalidDataException($"Split PNEZD files over {maximumPoints:N0} points before importing.");
        }
        if (parsed.Count == 0)
            throw new InvalidDataException("The PNEZD file contains no points.");
        return parsed;
    }

    private static bool Header(string[] fields) =>
        new[] { "P", "POINT", "POINTID", "NAME" }.Contains(fields[0].ToUpperInvariant())
        && new[] { "N", "NORTH", "NORTHING" }.Contains(fields[1].ToUpperInvariant())
        && new[] { "E", "EAST", "EASTING" }.Contains(fields[2].ToUpperInvariant());

    private static bool Coordinate(string text, out decimal value) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    // Display geodetic longitude/latitude on the declared ellipsoid. This does not transform frames or epochs.
    internal static ProjectMapPosition? MapFromEcef(double x, double y, double z,
        double eccentricitySquared = FlightTagCoordinate.Wgs84EccentricitySquared)
    {
        double radial = Math.Sqrt(x * x + y * y);
        double norm = Math.Sqrt(radial * radial + z * z);
        if (!double.IsFinite(norm) || norm is < 6_000_000 or > 7_000_000)
            return null;
        const double a = 6378137d;
        double latitude = Math.Atan2(z, radial * (1 - eccentricitySquared));
        for (int i = 0; i < 6; i++)
        {
            double sin = Math.Sin(latitude);
            double n = a / Math.Sqrt(1 - eccentricitySquared * sin * sin);
            latitude = Math.Atan2(z + n * eccentricitySquared * sin, radial);
        }
        return new(Math.Atan2(y, x) * 180 / Math.PI, latitude * 180 / Math.PI);
    }
}
