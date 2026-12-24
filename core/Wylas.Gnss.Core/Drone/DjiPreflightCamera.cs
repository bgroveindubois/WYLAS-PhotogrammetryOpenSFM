using System.Buffers.Binary;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Wylas.Gnss.Core.Drone;

/// <summary>Raw DJI M4E wide-camera intrinsics and NED ZYX gimbal attitude from an original JPEG.</summary>
public sealed record DjiPreflightCamera(int Width, int Height, double Fx, double Fy, double Cx, double Cy,
    double K1, double K2, double K3, double P1, double P2, double GimbalYaw, double GimbalPitch, double GimbalRoll,
    string CalibrationDate)
{
    private const double Radians = Math.PI / 180;
    private static readonly XNamespace Dji = "http://www.dji.com/drone-dji/1.0/";

    public static DjiPreflightCamera Read(string path)
    {
        using var source = File.OpenRead(path);
        Span<byte> header = stackalloc byte[2];
        Span<byte> dimensions = stackalloc byte[5];
        source.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt16BigEndian(header) != 0xffd8)
            throw new InvalidDataException("The photo is not a JPEG.");
        int width = 0, height = 0;
        XElement? xmp = null;
        while (source.Position < source.Length)
        {
            source.ReadExactly(header);
            if (header[0] != 0xff)
                throw new InvalidDataException("The JPEG marker stream is invalid.");
            int marker = header[1];
            while (marker == 0xff)
                marker = source.ReadByte();
            if (marker is 0xda or 0xd9)
                break;
            if (marker <= 0 || marker == 0x01 || marker is >= 0xd0 and <= 0xd8)
                throw new InvalidDataException("The JPEG header contains an unsupported standalone marker.");
            source.ReadExactly(header);
            int length = BinaryPrimitives.ReadUInt16BigEndian(header) - 2;
            if (length < 0 || source.Position + length > source.Length || source.Position + length > 4 * 1024 * 1024)
                throw new InvalidDataException("The JPEG header exceeds the supported bounds.");
            if (marker is 0xc0 or 0xc1 or 0xc2)
            {
                if (length < dimensions.Length)
                    throw new InvalidDataException("The JPEG has an incomplete image size marker.");
                source.ReadExactly(dimensions);
                height = BinaryPrimitives.ReadUInt16BigEndian(dimensions[1..3]);
                width = BinaryPrimitives.ReadUInt16BigEndian(dimensions[3..5]);
                source.Seek(length - dimensions.Length, SeekOrigin.Current);
            }
            else if (marker == 0xe1)
            {
                byte[] bytes = new byte[length];
                source.ReadExactly(bytes);
                ReadOnlySpan<byte> prefix = "http://ns.adobe.com/xap/1.0/\0"u8;
                if (bytes.AsSpan().StartsWith(prefix))
                {
                    if (xmp is not null)
                        throw new InvalidDataException("Use a photo with one standard DJI XMP packet.");
                    using var xml = XmlReader.Create(new MemoryStream(bytes, prefix.Length, bytes.Length - prefix.Length),
                        new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65_536 });
                    xmp = XDocument.Load(xml).Root;
                }
            }
            else
                source.Seek(length, SeekOrigin.Current);
        }
        if (width is < 100 or > 12_000 || height is < 100 or > 12_000 || xmp is null)
            throw new InvalidDataException("Use a full-resolution DJI photo with standard XMP camera metadata.");
        if (Field("DroneModel") != "M4E" || Field("ImageSource") != "WideCamera" || Field("DewarpFlag") != "0")
            throw new InvalidDataException("Pre-Pix4D calibration currently requires an un-dewarped DJI M4E wide-camera JPEG.");
        var dewarp = Field("DewarpData").Split(';');
        if (dewarp.Length != 2 || !DateOnly.TryParseExact(dewarp[0], "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _))
            throw new InvalidDataException("The photo has no dated DJI lens calibration.");
        var lens = dewarp[1].Split(',').Select(Number).ToArray();
        if (lens.Length != 9 || lens[0] <= 0 || lens[1] <= 0 ||
            Math.Abs(lens[2]) >= width / 2.0 || Math.Abs(lens[3]) >= height / 2.0)
            throw new InvalidDataException("The DJI XMP lens calibration is invalid.");
        double yaw = Number(Field("GimbalYawDegree")), pitch = Number(Field("GimbalPitchDegree")), roll = Number(Field("GimbalRollDegree"));
        if (Math.Abs(yaw) > 360 || pitch is < -100 or > 30 || Math.Abs(roll) > 180)
            throw new InvalidDataException("The M4E gimbal attitude is outside the supported range.");
        return new(width, height, lens[0], lens[1], width / 2.0 + lens[2], height / 2.0 + lens[3],
            lens[4], lens[5], lens[8], lens[6], lens[7], yaw, pitch, roll, dewarp[0]);

        string Field(string key)
        {
            var name = Dji + key;
            var fields = xmp.DescendantsAndSelf().Attributes(name).Select(row => row.Value)
                .Concat(xmp.Descendants(name).Select(row => row.Value)).ToArray();
            return fields.Length == 1 ? fields[0] :
                throw new InvalidDataException($"The DJI XMP field {key} is missing or repeated.");
        }
    }

    internal Pix4dCalibration.Camera Geometry(Pix4dPoint3 centre)
    {
        (Pix4dPoint3 right, Pix4dPoint3 down, Pix4dPoint3 look) = Axes();
        return new(Width, Height, new(Fx, 0, Cx), new(0, Fy, Cy), new(K1, K2, K3), P1, P2, centre, right, down, look);
    }

    public Pix4dPixel? SuggestedPixel(Pix4dPoint3 localOffsetMetres) => Geometry(default).Project(localOffsetMetres);

    public (Pix4dPoint3 Right, Pix4dPoint3 Down, Pix4dPoint3 Look) Axes()
    {
        var (sy, cy) = Math.SinCos(GimbalYaw * Radians);
        var (sp, cp) = Math.SinCos(GimbalPitch * Radians);
        var (sr, cr) = Math.SinCos(GimbalRoll * Radians);
        // NED = Rz(yaw) Ry(pitch) Rx(roll) applied to forward, right and down camera-body axes.
        // Map camera axes to east, north, up. The raw pixel axes are right and down.
        return (Enu(cy * sp * sr - sy * cr, sy * sp * sr + cy * cr, cp * sr),
            Enu(cy * sp * cr + sy * sr, sy * sp * cr - cy * sr, cp * cr),
            Enu(cy * cp, sy * cp, -sp));
    }

    private static Pix4dPoint3 Enu(double north, double east, double down) => new(east, north, -down);

    private static double Number(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number)
            ? number : throw new InvalidDataException("The DJI XMP camera data contain a non-numeric parameter.");
}
