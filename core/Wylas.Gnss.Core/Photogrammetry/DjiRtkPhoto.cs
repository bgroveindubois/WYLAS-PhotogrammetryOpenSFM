using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace Wylas.Gnss.Core.Photogrammetry;

public enum DjiRtkFix { Missing, NoPosition, Autonomous, Float, Fixed, Unrecognized }

/// <summary>Camera-reported gimbal angles in the DJI NED ZYX convention.</summary>
public sealed record DjiCameraOrientation(double YawDegrees, double PitchDegrees, double RollDegrees);

/// <summary>Numeric JPEG position fields interpreted under the project's declared reference.</summary>
public sealed record RtkPhotoPosition(double LongitudeDegrees, double LatitudeDegrees, double EllipsoidHeightMetres);

/// <summary>Metadata from an original DJI Matrice 4E wide-camera JPEG. The reported sigmas are not independent accuracy.</summary>
public sealed record DjiRtkPhoto(
    string? CameraModel, string? CameraSerialNumber, int Width, int Height, DateTimeOffset? CaptureUtc,
    double? LongitudeDegrees, double? LatitudeDegrees, double? EllipsoidHeightMetres, int? RtkFlag,
    DjiRtkFix Fix, int? SurveyingMode, double? EastSigmaMetres, double? NorthSigmaMetres, double? UpSigmaMetres,
    DjiCameraOrientation? Orientation, IReadOnlyList<string> Issues)
{
    private const int MaximumHeaderLength = 4 * 1024 * 1024;
    private const string WideCameraModel = "DJI Matrice 4E";
    private const double AgreementDegrees = 0.00000005;
    private const double AgreementMetres = 0.002;
    internal const string RawHeightDisagreement = "EXIF and DJI XMP height values disagree before applying a declared height reference.";
    private static readonly XNamespace Dji = "http://www.dji.com/drone-dji/1.0/";
    private static readonly string[] ExposureFormats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss"];

    [JsonInclude] public string? AltitudeType { get; private init; }
    [JsonInclude] public double? ReportedAbsoluteAltitudeMetres { get; private init; }
    [JsonInclude] public string? ExifMapDatum { get; private init; }
    [JsonInclude] public int? ExifOrientation { get; private init; }
    [JsonInclude] public string? RawRtkFlag { get; private init; }
    [JsonInclude] public RtkPhotoPosition? ExifPosition { get; private init; }

    /// <summary>Eligibility of the metadata alone. A source frame and operator accuracy limits are separate gates.</summary>
    public bool RtkMetadataEligible => Fix == DjiRtkFix.Fixed && Issues.Count == 0;

    internal bool RtkMetadataEligibleForHeightCheck => Fix == DjiRtkFix.Fixed &&
        Issues.All(issue => issue == RawHeightDisagreement);

    internal bool CorroboratesEllipsoidHeight(double height) =>
        AltitudeType == "RtkAlt" && EllipsoidHeightMetres is double nativeHeight &&
        Math.Abs(nativeHeight - height) <= AgreementMetres;

    internal bool MatchesSavedSource(DjiRtkPhoto stored) =>
        this with { Issues = stored.Issues, ExifPosition = stored.ExifPosition is null ? null : ExifPosition } == stored;

    public static DjiRtkPhoto Read(string path)
    {
        using var stream = File.OpenRead(path);
        return Read(stream);
    }

    /// <summary>Reads the JPEG header without decoding pixels or writing to the source.</summary>
    public static DjiRtkPhoto Read(Stream source) => Read(source, out _);

    internal static DjiRtkPhoto Read(Stream source, out DjiImagingMode imagingMode)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead || !source.CanSeek || source.Position != 0)
            throw new ArgumentException("Provide a readable, seekable JPEG stream positioned at its start.", nameof(source));
        try
        {
            var (width, height, xmp, exif) = ReadHeader(source);
            return ReadMetadata(width, height, xmp, exif, out imagingMode);
        }
        catch (Exception error) when (error is EndOfStreamException or XmlException)
        {
            throw new InvalidDataException("The JPEG metadata is incomplete or invalid.", error);
        }
    }

    private static (int Width, int Height, XElement? Xmp, ExifPhoto? Exif) ReadHeader(Stream source)
    {
        Span<byte> header = stackalloc byte[2];
        Span<byte> dimensions = stackalloc byte[5];
        source.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt16BigEndian(header) != 0xffd8)
            throw new InvalidDataException("The photo is not a JPEG.");
        int width = 0, height = 0;
        XElement? xmp = null;
        ExifPhoto? exif = null;
        while (source.Position < MaximumHeaderLength)
        {
            source.ReadExactly(header);
            if (header[0] != 0xff)
                throw new InvalidDataException("The JPEG marker stream is invalid.");
            int marker = header[1];
            while (marker == 0xff && source.Position < MaximumHeaderLength)
                marker = source.ReadByte();
            if (marker <= 0 || marker is 0x01 or >= 0xd0 and <= 0xd9 or 0xff)
                throw new InvalidDataException("The JPEG header contains an invalid or unsupported marker.");
            source.ReadExactly(header);
            int length = BinaryPrimitives.ReadUInt16BigEndian(header) - 2;
            if (length < 0 || source.Position + length > Math.Min(source.Length, MaximumHeaderLength))
                throw new InvalidDataException("The JPEG header exceeds the supported bounds.");
            if (marker == 0xda)
            {
                if (length < 6 || width == 0 || height == 0 || source.Position + length >= source.Length)
                    throw new InvalidDataException("The JPEG has incomplete image dimensions or scan data.");
                return (width, height, xmp, exif);
            }
            if (marker is 0xc0 or 0xc1 or 0xc2)
            {
                if (length < dimensions.Length || width != 0)
                    throw new InvalidDataException("The JPEG image dimension segment is incomplete or repeated.");
                source.ReadExactly(dimensions);
                height = BinaryPrimitives.ReadUInt16BigEndian(dimensions[1..3]);
                width = BinaryPrimitives.ReadUInt16BigEndian(dimensions[3..5]);
                if (width == 0 || height == 0)
                    throw new InvalidDataException("The JPEG image dimensions are invalid.");
                source.Seek(length - dimensions.Length, SeekOrigin.Current);
            }
            else if (marker == 0xe1)
            {
                byte[] segment = new byte[length];
                source.ReadExactly(segment);
                ReadOnlySpan<byte> prefix = "http://ns.adobe.com/xap/1.0/\0"u8;
                if (segment.AsSpan().StartsWith(prefix))
                {
                    if (xmp is not null)
                        throw new InvalidDataException("The JPEG contains multiple standard XMP packets.");
                    using var packet = new MemoryStream(segment, prefix.Length, segment.Length - prefix.Length);
                    using var xml = XmlReader.Create(packet, new XmlReaderSettings
                    {
                        DtdProcessing = DtdProcessing.Prohibit,
                        XmlResolver = null,
                        MaxCharactersInDocument = 65_536
                    });
                    xmp = XDocument.Load(xml).Root ?? throw new InvalidDataException("The JPEG XMP packet is empty.");
                }
                else if (segment.AsSpan().StartsWith("http://ns.adobe.com/xmp/extension/\0"u8))
                    throw new InvalidDataException("Extended XMP is outside the verified DJI metadata layout.");
                else if (segment.AsSpan().StartsWith("Exif\0\0"u8))
                {
                    if (exif is not null)
                        throw new InvalidDataException("The JPEG contains multiple EXIF packets.");
                    exif = new ExifTiff(segment.AsSpan(6)).Read();
                }
            }
            else
                source.Seek(length, SeekOrigin.Current);
        }
        throw new InvalidDataException("The JPEG header exceeds the supported bounds.");
    }

    private static DjiRtkPhoto ReadMetadata(int width, int height, XElement? xmp, ExifPhoto? exif,
        out DjiImagingMode imagingMode)
    {
        var issues = new List<string>();
        var fields = xmp is null
            ? new Dictionary<string, string?>(StringComparer.Ordinal)
            : ReadDjiFields(xmp, issues);
        string? Field(string key) => fields.GetValueOrDefault(key);
        string? model = Field("ProductName") ?? exif?.Model;
        string? serial = Field("CameraSerialNumber");
        imagingMode = new(Field("ImageSource"), Field("DewarpFlag") switch { "0" => false, "1" => true, _ => null },
            Field("DewarpData"));
        if (xmp is null)
            issues.Add("The JPEG has no standard DJI XMP packet.");
        if (model != WideCameraModel || Field("DroneModel") != "M4E" || Field("ImageSource") != "WideCamera")
            issues.Add("Only the documented DJI Matrice 4E wide-camera metadata profile has been verified.");
        if (string.IsNullOrWhiteSpace(serial))
            issues.Add("The DJI camera serial number is missing.");

        const DateTimeStyles utc = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        string? exposure = Field("UTCAtExposure");
        if (exposure?.EndsWith('Z') == true)
            exposure = exposure[..^1];
        DateTimeOffset? captureUtc = DateTimeOffset.TryParseExact(exposure, ExposureFormats,
            CultureInfo.InvariantCulture, utc, out var parsedUtc) ? parsedUtc : null;
        if (captureUtc is null)
            issues.Add("DJI UTCAtExposure is missing or invalid.");

        var lat = Number(Field("GpsLatitude"), -90, 90);
        var lon = Number(Field("GpsLongitude"), -180, 180);
        var absoluteHeight = Number(Field("AbsoluteAltitude"));
        string? altitudeType = Field("AltitudeType");
        var ellipsoid = altitudeType == "RtkAlt" ? absoluteHeight : null;
        if (altitudeType != "RtkAlt")
            issues.Add("The DJI altitude type is missing or differs from the verified RtkAlt profile.");
        if (lat is null || lon is null || absoluteHeight is null)
            issues.Add("DJI latitude, longitude, or absolute altitude is missing or invalid.");
        VerifyExif(exif, lat, lon, ellipsoid, issues);
        if (exif?.Orientation is < 1 or > 8)
            issues.Add("The EXIF orientation is outside the recognized range.");

        string? rawFlag = Field("RtkFlag");
        int? flag = Integer(rawFlag);
        var fix = flag switch
        {
            50 => DjiRtkFix.Fixed,
            16 => DjiRtkFix.Autonomous,
            0 => DjiRtkFix.NoPosition,
            >= 32 and <= 49 => DjiRtkFix.Float,
            _ when rawFlag is null => DjiRtkFix.Missing,
            _ => DjiRtkFix.Unrecognized
        };
        if (fix != DjiRtkFix.Fixed)
            issues.Add($"DJI RtkFlag does not establish a Fixed solution ({fix}).");
        int? surveyingMode = Integer(Field("SurveyingMode"));
        if (surveyingMode != 1)
            issues.Add("DJI SurveyingMode does not recommend this image for mapping.");
        if (Field("GpsStatus") != "RTK")
            issues.Add("The DJI GPS status does not corroborate RTK operation.");

        var east = Number(Field("RtkStdLon"), double.Epsilon);
        var north = Number(Field("RtkStdLat"), double.Epsilon);
        var up = Number(Field("RtkStdHgt"), double.Epsilon);
        if (east is null || north is null || up is null)
            issues.Add("A per-axis DJI RTK standard deviation is missing, nonpositive, or invalid.");

        var orientation = Number(Field("GimbalYawDegree"), -360, 360) is double yaw &&
            Number(Field("GimbalPitchDegree"), -180, 180) is double pitch &&
            Number(Field("GimbalRollDegree"), -180, 180) is double roll
            ? new DjiCameraOrientation(yaw, pitch, roll) : null;
        return new(model, serial, width, height, captureUtc, lon, lat, ellipsoid, flag, fix, surveyingMode,
            east, north, up, orientation, issues.AsReadOnly())
        {
            AltitudeType = altitudeType,
            ReportedAbsoluteAltitudeMetres = absoluteHeight,
            ExifMapDatum = exif?.MapDatum,
            ExifOrientation = exif?.Orientation,
            RawRtkFlag = rawFlag,
            ExifPosition = exif is { Longitude: double exifLon, Latitude: double exifLat, Height: double exifHeight }
                ? new(exifLon, exifLat, exifHeight) : null
        };
    }

    private static Dictionary<string, string?> ReadDjiFields(XElement xmp, List<string> issues)
    {
        var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
        var attributes = xmp.DescendantsAndSelf().Attributes().Where(value => value.Name.Namespace == Dji)
            .Select(value => (value.Name.LocalName, value.Value));
        var elements = xmp.DescendantsAndSelf().Where(value => value.Name.Namespace == Dji && !value.HasElements)
            .Select(value => (value.Name.LocalName, value.Value));
        foreach (var (name, value) in attributes.Concat(elements))
        {
            if (!fields.TryAdd(name, value))
            {
                issues.Add($"The DJI XMP field {name} is repeated.");
                fields[name] = null;
            }
        }
        return fields;
    }

    private static void VerifyExif(ExifPhoto? exif, double? lat, double? lon, double? height, List<string> issues)
    {
        if (exif is not { Make: "DJI", Model: "M4E", MapDatum: "WGS-84", PositionStatus: "A",
            Latitude: double exifLat, Longitude: double exifLon, Height: double exifHeight })
        {
            issues.Add("The JPEG lacks corroborating EXIF DJI M4E GPS metadata in the verified WGS-84 layout.");
            return;
        }
        if (lat is double djiLat && Math.Abs(djiLat - exifLat) > AgreementDegrees ||
            lon is double djiLon && Math.Abs(Math.IEEERemainder(djiLon - exifLon, 360)) > AgreementDegrees)
            issues.Add("EXIF and DJI XMP horizontal camera positions disagree beyond their metadata rounding.");
        if (height is double djiHeight && Math.Abs(djiHeight - exifHeight) > AgreementMetres)
            issues.Add(RawHeightDisagreement);
    }

    private static double? Number(string? value, double minimum = -double.MaxValue, double maximum = double.MaxValue) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
        double.IsFinite(parsed) && parsed >= minimum && parsed <= maximum ? parsed : null;

    private static int? Integer(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : null;

    private sealed record ExifPhoto(string? Make, string? Model, int? Orientation, string? MapDatum = null,
        string? PositionStatus = null, double? Latitude = null, double? Longitude = null, double? Height = null);

    private readonly ref struct ExifTiff
    {
        private readonly ReadOnlySpan<byte> data;
        private readonly bool littleEndian;

        public ExifTiff(ReadOnlySpan<byte> data)
        {
            this.data = data;
            littleEndian = data.StartsWith("II"u8);
            if (data.Length < 8 || (!littleEndian && !data.StartsWith("MM"u8)) || UInt16(2) != 42)
                throw new InvalidDataException("The EXIF TIFF header is invalid.");
        }

        public ExifPhoto Read()
        {
            int root = Validate(UInt32(4), 2);
            string? make = Ascii(root, 0x010f);
            string? model = Ascii(root, 0x0110);
            int? orientation = Value(root, 0x0112, 3, 1, 2) is int position ? UInt16(position) : null;
            if (Value(root, 0x8825, 4, 1, 4) is not int pointer)
                return new(make, model, orientation);
            int gps = Validate(UInt32(pointer), 2);
            return new(make, model, orientation, Ascii(gps, 18), Ascii(gps, 9), Angle(gps, 1, 'N', 'S', 90),
                Angle(gps, 3, 'E', 'W', 180), Altitude(gps));
        }

        private double? Angle(int gps, ushort key, char positive, char negative, int maximum)
        {
            if (Value(gps, key, 2, 2, 2) is not int reference ||
                Value(gps, (ushort)(key + 1), 5, 3, 8) is not int numeric)
                return null;
            uint direction = data[reference];
            double degrees = Rational(numeric);
            double minutes = Rational(numeric + 8);
            double seconds = Rational(numeric + 16);
            double magnitude = degrees + minutes / 60 + seconds / 3600;
            if ((direction != positive && direction != negative) || data[reference + 1] != 0 ||
                magnitude > maximum || minutes >= 60 || seconds >= 60)
                throw new InvalidDataException("The EXIF GPS angle is invalid.");
            return direction == negative ? -magnitude : magnitude;
        }

        private double? Altitude(int gps)
        {
            if (Value(gps, 5, 1, 1, 1) is not int reference || Value(gps, 6, 5, 1, 8) is not int numeric)
                return null;
            return data[reference] switch
            {
                0 => Rational(numeric),
                1 => -Rational(numeric),
                _ => throw new InvalidDataException("The EXIF GPS altitude reference is invalid.")
            };
        }

        private string? Ascii(int directory, ushort tag)
        {
            if (Entry(directory, tag) is not int entry)
                return null;
            int position = CheckedValue(entry, 2, null, 1, out int length);
            var bytes = data.Slice(position, length);
            if (bytes[^1] != 0)
                throw new InvalidDataException("An EXIF text field is missing its terminator.");
            return Encoding.ASCII.GetString(bytes.TrimEnd((byte)0));
        }

        private int? Value(int directory, ushort tag, ushort type, int count, int elementLength) =>
            Entry(directory, tag) is int entry ? CheckedValue(entry, type, count, elementLength, out _) : null;

        private int CheckedValue(int entry, ushort type, int? requiredCount, int elementLength, out int length)
        {
            uint count = UInt32(entry + 4);
            if (UInt16(entry + 2) != type || count == 0 || count > data.Length / elementLength ||
                requiredCount is int expected && count != expected)
                throw new InvalidDataException("An EXIF metadata entry has an unsupported type or length.");
            length = (int)count * elementLength;
            return length <= 4 ? entry + 8 : Validate(UInt32(entry + 8), length);
        }

        private int? Entry(int directory, ushort tag)
        {
            int count = UInt16(directory);
            _ = Validate((uint)directory, 6 + count * 12);
            int? result = null;
            for (int index = 0; index < count; index++)
            {
                int entry = directory + 2 + index * 12;
                if (UInt16(entry) != tag)
                    continue;
                if (result is not null)
                    throw new InvalidDataException("An EXIF metadata entry is repeated.");
                result = entry;
            }
            return result;
        }

        private double Rational(int position)
        {
            uint denominator = UInt32(position + 4);
            return denominator == 0
                ? throw new InvalidDataException("An EXIF GPS rational has a zero denominator.")
                : (double)UInt32(position) / denominator;
        }

        private int Validate(uint offset, int length)
        {
            if (offset < 8 || length > data.Length || offset > data.Length - length)
                throw new InvalidDataException("An EXIF offset is outside the TIFF metadata segment.");
            return (int)offset;
        }

        private ushort UInt16(int offset) => littleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]) : BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);

        private uint UInt32(int offset) => littleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]) : BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
    }
}
