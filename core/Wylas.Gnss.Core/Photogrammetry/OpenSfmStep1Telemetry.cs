using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Wylas.Gnss.Core.Photogrammetry;

public enum OpenSfmStep1WorkPhase
{
    ReadingMetadata, ReadingImage, ExtractingFeatures, Resection, Reconstruction, LocalCalibration,
    GlobalCalibration, RegistrationVerified
}

public enum OpenSfmStep1WorkState { Started, Completed }

/// <summary>Observed work from the pinned OpenSfM log or the finished stage's output artifacts.</summary>
/// <remarks>Bundle events give a block count, without identifying its member cameras. A resection or grower event is provisional.</remarks>
public sealed record OpenSfmStep1WorkProgress(OpenSfmStep1WorkPhase Phase, OpenSfmStep1WorkState State,
    string? ImageName = null, int? CameraCount = null);

internal sealed class OpenSfmStep1Telemetry(IEnumerable<string> images, IProgress<OpenSfmStep1WorkProgress> progress)
{
    private static readonly string[] LoggedCommands = ["extract_metadata", "detect_features", "reconstruct"];
    private readonly HashSet<string> roster = new(images, StringComparer.Ordinal);

    internal Action<string>? Observe(string command) => LoggedCommands.Contains(command, StringComparer.Ordinal)
        ? line => ReadLog(command, line) : null;

    internal void ReadLog(string command, string line)
    {
        if (!line.AsSpan(Math.Min(23, line.Length)).StartsWith(" INFO: ", StringComparison.Ordinal) ||
            !DateTime.TryParseExact(line.AsSpan(0, 23), "yyyy-MM-dd HH:mm:ss,fff", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _))
            return;
        string message = line[30..];
        switch (command)
        {
            case "extract_metadata":
                const string metadataPrefix = "Extracting EXIF for ";
                if (message.StartsWith(metadataPrefix, StringComparison.Ordinal))
                    ReportPhoto(OpenSfmStep1WorkPhase.ReadingMetadata, OpenSfmStep1WorkState.Started, message[metadataPrefix.Length..]);
                break;
            case "detect_features":
                ReadFeatureLog(message);
                break;
            case "reconstruct":
                ReadReconstructionLog(message);
                break;
        }
    }

    private void ReadFeatureLog(string message)
    {
        const string readPrefix = "Reading data for image ";
        const string queueSuffix = " (queue-size=";
        int queueIndex = message.LastIndexOf(queueSuffix, StringComparison.Ordinal);
        if (message.StartsWith(readPrefix, StringComparison.Ordinal) && queueIndex > readPrefix.Length && message.EndsWith(')') &&
            int.TryParse(message.AsSpan(queueIndex + queueSuffix.Length, message.Length - queueIndex - queueSuffix.Length - 1),
                NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            ReportPhoto(OpenSfmStep1WorkPhase.ReadingImage, OpenSfmStep1WorkState.Started, message[readPrefix.Length..queueIndex]);
            return;
        }

        const string extractPrefix = "Extracting ";
        const string featureMarker = " features for image ";
        int marker = message.IndexOf(featureMarker, StringComparison.Ordinal);
        if (!message.StartsWith(extractPrefix, StringComparison.Ordinal) || marker <= extractPrefix.Length ||
            !message[extractPrefix.Length..marker].All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_'))
            return;
        string image = message[(marker + featureMarker.Length)..];
        ReportPhoto(OpenSfmStep1WorkPhase.ReadingImage, OpenSfmStep1WorkState.Completed, image);
        ReportPhoto(OpenSfmStep1WorkPhase.ExtractingFeatures, OpenSfmStep1WorkState.Started, image);
    }

    private void ReadReconstructionLog(string message)
    {
        const string bootstrap = "Starting reconstruction with ";
        if (message.StartsWith(bootstrap, StringComparison.Ordinal))
        {
            ReportBootstrapPair(message[bootstrap.Length..]);
            return;
        }

        const string inlierMarker = " resection inliers: ";
        int marker = message.LastIndexOf(inlierMarker, StringComparison.Ordinal);
        if (marker > 0)
        {
            var counts = message.AsSpan(marker + inlierMarker.Length);
            int slash = counts.IndexOf(" / ", StringComparison.Ordinal);
            if (slash > 0 && int.TryParse(counts[..slash], NumberStyles.None, CultureInfo.InvariantCulture, out int inliers) &&
                int.TryParse(counts[(slash + 3)..], NumberStyles.None, CultureInfo.InvariantCulture, out int observations) &&
                inliers <= observations)
                ReportPhoto(OpenSfmStep1WorkPhase.Resection, OpenSfmStep1WorkState.Completed, message[..marker]);
            return;
        }

        const string added = "Adding ";
        const string reconstruction = " to the reconstruction";
        if (message.StartsWith(added, StringComparison.Ordinal) && message.EndsWith(reconstruction, StringComparison.Ordinal) &&
            message.Length > added.Length + reconstruction.Length)
        {
            string image = message[added.Length..^reconstruction.Length];
            // The native message also uses this separator for a rig member list. Do not guess membership.
            if (!image.Contains(" and ", StringComparison.Ordinal))
                ReportPhoto(OpenSfmStep1WorkPhase.Reconstruction, OpenSfmStep1WorkState.Completed, image);
            return;
        }

        if (message.StartsWith("Ran LOCAL bundle in ", StringComparison.Ordinal))
            ReportBundle(OpenSfmStep1WorkPhase.LocalCalibration, message);
        else if (message.StartsWith("Ran GLOBAL bundle in ", StringComparison.Ordinal))
            ReportBundle(OpenSfmStep1WorkPhase.GlobalCalibration, message);
    }

    private void ReportBootstrapPair(string names)
    {
        const string separator = " and ";
        string? first = null, second = null;
        for (int index = names.IndexOf(separator, StringComparison.Ordinal); index >= 0;
            index = names.IndexOf(separator, index + separator.Length, StringComparison.Ordinal))
        {
            string left = names[..index], right = names[(index + separator.Length)..];
            if (left == right || !roster.Contains(left) || !roster.Contains(right))
                continue;
            if (first is not null)
                return;
            first = left;
            second = right;
        }
        if (first is not null && second is not null)
        {
            progress.Report(new(OpenSfmStep1WorkPhase.Reconstruction, OpenSfmStep1WorkState.Started, first));
            progress.Report(new(OpenSfmStep1WorkPhase.Reconstruction, OpenSfmStep1WorkState.Started, second));
        }
    }

    private void ReportBundle(OpenSfmStep1WorkPhase phase, string message)
    {
        const string durationEnd = " secs.";
        int duration = message.IndexOf(durationEnd, StringComparison.Ordinal);
        if (duration < 0)
            return;
        var counts = message.AsSpan(duration + durationEnd.Length).TrimStart();
        int? cameraCount = null;
        if (counts.StartsWith("with ", StringComparison.Ordinal))
        {
            int slash = counts.IndexOf('/');
            if (slash > 5 && int.TryParse(counts[5..slash], NumberStyles.None, CultureInfo.InvariantCulture, out int count))
                cameraCount = count;
        }
        progress.Report(new(phase, OpenSfmStep1WorkState.Completed, CameraCount: cameraCount));
    }

    internal async Task ObserveStageArtifactsAsync(string command, string run, CancellationToken token)
    {
        if (command is not ("extract_metadata" or "detect_features"))
            return;
        foreach (string image in roster.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (command == "extract_metadata")
            {
                if (await HasArtifactAsync(Path.Combine(run, "exif", image + ".exif"), null, token).ConfigureAwait(false))
                    ReportPhoto(OpenSfmStep1WorkPhase.ReadingMetadata, OpenSfmStep1WorkState.Completed, image);
            }
            else if (await HasArtifactAsync(Path.Combine(run, "reports", "features", image + ".json"), image, token).ConfigureAwait(false))
                ReportPhoto(OpenSfmStep1WorkPhase.ExtractingFeatures, OpenSfmStep1WorkState.Completed, image);
        }
    }

    private static async Task<bool> HasArtifactAsync(string path, string? featureImage, CancellationToken token)
    {
        try
        {
            await using var file = File.OpenRead(path);
            if (file.Length is <= 0 or > 64 * 1024)
                return false;
            using var document = await JsonDocument.ParseAsync(file, cancellationToken: token).ConfigureAwait(false);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            return featureImage is null ? root.TryGetProperty("camera", out _) :
                root.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.String && image.GetString() == featureImage &&
                root.TryGetProperty("num_features", out var features) && features.ValueKind == JsonValueKind.Number &&
                features.TryGetInt32(out int count) && count >= 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Lack of confirmed telemetry does not change the engine result or its existing validation.
            return false;
        }
    }

    internal void ObserveVerifiedRegistration(string[]? unregisteredImages, int registeredCount)
    {
        var missing = new HashSet<string>(unregisteredImages ?? [], StringComparer.Ordinal);
        if (!missing.IsSubsetOf(roster) || registeredCount != roster.Count - missing.Count)
            return;
        foreach (string image in roster.Where(image => !missing.Contains(image)).Order(StringComparer.Ordinal))
            ReportPhoto(OpenSfmStep1WorkPhase.RegistrationVerified, OpenSfmStep1WorkState.Completed, image);
    }

    private void ReportPhoto(OpenSfmStep1WorkPhase phase, OpenSfmStep1WorkState state, string image)
    {
        if (roster.Contains(image))
            progress.Report(new(phase, state, image));
    }

    internal static async Task CopyLogAsync(Stream source, Stream destination, Action<string> observe, CancellationToken token)
    {
        const int maximumLine = 16 * 1024;
        var buffer = new byte[32 * 1024];
        using var line = new MemoryStream();
        bool discard = false;
        for (int count; (count = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0;)
        {
            await destination.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            int begin = 0;
            while (begin < count)
            {
                int newline = Array.IndexOf(buffer, (byte)'\n', begin, count - begin);
                int end = newline >= 0 ? newline : count;
                if (!discard && line.Length + end - begin <= maximumLine)
                    line.Write(buffer, begin, end - begin);
                else
                    discard = true;
                if (newline >= 0)
                {
                    EmitLine();
                    line.SetLength(0);
                    discard = false;
                }
                begin = end + 1;
            }
        }
        if (line.Length > 0)
            EmitLine();

        void EmitLine()
        {
            if (discard)
                return;
            byte[] bytes = line.GetBuffer();
            int length = (int)line.Length;
            if (length != 0 && bytes[length - 1] == '\r')
                length--;
            observe(Encoding.UTF8.GetString(bytes, 0, length));
        }
    }
}
