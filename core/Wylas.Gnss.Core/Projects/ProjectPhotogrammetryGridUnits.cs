using System.Text.Json;

namespace Wylas.Gnss.Core.Projects;

public static partial class ProjectCoordinateTools
{
    private const decimal LinearParameterRoundingMetres = 0.001m;

    /// <summary>Verifies a registered EPSG variant for the same supported photogrammetry grid in the requested unit.</summary>
    public static async Task<ProjectCrs?> VerifyPhotogrammetryGridUnitVariantAsync(int sourceEpsg, int candidateEpsg,
        LinearUnit requestedUnit, CancellationToken token = default)
    {
        CoordinateUnits.RequireKnown(requestedUnit);
        using var source = await ReadProjectedDefinitionAsync(sourceEpsg, token).ConfigureAwait(false);
        using var candidate = await ReadProjectedDefinitionAsync(candidateEpsg, token).ConfigureAwait(false);
        var originalDefinition = source.RootElement;
        var candidateDefinition = candidate.RootElement;
        try
        {
            if (!TryEpsgCode(originalDefinition, out int originalCode) || originalCode != sourceEpsg ||
                !TryEpsgCode(candidateDefinition, out int candidateCode) || candidateCode != candidateEpsg)
                return null;
            var originalGrid = ParsePhotogrammetryGrid(sourceEpsg, originalDefinition, []);
            var candidateGrid = ParsePhotogrammetryGrid(candidateEpsg, candidateDefinition, []);
            if (candidateGrid.Grid.NativeUnit != requestedUnit || originalGrid.GeographicCrs != candidateGrid.GeographicCrs)
                return null;
            if (candidateEpsg == sourceEpsg)
                return candidateGrid.Grid;

            var originalAxes = originalDefinition.GetProperty("coordinate_system").GetProperty("axis");
            var candidateAxes = candidateDefinition.GetProperty("coordinate_system").GetProperty("axis");
            if (!JsonElement.DeepEquals(originalDefinition.GetProperty("bbox"), candidateDefinition.GetProperty("bbox")) ||
                !originalAxes.EnumerateArray().Select(axis => axis.GetProperty("direction").GetString())
                    .SequenceEqual(candidateAxes.EnumerateArray().Select(axis => axis.GetProperty("direction").GetString())))
                return null;

            return ProjectionParametersMatch(originalDefinition.GetProperty("conversion"), candidateDefinition.GetProperty("conversion"))
                ? candidateGrid.Grid : null;
        }
        catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static bool ProjectionParametersMatch(JsonElement source, JsonElement candidate)
    {
        if (!TryEpsgCode(source.GetProperty("method"), out int sourceMethod) ||
            !TryEpsgCode(candidate.GetProperty("method"), out int candidateMethod) || sourceMethod != candidateMethod)
            return false;

        var candidateById = new Dictionary<int, JsonElement>();
        foreach (var parameter in candidate.GetProperty("parameters").EnumerateArray())
        {
            if (!TryEpsgCode(parameter, out int code) || !candidateById.TryAdd(code, parameter))
                return false;
        }
        foreach (var parameter in source.GetProperty("parameters").EnumerateArray())
        {
            if (!TryEpsgCode(parameter, out int code) || !candidateById.Remove(code, out var candidateParameter) ||
                !ProjectionParameterValuesMatch(parameter, candidateParameter))
                return false;
        }
        return candidateById.Count == 0;
    }

    private static bool ProjectionParameterValuesMatch(JsonElement source, JsonElement candidate)
    {
        decimal sourceValue = source.GetProperty("value").GetDecimal();
        decimal candidateValue = candidate.GetProperty("value").GetDecimal();
        var sourceUnit = source.GetProperty("unit");
        var candidateUnit = candidate.GetProperty("unit");
        if (JsonElement.DeepEquals(sourceUnit, candidateUnit))
            return sourceValue == candidateValue;
        if (!IsLinearProjectionUnit(sourceUnit) || !IsLinearProjectionUnit(candidateUnit))
            return false;

        decimal sourceMetres = CoordinateUnits.Convert(sourceValue, ParseUnit(sourceUnit), LinearUnit.Meter);
        decimal candidateMetres = CoordinateUnits.Convert(candidateValue, ParseUnit(candidateUnit), LinearUnit.Meter);
        // Some EPSG foot variants round the registered false easting or northing. Idaho West differs by 0.102 mm.
        return Math.Abs(sourceMetres - candidateMetres) <= LinearParameterRoundingMetres;
    }

    private static bool IsLinearProjectionUnit(JsonElement unit) => unit.ValueKind switch
    {
        JsonValueKind.String => unit.GetString() == "metre",
        JsonValueKind.Object => unit.TryGetProperty("type", out var type) && type.GetString() == "LinearUnit",
        _ => false
    };

    private static bool TryEpsgCode(JsonElement item, out int code)
    {
        code = 0;
        return item.TryGetProperty("id", out var id) && id.TryGetProperty("authority", out var authority) &&
            authority.GetString() == "EPSG" && id.TryGetProperty("code", out var value) && value.TryGetInt32(out code);
    }
}
