using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

/// <summary>Grid delivery settings. The image declaration and local reconstruction reference are independent.</summary>
public sealed record PhotogrammetryOutputReference(int? HorizontalEpsg = null, LinearUnit HeightUnit = LinearUnit.Meter,
    ProjectGeoid Geoid = ProjectGeoid.NoneEllipsoidal,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HeightUnitOverride = false)
{
    internal void ValidateSettings()
    {
        if (HorizontalEpsg is <= 0)
            throw new InvalidDataException("Choose a valid EPSG code for the project grid.");
        CoordinateUnits.RequireKnown(HeightUnit);
        if (Geoid is not (ProjectGeoid.NoneEllipsoidal or ProjectGeoid.Geoid18Navd88))
            throw new InvalidDataException("Choose ellipsoid height or NAVD88 / GEOID18 CONUS for these products.");
    }

    internal void Validate(RtkIntakeCriteria imageReference)
    {
        ValidateSettings();
        if (Geoid == ProjectGeoid.Geoid18Navd88 &&
            (imageReference.CoordinateCrs != RtkIntakeCriteria.Nad83Crs || imageReference.CoordinateEpoch != 2010m))
            throw new InvalidDataException("GEOID18 requires NAD83(2011) image coordinates with a confirmed coordinate epoch of 2010.0.");
    }

    /// <summary>Projects admitted, normalized camera priors into the chosen project grid and height reference.</summary>
    public Task<RtkPhotoProjectCoordinates> TransformCameraPositionsAsync(RtkIntakeCriteria imageReference,
        RtkPhotoNormalization normalized, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(normalized);
        return TransformEllipsoidalPositionsAsync(imageReference, normalized.Positions, token);
    }

    internal async Task<RtkPhotoProjectCoordinates> TransformEllipsoidalPositionsAsync(RtkIntakeCriteria imageReference,
        IReadOnlyDictionary<string, RtkPhotoPosition> positionsByName, CancellationToken token)
    {
        Validate(imageReference);
        if (HorizontalEpsg is not int epsg)
            throw new InvalidDataException("Choose a project grid EPSG code to preview transformed camera positions.");
        var points = positionsByName.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        if (points.Length == 0)
            throw new InvalidDataException("No admitted camera positions are available for the project grid.");
        var grid = await ProjectCoordinateTools.DefinePhotogrammetryOutputAsync(epsg, imageReference.CoordinateCrs,
            points.Select(item => (item.Value.LongitudeDegrees, item.Value.LatitudeDegrees)).ToArray(), token)
            .ConfigureAwait(false);
        int source = imageReference.CoordinateReference == RtkPhotoCoordinateReference.Nad83_2011 ? 6318 : 4326;
        var projection = await NcatStatePlane.ProjectAsync(source, epsg, points.Select(item =>
                ((decimal)item.Value.LongitudeDegrees, (decimal)item.Value.LatitudeDegrees)).ToArray(), token)
            .ConfigureAwait(false);

        Geoid18HeightBatch? heights = null;
        if (Geoid == ProjectGeoid.Geoid18Navd88)
        {
            var heightsSource = new GlobalCoordinateConvention(new(imageReference.CoordinateCrs, "NAD83(2011)",
                    imageReference.CoordinateEpoch, CoordinateHeightType.Ellipsoidal, null),
                GeographicAngleFormat.DecimalDegrees, LinearUnit.Meter);
            var locations = points.Select(item => new Geoid18HeightPoint(item.Key, item.Value.LongitudeDegrees,
                item.Value.LatitudeDegrees, (decimal)item.Value.EllipsoidHeightMetres)).ToArray();
            heights = await ProjectCoordinateTools.ConvertGeoid18HeightsAsync(new(heightsSource, HeightUnit, locations), token)
                .ConfigureAwait(false);
        }

        var positions = new Dictionary<string, RtkPhotoProjectPosition>(points.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < points.Length; i++)
        {
            var item = points[i];
            decimal height = heights?.Points[i].OutputHeight ??
                CoordinateUnits.Convert((decimal)item.Value.EllipsoidHeightMetres, LinearUnit.Meter, HeightUnit);
            positions.Add(item.Key, new(projection.Coordinates[i].East, projection.Coordinates[i].North, height));
        }
        return new(grid, HeightUnit, Geoid, new ReadOnlyDictionary<string, RtkPhotoProjectPosition>(positions), heights?.GridSha256,
            projection.Evidence);
    }
}

public sealed record RtkPhotoProjectCoordinates(ProjectCrs Grid, LinearUnit HeightUnit, ProjectGeoid Geoid,
    IReadOnlyDictionary<string, RtkPhotoProjectPosition> Positions, string? GridSha256,
    NcatProjectionEvidence? Ncat = null);

public sealed record RtkPhotoProjectPosition(decimal Easting, decimal Northing, decimal Height);
