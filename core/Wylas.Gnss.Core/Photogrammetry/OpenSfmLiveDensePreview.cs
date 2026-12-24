using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed record PhotogrammetryDensePreviewPoint(double Longitude, double Latitude, byte Red, byte Green, byte Blue);

/// <summary>Samples the pinned OpenSfM fusion format without scanning or re-indexing the dense product.</summary>
internal static class OpenSfmLiveDensePreview
{
    private const int RowSize = 28;
    private const int Blocks = 32;
    private const int RowsPerBlock = 24;
    private const string HeaderTail = "property float x\nproperty float y\nproperty float z\nproperty float nx\n" +
        "property float ny\nproperty float nz\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nproperty uchar class\nend_header\n";

    public static IReadOnlyList<PhotogrammetryDensePreviewPoint> ReadCompletedBatch(string run, int unit, string geographicCrs)
    {
        try
        {
            string path = Path.Combine(run, "undistorted", "depthmaps", $"fused_batch_{unit:0000}.ply");
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> probe = stackalloc byte[512];
            string header = Encoding.ASCII.GetString(probe[..input.ReadAtLeast(probe, probe.Length, throwOnEndOfStream: false)]);
            const string prefix = "ply\nformat binary_little_endian 1.0\nelement vertex ";
            int end = header.IndexOf(HeaderTail, StringComparison.Ordinal);
            if (!header.StartsWith(prefix, StringComparison.Ordinal) || end <= prefix.Length ||
                !long.TryParse(header.AsSpan(prefix.Length, end - prefix.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out long count) ||
                count <= 0 || count > long.MaxValue / RowSize)
                return [];
            long offset = end + HeaderTail.Length;
            if (input.Length - offset != count * RowSize)
                return [];

            using var reference = File.OpenRead(Path.Combine(run, "reference_lla.json"));
            if (reference.Length is <= 0 or > 4096)
                return [];
            using var json = JsonDocument.Parse(reference);
            var root = json.RootElement;
            var origin = new FlightTagCoordinate(root.GetProperty("longitude").GetDouble(),
                root.GetProperty("latitude").GetDouble(), root.GetProperty("altitude").GetDouble());
            var convert = OpenSfmCalibrationReview.CreateEnuToGeographic(origin, geographicCrs);
            var samples = new List<PhotogrammetryDensePreviewPoint>(Blocks * RowsPerBlock);
            Span<byte> block = stackalloc byte[RowsPerBlock * RowSize];
            int groups = (int)Math.Min(Blocks, (count + RowsPerBlock - 1) / RowsPerBlock);
            for (int group = 0; group < groups; group++)
            {
                long first = group * (count / groups);
                if (group > 0 && count <= Blocks * RowsPerBlock)
                    first = group * RowsPerBlock;
                int length = (int)Math.Min(RowsPerBlock, count - first) * RowSize;
                input.Position = offset + first * RowSize;
                input.ReadExactly(block[..length]);
                for (int row = 0; row < length; row += RowSize)
                {
                    float x = BinaryPrimitives.ReadSingleLittleEndian(block[row..]);
                    float y = BinaryPrimitives.ReadSingleLittleEndian(block[(row + 4)..]);
                    float z = BinaryPrimitives.ReadSingleLittleEndian(block[(row + 8)..]);
                    if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                        continue;
                    var point = convert(new(x, y, z));
                    if (double.IsFinite(point.Longitude) && double.IsFinite(point.Latitude))
                        samples.Add(new(point.Longitude, point.Latitude, block[row + 24], block[row + 25], block[row + 26]));
                }
            }
            return samples;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            // Preview data may be absent or unsupported. Processing and its receipts remain authoritative.
            return [];
        }
    }
}
