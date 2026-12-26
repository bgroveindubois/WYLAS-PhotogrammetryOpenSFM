using System.Text.Json;
using System.Text.Json.Serialization;
using Wylas.Gnss.Core.Drone;

namespace Wylas.Gnss.Core.Photogrammetry;

public enum OpenSfmCameraProfile
{
    AdjustedPerspective,
    DjiFactoryBrownFixedTrial,
    DjiFactoryBrownAdjustedTrial,
    AutoRtkFlightBrown
}

public enum OpenSfmTiePointProfile
{
    GeometricPairVerification,
    TighterPairVerificationTrial,
    ThreeVerifiedViewsTrial,
    RtkNeighbourPairs,
    RtkNeighbourPairs24Features8000
}

internal sealed record OpenSfmBrownLens(
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("focal_x")] double Fx,
    [property: JsonPropertyName("focal_y")] double Fy,
    [property: JsonPropertyName("c_x")] double Cx,
    [property: JsonPropertyName("c_y")] double Cy,
    [property: JsonPropertyName("k1")] double K1,
    [property: JsonPropertyName("k2")] double K2,
    [property: JsonPropertyName("k3")] double K3,
    [property: JsonPropertyName("p1")] double P1,
    [property: JsonPropertyName("p2")] double P2)
{
    [JsonPropertyName("projection_type")] public string Projection => "brown";

    public static OpenSfmBrownLens FromDji(DjiPreflightCamera camera)
    {
        double scale = Math.Max(camera.Width, camera.Height);
        // DJI publishes centre-relative offsets. The native model stores those offsets in units of the longest image side.
        return new(camera.Width, camera.Height, camera.Fx / scale, camera.Fy / scale,
            (camera.Cx - camera.Width / 2d) / scale, (camera.Cy - camera.Height / 2d) / scale,
            camera.K1, camera.K2, camera.K3, camera.P1, camera.P2);
    }

    public void VerifyModels(JsonElement cameras)
    {
        var model = cameras.EnumerateObject().Select(entry => entry.Value).ToArray();
        if (model.Length != 1)
            throw new InvalidDataException("The DJI Brown trial requires one native camera model.");
        var parameters = JsonSerializer.SerializeToElement(this);
        foreach (var parameter in parameters.EnumerateObject())
        {
            if (!model[0].TryGetProperty(parameter.Name, out var actual) ||
                actual.ValueKind != parameter.Value.ValueKind ||
                (actual.ValueKind == JsonValueKind.String ? actual.GetString() != parameter.Value.GetString() :
                    !actual.TryGetDouble(out double value) || !double.IsFinite(value) ||
                    Math.Abs(value - parameter.Value.GetDouble()) > 1e-12))
                throw new InvalidDataException($"The native DJI Brown camera model differs from its expected value for {parameter.Name}.");
        }
    }
}
