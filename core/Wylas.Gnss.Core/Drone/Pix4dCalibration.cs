using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Wylas.Gnss.Core.Drone;

public readonly record struct Pix4dPixel(double X, double Y);

public readonly record struct Pix4dPoint3(double X, double Y, double Z)
{
    internal bool Finite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);
    internal double Length => Math.Sqrt(Dot(this));
    internal double Dot(Pix4dPoint3 other) => X * other.X + Y * other.Y + Z * other.Z;
    internal Pix4dPoint3 Cross(Pix4dPoint3 other) =>
        new(Y * other.Z - Z * other.Y, Z * other.X - X * other.Z, X * other.Y - Y * other.X);

    public static Pix4dPoint3 operator +(Pix4dPoint3 a, Pix4dPoint3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Pix4dPoint3 operator -(Pix4dPoint3 a, Pix4dPoint3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Pix4dPoint3 operator *(Pix4dPoint3 value, double by) => new(value.X * by, value.Y * by, value.Z * by);
}

public sealed record Pix4dMatchedPhoto(string ImageName, string? PhotoPath, int Width, int Height, string? Issue);

public sealed record Pix4dCameraImage(string ImageName, int Width, int Height);

/// <summary>PIX4Dmapper optimized perspective calibration for the original, full-resolution image pixels.</summary>
public sealed partial class Pix4dCalibration
{
    public const string CameraExportSuffix = "_calibrated_camera_parameters.txt";
    private const double RotationTolerance = 1e-6;
    private readonly IReadOnlyDictionary<string, Camera> cameras;

    public string CameraExportPath { get; }
    public string OutputCrsWkt { get; }
    public int? DeclaredProjectedEpsg { get; }
    public Pix4dPoint3 OutputOffset { get; }
    public string Sha256 { get; }
    public int ExternalCentersChecked { get; }
    public IReadOnlyList<string> ImageNames { get; }

    private Pix4dCalibration(string path, string crs, Pix4dPoint3 offset, string sha256, int centersChecked,
        Dictionary<string, Camera> cameras)
    {
        CameraExportPath = path;
        OutputCrsWkt = crs;
        var epsg = ProjectedEpsgRegex().Match(crs);
        DeclaredProjectedEpsg = epsg.Success && int.TryParse(epsg.Groups["code"].Value, out int code) ? code : null;
        OutputOffset = offset;
        Sha256 = sha256;
        ExternalCentersChecked = centersChecked;
        this.cameras = cameras;
        ImageNames = Array.AsReadOnly(cameras.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public static Pix4dCalibration Read(string cameraExportPath)
    {
        string path = Path.GetFullPath(cameraExportPath);
        if (!path.EndsWith(CameraExportSuffix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Select a PIX4Dmapper *{CameraExportSuffix} export from 1_initial/params.");
        string prefix = path[..^CameraExportSuffix.Length];
        byte[] cameraBytes = ReadExport(path);
        byte[] offsetBytes = ReadExport(prefix + "_offset.xyz");
        byte[] crsBytes = ReadExport(prefix + "_wkt.prj");
        string? externalPath = prefix + "_calibrated_external_camera_parameters.txt";
        byte[]? externalBytes = File.Exists(externalPath) ? ReadExport(externalPath) : null;

        string crs = Decode(crsBytes).Trim();
        if (!ProjectedCrsRegex().IsMatch(crs))
            throw new InvalidDataException("The PIX4Dmapper _wkt.prj sidecar must declare a projected output CRS.");
        var offset = Point(Numbers(Decode(offsetBytes), 3));

        var cameras = ReadCameras(cameraBytes, CancellationToken.None);
        int checkedCenters = externalBytes is null ? 0 : VerifyExternalCenters(externalBytes, offset, cameras);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in new[] { cameraBytes, offsetBytes, crsBytes, externalBytes })
            if (part is not null)
                hash.AppendData(SHA256.HashData(part));
        return new(path, crs, offset, Convert.ToHexStringLower(hash.GetHashAndReset()), checkedCenters, cameras);
    }

    internal static (string Sha256, long Length, DateTime LastWriteUtc, IReadOnlyList<Pix4dCameraImage> Cameras)
        InspectCameraExport(string path, CancellationToken token)
    {
        if (!path.EndsWith(CameraExportSuffix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Select a PIX4Dmapper *{CameraExportSuffix} export.");
        token.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(path);
        if (stream.Length is 0 or > MaximumExportBytes)
            throw new InvalidDataException("The camera export is empty or exceeds 128 MiB.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        var cameras = ReadCameras(bytes, token).Select(entry =>
            new Pix4dCameraImage(entry.Key, entry.Value.Width, entry.Value.Height)).ToArray();
        return (Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.LongLength,
            File.GetLastWriteTimeUtc(stream.SafeFileHandle), Array.AsReadOnly(cameras));
    }

    private static Dictionary<string, Camera> ReadCameras(byte[] cameraBytes, CancellationToken token)
    {
        string[] rows = Rows(cameraBytes);
        if (rows.Length < 17 || (rows.Length - 7) % 10 != 0 ||
            !Fields(rows[0]).SequenceEqual(["fileName", "imageWidth", "imageHeight"], StringComparer.OrdinalIgnoreCase) ||
            !rows[1].StartsWith("camera matrix K", StringComparison.OrdinalIgnoreCase) ||
            !rows[2].StartsWith("radial distortion", StringComparison.OrdinalIgnoreCase) ||
            !rows[3].StartsWith("tangential distortion", StringComparison.OrdinalIgnoreCase) ||
            !rows[4].StartsWith("camera position", StringComparison.OrdinalIgnoreCase) ||
            !rows[5].StartsWith("camera rotation", StringComparison.OrdinalIgnoreCase) ||
            !rows[6].StartsWith("camera model", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The PIX4Dmapper optimized camera export has an unsupported header or incomplete camera block.");

        var cameras = new Dictionary<string, Camera>(StringComparer.OrdinalIgnoreCase);
        for (int row = 7; row < rows.Length; row += 10)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var header = ImageRowRegex().Match(rows[row]);
                if (!header.Success || !int.TryParse(header.Groups["width"].Value, out int width) || width <= 0 ||
                    !int.TryParse(header.Groups["height"].Value, out int height) || height <= 0)
                    throw new InvalidDataException("Invalid image name or dimensions.");
                string name = ReadImageName(header.Groups["name"].Value);
                var k1 = Point(Numbers(rows[row + 1], 3));
                var k2 = Point(Numbers(rows[row + 2], 3));
                var k3 = Point(Numbers(rows[row + 3], 3));
                var radial = Point(Numbers(rows[row + 4], 3));
                var tangential = Numbers(rows[row + 5], 2);
                var center = Point(Numbers(rows[row + 6], 3));
                var r1 = Point(Numbers(rows[row + 7], 3));
                var r2 = Point(Numbers(rows[row + 8], 3));
                var r3 = Point(Numbers(rows[row + 9], 3));
                double intrinsicDet = k1.X * k2.Y - k1.Y * k2.X;
                if (!double.IsFinite(intrinsicDet) || intrinsicDet <= 1e-10 || k1.X <= 0 || k2.Y <= 0 ||
                    Math.Abs(k3.X) > 1e-8 || Math.Abs(k3.Y) > 1e-8 || Math.Abs(k3.Z - 1) > 1e-8)
                    throw new InvalidDataException("Unsupported perspective intrinsics.");
                if (Math.Abs(r1.Length - 1) > RotationTolerance || Math.Abs(r2.Length - 1) > RotationTolerance ||
                    Math.Abs(r3.Length - 1) > RotationTolerance || Math.Abs(r1.Dot(r2)) > RotationTolerance ||
                    Math.Abs(r2.Dot(r3)) > RotationTolerance || Math.Abs(r3.Dot(r1)) > RotationTolerance ||
                    Math.Abs(r1.Cross(r2).Dot(r3) - 1) > RotationTolerance)
                    throw new InvalidDataException("The rotation is outside the proper orthonormal tolerance.");
                if (!cameras.TryAdd(name, new(width, height, k1, k2, radial, tangential[0], tangential[1], center, r1, r2, r3)))
                    throw new InvalidDataException($"Duplicate calibrated photo name '{name}'. Choose a single flight calibration with unique photo names.");
            }
            catch (InvalidDataException error)
            {
                throw new InvalidDataException($"Camera block {(row - 7) / 10 + 1}. {error.Message}", error);
            }
        }

        return cameras;
    }

    public IReadOnlyList<Pix4dMatchedPhoto> MatchPhotos(string photosFolder)
    {
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, RecurseSubdirectories = true };
        var images = Directory.EnumerateFiles(Path.GetFullPath(photosFolder), "*", options).Where(IsJpeg)
            .ToLookup(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase);
        var stemCounts = ImageNames.ToLookup(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase);
        return ImageNames.Select(name =>
        {
            Camera camera = cameras[name];
            string stem = Path.GetFileNameWithoutExtension(name);
            string[] exact = images[stem].Where(path => Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            string[] candidates = exact.Length > 0 || stemCounts[stem].Count() > 1 ? exact : images[stem].ToArray();
            if (!IsJpeg(name))
                return new Pix4dMatchedPhoto(name, null, camera.Width, camera.Height, "Only original JPEGs are supported.");
            return candidates.Length == 1
                ? new Pix4dMatchedPhoto(name, candidates[0], camera.Width, camera.Height, null)
                : new Pix4dMatchedPhoto(name, null, camera.Width, camera.Height, candidates.Length == 0
                    ? "Original JPEG missing from the selected flight folder."
                    : "Multiple JPEGs match within the selected flight folder.");
        }).ToArray();
    }

    /// <summary>Return raw, upper-left image pixels for a visible point in the calibration's output frame.</summary>
    public Pix4dPixel? Project(string imageName, Pix4dPoint3 outputPoint) =>
        cameras.TryGetValue(imageName, out var camera) ? camera.Project(outputPoint - OutputOffset) : null;

    internal Camera GetCamera(string imageName) => cameras.TryGetValue(imageName, out Camera? camera) ? camera
        : throw new InvalidDataException($"Photo '{imageName}' is absent from this PIX4Dmapper calibration.");

    private static int VerifyExternalCenters(byte[] bytes, Pix4dPoint3 offset, IReadOnlyDictionary<string, Camera> cameras)
    {
        var centers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string row in Rows(bytes).Skip(1))
        {
            var match = ExternalCenterRowRegex().Match(row);
            if (!match.Success)
                throw new InvalidDataException("Invalid row in the PIX4Dmapper external camera coordinates sidecar.");
            string name = ReadImageName(match.Groups["name"].Value);
            if (!cameras.TryGetValue(name, out Camera? camera) || !centers.Add(name))
                throw new InvalidDataException($"Unexpected or repeated photo '{name}' in the PIX4Dmapper external camera coordinates sidecar.");
            var delta = Point(Numbers(match.Groups["xyz"].Value, 3)) - (camera.Center + offset);
            if (Math.Max(Math.Abs(delta.X), Math.Max(Math.Abs(delta.Y), Math.Abs(delta.Z))) > 1e-4)
                throw new InvalidDataException($"The PIX4Dmapper centered pose and offset disagree with the external coordinates for '{name}'.");
        }
        if (centers.Count == 0)
            throw new InvalidDataException("The PIX4Dmapper external camera coordinates sidecar supplies no usable centers.");
        return centers.Count;
    }

    private static string ReadImageName(string name)
    {
        string leaf = name.Trim().Trim('"').Replace('\\', '/').Split('/')[^1];
        return string.IsNullOrWhiteSpace(leaf) || leaf is "." or ".."
            ? throw new InvalidDataException("Missing calibrated photo name.") : leaf;
    }

    private static bool IsJpeg(string path) => Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg";

    private const int MaximumExportBytes = 128 * 1024 * 1024;

    private static byte[] ReadExport(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
            throw new InvalidDataException($"PIX4Dmapper calibration requires '{file.Name}' beside the camera export.");
        if (file.Length is 0 or > MaximumExportBytes)
            throw new InvalidDataException($"The PIX4Dmapper calibration file '{file.Name}' is empty or greater than 128 MB.");
        return File.ReadAllBytes(path);
    }

    private static string Decode(byte[] bytes) => Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
    private static string[] Rows(byte[] bytes) => Decode(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static string[] Fields(string row) => row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static double[] Numbers(string row, int length)
    {
        string[] fields = Fields(row);
        var values = new double[length];
        if (fields.Length != length)
            throw new InvalidDataException($"Expected {length} calibration values in one row.");
        for (int i = 0; i < length; i++)
            if (!double.TryParse(fields[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) || !double.IsFinite(values[i]))
                throw new InvalidDataException("The calibration contains an invalid or nonfinite number.");
        return values;
    }

    private static Pix4dPoint3 Point(double[] values) => new(values[0], values[1], values[2]);

    [GeneratedRegex(@"^(?<name>.+)\s+(?<width>\d+)\s+(?<height>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ImageRowRegex();

    [GeneratedRegex(@"^(?<name>.+)\s+(?<xyz>\S+\s+\S+\s+\S+)\s+\S+\s+\S+\s+\S+$", RegexOptions.CultureInvariant)]
    private static partial Regex ExternalCenterRowRegex();

    [GeneratedRegex(@"^(?:PROJCS\s*\[|PROJCRS\s*\[|EPSG:\d+$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProjectedCrsRegex();

    // Only match a root authority. A datum or axis identifier inside the WKT ends with at least two inner brackets.
    [GeneratedRegex(@"^(?:PROJCS|PROJCRS)\s*\[.*(?:AUTHORITY|ID)\s*\[\s*""EPSG""\s*,\s*""?(?<code>\d+)""?\s*\]\s*\]$|^EPSG:(?<code>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex ProjectedEpsgRegex();

    internal sealed record Camera(int Width, int Height, Pix4dPoint3 K1, Pix4dPoint3 K2,
        Pix4dPoint3 Radial, double P1, double P2, Pix4dPoint3 Center, Pix4dPoint3 R1, Pix4dPoint3 R2, Pix4dPoint3 R3)
    {
        internal Pix4dPixel? Project(Pix4dPoint3 centeredPoint)
        {
            var pixel = ProjectUnbounded(centeredPoint);
            return pixel is { } place && Contains(place) ? pixel : null;
        }

        internal Pix4dPixel? ProjectUnbounded(Pix4dPoint3 centeredPoint)
        {
            var delta = centeredPoint - Center;
            double depth = R3.Dot(delta);
            if (!(depth > 0) || !double.IsFinite(depth))
                return null;
            var lens = Distort(R1.Dot(delta) / depth, R2.Dot(delta) / depth);
            if (!lens.Monotonic)
                return null;
            var distorted = new Pix4dPoint3(lens.X, lens.Y, 1);
            return new Pix4dPixel(K1.Dot(distorted), K2.Dot(distorted));
        }

        internal Pix4dPoint3 Unproject(Pix4dPixel pixel)
        {
            if (!Contains(pixel))
                throw new InvalidDataException("Pick a pixel inside the full-size calibrated photo.");
            double dx = pixel.X - K1.Z, dy = pixel.Y - K2.Z;
            double determinant = K1.X * K2.Y - K1.Y * K2.X;
            double x = (K2.Y * dx - K1.Y * dy) / determinant, y = (K1.X * dy - K2.X * dx) / determinant;
            double targetX = x, targetY = y;
            // Invert the calibrated Brown distortion with its analytic Jacobian and a damped Newton step.
            for (int iteration = 0; iteration < 30; iteration++)
            {
                var lens = Distort(x, y);
                double errorX = lens.X - targetX, errorY = lens.Y - targetY;
                double residual = Math.Max(Math.Abs(errorX), Math.Abs(errorY));
                if (residual < 1e-12 && lens.Monotonic)
                    return R1 * x + R2 * y + R3;
                double jacobian = lens.XX * lens.YY - lens.XY * lens.XY;
                if (!double.IsFinite(jacobian) || Math.Abs(jacobian) < 1e-12)
                    break;
                double stepX = (lens.YY * errorX - lens.XY * errorY) / jacobian;
                double stepY = (lens.XX * errorY - lens.XY * errorX) / jacobian;
                bool improved = false;
                for (double step = 1; step >= 1d / 256; step /= 2)
                {
                    var candidate = Distort(x - step * stepX, y - step * stepY);
                    if (!(Math.Max(Math.Abs(candidate.X - targetX), Math.Abs(candidate.Y - targetY)) < residual))
                        continue;
                    x -= step * stepX;
                    y -= step * stepY;
                    improved = true;
                    break;
                }
                if (!improved)
                    break;
            }
            throw new InvalidDataException("The optimized lens distortion could not be inverted at this pixel.");
        }

        private bool Contains(Pix4dPixel pixel) => pixel.X >= 0 && pixel.X < Width && pixel.Y >= 0 && pixel.Y < Height;

        private (double X, double Y, double XX, double XY, double YY, bool Monotonic) Distort(double x, double y)
        {
            double r2 = x * x + y * y;
            double k = 1 + r2 * (Radial.X + r2 * (Radial.Y + r2 * Radial.Z));
            double slope = Radial.X + r2 * (2 * Radial.Y + r2 * 3 * Radial.Z);
            double xx = k + 2 * x * x * slope + 2 * P1 * y + 6 * P2 * x;
            double xy = 2 * x * y * slope + 2 * P1 * x + 2 * P2 * y;
            double yy = k + 2 * y * y * slope + 6 * P1 * y + 2 * P2 * x;
            return (x * k + 2 * P1 * x * y + P2 * (r2 + 2 * x * x),
                y * k + P1 * (r2 + 2 * y * y) + 2 * P2 * x * y, xx, xy, yy,
                k > 0 && k + 2 * r2 * slope > 0 && xx > 0 && xx * yy > xy * xy);
        }
    }
}
