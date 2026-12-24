using System.Globalization;
using System.Security.Cryptography;

namespace Wylas.Gnss.Core.Projects;

public sealed record Geoid18HeightPoint(string Id, double Longitude, double Latitude, decimal Height);

public sealed record Geoid18HeightRequest(GlobalCoordinateConvention Source, LinearUnit OutputUnit,
    IReadOnlyList<Geoid18HeightPoint> Points);

public sealed record Geoid18HeightResult(string Id, double Longitude, double Latitude, decimal InputHeight,
    decimal OutputHeight, decimal GeoidUndulationMetres);

public sealed record Geoid18HeightBatch(GlobalCoordinateConvention Source, GlobalCoordinateConvention Target,
    string Grid, string GridSha256, string EngineVersion, string Pipeline, Geoid18HeightResult[] Points);

public static partial class ProjectCoordinateTools
{
    public const string Geoid18ConusGridName = "us_noaa_g2018u0.tif";
    public const string Geoid18ConusGridSha256 = "fa9a407ac7ee3f5a3694008e4bcd09ce9cc250452f0c3b11700a4960340abce2";
    public const string Geoid18ConusVerticalReference = "NAVD88 / GEOID18 CONUS";
    private const string Geoid18Datum = "NAD83(2011)";
    private const decimal Geoid18Epoch = 2010m;

    /// <summary>Convert declared NAD83(2011) epoch 2010.0 heights with the pinned offline CONUS grid.</summary>
    public static async Task<Geoid18HeightBatch> ConvertGeoid18HeightsAsync(Geoid18HeightRequest request,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = Geoid18Target(request.Source, request.OutputUnit);
        ArgumentNullException.ThrowIfNull(request.Points);
        var points = request.Points.ToArray();
        if (points.Length == 0 || points.Any(point => point is null || string.IsNullOrWhiteSpace(point.Id) ||
                !double.IsFinite(point.Longitude) || !double.IsFinite(point.Latitude) ||
                point.Longitude is < -130 or > -60 || point.Latitude is < 24 or > 58 ||
                point.Height is < -100_000 or > 100_000) ||
            points.Select(point => point.Id).Distinct(StringComparer.Ordinal).Count() != points.Length)
            throw new InvalidDataException("Supply distinct finite coordinates and heights within the GEOID18 CONUS grid extent.");

        await using var grid = await ResolveGeoid18ConusGridAsync(token).ConfigureAwait(false);
        bool toNavd88 = target.Reference.HeightType == CoordinateHeightType.Orthometric;
        string pipeline = $"+proj=pipeline +step +proj=unitconvert +xy_in=deg +xy_out=rad +step {(toNavd88 ? "+inv " : "")}" +
            $"+proj=vgridshift +grids=\"{grid.Path.Replace('\\', '/')}\" +multiplier=1 +step +proj=unitconvert +xy_in=rad +xy_out=deg";
        var inputMetres = points.Select(point => CoordinateUnits.Convert(point.Height, request.Source.HeightUnit, LinearUnit.Meter)).ToArray();
        string[] lines = points.Select((point, index) =>
            FormattableString.Invariant($"{point.Longitude:G17} {point.Latitude:G17} {inputMetres[index]}")).ToArray();
        string engine = (await RunAsync("gdaltransform.exe", ["--version"], [], token).ConfigureAwait(false)).Trim();
        string raw = await RunAsync("gdaltransform.exe", ["-ct", pipeline], lines, token).ConfigureAwait(false);
        var output = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (output.Length != points.Length)
            throw new InvalidDataException("GEOID18 did not return every requested height. Check grid coverage.");
        var results = new Geoid18HeightResult[points.Length];
        for (int index = 0; index < points.Length; index++)
        {
            var point = points[index];
            var fields = output[index].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var culture = CultureInfo.InvariantCulture;
            if (fields.Length != 3 || !double.TryParse(fields[0], NumberStyles.Float, culture, out double longitude) ||
                !double.TryParse(fields[1], NumberStyles.Float, culture, out double latitude) ||
                !decimal.TryParse(fields[2], NumberStyles.Float, culture, out decimal heightMetres) ||
                !double.IsFinite(longitude) || !double.IsFinite(latitude) || Math.Abs(longitude - point.Longitude) > 1e-9 ||
                Math.Abs(latitude - point.Latitude) > 1e-9 || Math.Abs(inputMetres[index] - heightMetres) > 100m)
                throw new InvalidDataException($"GEOID18 returned an invalid result for {point.Id}.");
            decimal undulation = toNavd88 ? inputMetres[index] - heightMetres : heightMetres - inputMetres[index];
            results[index] = new(point.Id, point.Longitude, point.Latitude, point.Height,
                CoordinateUnits.Convert(heightMetres, LinearUnit.Meter, request.OutputUnit), undulation);
        }

        return new(request.Source, target, Geoid18ConusGridName, grid.Sha256, engine, pipeline, results);
    }

    internal static async Task<Geoid18GridLease> ResolveGeoid18ConusGridAsync(CancellationToken token)
    {
        var install = Local.Value ?? throw new InvalidOperationException("Install local QGIS or configure a local GDAL/PROJ installation.");
        string path = Path.Combine(install.ProjData, Geoid18ConusGridName);
        if (!File.Exists(path))
            throw new FileNotFoundException("The verified NOAA GEOID18 CONUS grid is required for this operation.", path);
        var grid = File.OpenRead(path);
        try
        {
            string digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(grid, token).ConfigureAwait(false));
            if (digest != Geoid18ConusGridSha256)
                throw new InvalidDataException("The installed GEOID18 CONUS grid differs from the published grid tested for this operation.");
            return new(path, digest, grid);
        }
        catch
        {
            await grid.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal sealed record Geoid18GridLease(string Path, string Sha256, FileStream Hold) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Hold.DisposeAsync();
    }

    internal static GlobalCoordinateConvention Geoid18Target(GlobalCoordinateConvention source, LinearUnit outputUnit)
    {
        CoordinateConventions.Validate(source);
        CoordinateUnits.RequireKnown(outputUnit);
        if (source.AngleFormat != GeographicAngleFormat.DecimalDegrees ||
            source.Reference is not { Datum: Geoid18Datum, CoordinateEpoch: Geoid18Epoch })
            throw new InvalidDataException("GEOID18 requires a verified NAD83(2011) epoch 2010.0 source with decimal-degree axes.");

        CoordinateReference reference = source.Reference switch
        {
            { Crs: "EPSG:6319", HeightType: CoordinateHeightType.Ellipsoidal, VerticalReference: null } =>
                new("EPSG:6349", Geoid18Datum, Geoid18Epoch, CoordinateHeightType.Orthometric, Geoid18ConusVerticalReference),
            { Crs: "EPSG:6349", HeightType: CoordinateHeightType.Orthometric, VerticalReference: Geoid18ConusVerticalReference } =>
                new("EPSG:6319", Geoid18Datum, Geoid18Epoch, CoordinateHeightType.Ellipsoidal, null),
            _ => throw new InvalidDataException("Use explicitly declared NAD83(2011) ellipsoid h or NAVD88 / GEOID18 CONUS H.")
        };
        return new(reference, source.AngleFormat, outputUnit);
    }
}
