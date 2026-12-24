using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed record FlightCameraCalibrationKey(string SensorSerial, string CameraModel, string LensMode,
    int Width, int Height, bool IsDewarped, string FactorySignatureSha256)
{
    internal FlightCameraCalibrationKey Normalize()
    {
        if (Width <= 0 || Height <= 0)
            throw new InvalidDataException("Camera calibration requires the original image dimensions.");
        return this with
        {
            SensorSerial = CameraCalibrationFormat.Text(SensorSerial, nameof(SensorSerial)).ToUpperInvariant(),
            CameraModel = CameraCalibrationFormat.Text(CameraModel, nameof(CameraModel)).ToUpperInvariant(),
            LensMode = CameraCalibrationFormat.Text(LensMode, nameof(LensMode)).ToUpperInvariant(),
            FactorySignatureSha256 = CameraCalibrationFormat.Digest(FactorySignatureSha256, nameof(FactorySignatureSha256))
        };
    }

    /// <summary>Hashes the normalized, dated factory calibration embedded in the original photos.</summary>
    public static string CreateFactorySignature(string calibrationDate, FlightCameraLens factoryLens)
    {
        factoryLens.Validate();
        return CameraCalibrationFormat.Hash(new FactoryCalibration(
            CameraCalibrationFormat.Text(calibrationDate, nameof(calibrationDate)), factoryLens));
    }

    private sealed record FactoryCalibration(string CalibrationDate, FlightCameraLens Lens);
}

public enum FlightCameraProjection { Perspective, Brown }

/// <summary>Focal lengths and centre-relative principal point offsets are in units of the longest original image side.</summary>
public sealed record FlightCameraLens(FlightCameraProjection Projection, double FocalX, double FocalY,
    double PrincipalX = 0, double PrincipalY = 0, double K1 = 0, double K2 = 0, double K3 = 0,
    double P1 = 0, double P2 = 0)
{
    public Dictionary<string, object> ToOpenSfmCameraModel(FlightCameraCalibrationKey key)
    {
        Validate();
        key = key.Normalize();
        var model = new Dictionary<string, object>
        {
            ["width"] = key.Width, ["height"] = key.Height, ["k1"] = K1, ["k2"] = K2
        };
        if (Projection == FlightCameraProjection.Perspective)
        {
            model["projection_type"] = "perspective";
            model["focal"] = FocalX;
            return model;
        }

        model["projection_type"] = "brown";
        model["focal_x"] = FocalX;
        model["focal_y"] = FocalY;
        model["c_x"] = PrincipalX;
        model["c_y"] = PrincipalY;
        model["k3"] = K3;
        model["p1"] = P1;
        model["p2"] = P2;
        return model;
    }

    internal void Validate()
    {
        if (!Enum.IsDefined(Projection) || !double.IsFinite(FocalX) || !double.IsFinite(FocalY) || FocalX <= 0 || FocalY <= 0 ||
            !double.IsFinite(PrincipalX) || !double.IsFinite(PrincipalY) || !double.IsFinite(K1) || !double.IsFinite(K2) ||
            !double.IsFinite(K3) || !double.IsFinite(P1) || !double.IsFinite(P2))
            throw new InvalidDataException("Camera intrinsics must be finite, with positive focal lengths and a supported projection.");
        if (Projection == FlightCameraProjection.Perspective &&
            (FocalX != FocalY || PrincipalX != 0 || PrincipalY != 0 || K3 != 0 || P1 != 0 || P2 != 0))
            throw new InvalidDataException("Perspective optics require equal focal axes, a centred principal point and only K1/K2 distortion.");
    }
}

public sealed record FlightCameraCalibrationSource(string Engine, string EngineVersion, string SourceRevisionSha256,
    string PhotoRosterSha256, string Reference, string? Description = null)
{
    internal FlightCameraCalibrationSource Normalize() => this with
    {
        Engine = CameraCalibrationFormat.Text(Engine, nameof(Engine)),
        EngineVersion = CameraCalibrationFormat.Text(EngineVersion, nameof(EngineVersion)),
        SourceRevisionSha256 = CameraCalibrationFormat.Digest(SourceRevisionSha256, nameof(SourceRevisionSha256)),
        PhotoRosterSha256 = CameraCalibrationFormat.Digest(PhotoRosterSha256, nameof(PhotoRosterSha256)),
        Reference = CameraCalibrationFormat.Text(Reference, nameof(Reference)),
        Description = CameraCalibrationFormat.OptionalText(Description, nameof(Description))
    };
}

public enum FlightCameraEvidenceKind { TrainingOnly, InternalOverlap, CompatibilityBenchmark, IndependentCheckpoints }

public sealed record FlightCameraCalibrationMetrics(FlightCameraEvidenceKind EvidenceKind, int InputPhotos, int RegisteredPhotos,
    int? ExpectedChecks = null, int? ScoredChecks = null, int? PassingChecks = null, double? HorizontalRmsMetres = null,
    double? VerticalRmsMetres = null, double? MedianReprojectionPixels = null, string? EvidenceSha256 = null,
    string? ValidationPhotoRosterSha256 = null)
{
    internal FlightCameraCalibrationMetrics Normalize()
    {
        if (!Enum.IsDefined(EvidenceKind) || InputPhotos <= 0 || RegisteredPhotos < 0 || RegisteredPhotos > InputPhotos ||
            ExpectedChecks < 0 || ScoredChecks < 0 || PassingChecks < 0 ||
            (ScoredChecks is int scored && (ExpectedChecks is not int expected || scored > expected)) ||
            (PassingChecks is int passing && (ScoredChecks is not int count || passing > count)) ||
            !NonNegative(HorizontalRmsMetres) || !NonNegative(VerticalRmsMetres) || !NonNegative(MedianReprojectionPixels))
            throw new InvalidDataException("Camera calibration metrics have inconsistent counts or invalid residuals.");
        return this with
        {
            EvidenceSha256 = EvidenceSha256 is null ? null : CameraCalibrationFormat.Digest(EvidenceSha256, nameof(EvidenceSha256)),
            ValidationPhotoRosterSha256 = ValidationPhotoRosterSha256 is null ? null :
                CameraCalibrationFormat.Digest(ValidationPhotoRosterSha256, nameof(ValidationPhotoRosterSha256))
        };
    }

    internal void RequireIndependentValidation(string trainingPhotoRosterSha256)
    {
        if (EvidenceKind != FlightCameraEvidenceKind.IndependentCheckpoints || EvidenceSha256 is null ||
            ValidationPhotoRosterSha256 is null || ValidationPhotoRosterSha256 == trainingPhotoRosterSha256 ||
            ExpectedChecks is not > 0 || ScoredChecks is not > 0 || HorizontalRmsMetres is null || VerticalRmsMetres is null)
            throw new InvalidDataException("Approval requires reviewed independent checkpoint evidence from a separate photo roster, with horizontal and vertical results.");
    }

    private static bool NonNegative(double? value) => value is not double number || (double.IsFinite(number) && number >= 0);
}

public sealed record FlightCameraCalibrationRevision(string RevisionId, FlightCameraCalibrationKey Key, FlightCameraLens Lens,
    FlightCameraCalibrationSource Source, FlightCameraCalibrationMetrics Metrics, string CreatedBy, DateTimeOffset CreatedUtc)
{
    [JsonIgnore] internal FlightCameraCalibrationApproval? VerifiedApproval { get; init; }

    [JsonIgnore] internal bool HasVerifiedApproval => VerifiedApproval?.RevisionId == RevisionId &&
        FlightCameraCalibrationLibrary.HasOriginalContent(this);
}

public sealed record FlightCameraCalibrationApproval(string RevisionId, string Reviewer, string Reason, DateTimeOffset ReviewedUtc,
    FlightCameraCalibrationMetrics IndependentEvidence);

public sealed record FlightCameraCalibrationEntry(FlightCameraCalibrationRevision Revision, FlightCameraCalibrationApproval? Approval)
{
    public bool Approved => Approval is not null;
}

public sealed record FlightCameraCalibrationPin(FlightCameraCalibrationKey Key, string RevisionId, string Reviewer, string Reason,
    DateTimeOffset PinnedUtc, int Sequence, string? PreviousPinSha256);

internal static class CameraCalibrationFormat
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal static string Hash<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));

    internal static string Text(string? value, string field)
    {
        string? result = value?.Trim();
        if (string.IsNullOrWhiteSpace(result) || result.Length > 4096 || result.Any(char.IsControl))
            throw new InvalidDataException($"{field} requires nonempty text without control characters.");
        return result;
    }

    internal static string? OptionalText(string? value, string field) => value is null ? null : Text(value, field);

    internal static string Digest(string? value, string field)
    {
        if (value?.Length != 64 || value.Any(ch => !char.IsAsciiHexDigit(ch)))
            throw new InvalidDataException($"{field} requires a SHA-256 digest.");
        return value.ToLowerInvariant();
    }

    internal static DateTimeOffset Utc(DateTimeOffset value, string field)
    {
        if (value == default)
            throw new InvalidDataException($"{field} requires a timestamp.");
        return value.ToUniversalTime();
    }
}
