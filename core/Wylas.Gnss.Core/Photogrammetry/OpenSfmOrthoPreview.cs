using System.Buffers.Binary;
using System.Text.Json;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

/// <summary>A map display tile made from a rendered cluster or composite with transparent no-data cells.</summary>
public sealed record PhotogrammetryOrthoPreviewTile(string Id, byte[] Png,
    ProjectMapPosition UpperLeft, ProjectMapPosition UpperRight, ProjectMapPosition LowerLeft,
    ProjectMapPosition LowerRight, bool Composited);

internal static class OpenSfmOrthoPreview
{
    private const string Prefix = "WYLAS_ORTHO_PREVIEW ";
    private const string FileName = "ortho_preview.py";
    private const string PreviewDirectory = "ortho-preview";
    private const int MaximumPngBytes = 300 * 1024;
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];

    internal static async Task<string> PrepareFusionAsync(string run, CancellationToken token)
    {
        string path = Path.Combine(run, "engine-logs", FileName);
        await using var resource = typeof(OpenSfmOrthoPreview).Assembly.GetManifestResourceStream(
            $"Wylas.Gnss.Core.Photogrammetry.{FileName}")
            ?? throw new InvalidOperationException("The installed orthomosaic preview adapter is missing.");
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await resource.CopyToAsync(output, token).ConfigureAwait(false);
        return path;
    }

    internal static PhotogrammetryOrthoPreviewTile? ReadTile(string run, string stderrLine)
    {
        if (!stderrLine.StartsWith(Prefix, StringComparison.Ordinal) || stderrLine.Length > 1024)
            return null;

        try
        {
            using var message = JsonDocument.Parse(stderrLine[Prefix.Length..], new JsonDocumentOptions { MaxDepth = 8 });
            var item = message.RootElement;
            string? id = item.GetProperty("id").GetString();
            bool composite = item.GetProperty("composited").GetBoolean();
            if (id is not { Length: <= 48 } || !id.StartsWith(composite ? "merge-" : "fusion-", StringComparison.Ordinal) ||
                id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                return null;
            var corners = item.GetProperty("corners");
            if (corners.GetArrayLength() != 4)
                return null;
            var positions = corners.EnumerateArray().Select(corner =>
                new ProjectMapPosition(corner[0].GetDouble(), corner[1].GetDouble())).ToArray();
            if (positions.Any(spot => !spot.Valid))
                return null;

            string path = Path.Combine(run, PreviewDirectory, id + ".png");
            if ((File.GetAttributes(Path.GetDirectoryName(path)!) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return null;
            using var file = File.OpenRead(path);
            if (file.Length is < 33 or > MaximumPngBytes)
                return null;
            byte[] png = new byte[(int)file.Length];
            file.ReadExactly(png);
            if (!png.AsSpan().StartsWith(PngSignature) || !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
                BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4)) is 0 or > 256 ||
                BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4)) is 0 or > 256)
                return null;
            return new(id, png, positions[0], positions[1], positions[2], positions[3], composite);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException or ArgumentOutOfRangeException or FormatException)
        {
            // Preview evidence never governs the raster worker exit or acceptance.
            return null;
        }
    }
}
