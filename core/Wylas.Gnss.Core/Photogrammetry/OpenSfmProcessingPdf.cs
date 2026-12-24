using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace Wylas.Gnss.Core.Photogrammetry;

internal static class OpenSfmProcessingPdf
{
    internal const string FileName = "studio-processing-report.pdf";
    private const string Resource = "Wylas.Gnss.Core.Photogrammetry.OpenSfmProcessingPdf.py";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static async Task<string> CreateAsync(OpenSfmInitialRuntime runtime, string engineReceiptPath, string reviewRoot,
        int stage, DateTimeOffset startedUtc, DateTimeOffset finishedUtc, OpenSfmResourceLimits? resources, CancellationToken token)
    {
        string engine = Path.GetDirectoryName(engineReceiptPath)!;
        string logFolder = Path.Combine(engine, "engine-logs");
        string script = Path.Combine(logFolder, "studio-processing-pdf.py");
        string input = Path.Combine(logFolder, "studio-processing-pdf-input.json");
        string output = Path.Combine(reviewRoot, FileName);
        string pending = output + ".pending";
        string? processor = OperatingSystem.IsWindows()
            ? Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string
            : null;
        var capacity = OpenSfmResourceLimits.Detect();
        var report = new
        {
            stage, StartedUtc = UtcSeconds(startedUtc), FinishedUtc = UtcSeconds(finishedUtc),
            wallSeconds = (finishedUtc - startedUtc).TotalSeconds, resources,
            Workstation = new { Processor = processor?.Trim(), capacity.LogicalProcessors, capacity.TotalRamGiB,
                Os = RuntimeInformation.OSDescription, Architecture = RuntimeInformation.OSArchitecture.ToString() }
        };
        await using (var resource = typeof(OpenSfmProcessingPdf).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException("The Studio processing PDF template is unavailable."))
        await using (var file = new FileStream(script, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await resource.CopyToAsync(file, token).ConfigureAwait(false);
        await using (var file = new FileStream(input, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await JsonSerializer.SerializeAsync(file, report, Json, token).ConfigureAwait(false);

        await OpenSfmInitialWorker.WorkerSlot.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await OpenSfmInitialWorker.RunProcessAsync(runtime, engine, "studio-processing-pdf",
                ["-I", "-B", script, input, engineReceiptPath, pending], token, resources).ConfigureAwait(false);
            await using (var file = File.OpenRead(pending))
            {
                byte[] header = new byte[5];
                await file.ReadExactlyAsync(header, token).ConfigureAwait(false);
                if (!header.AsSpan().SequenceEqual("%PDF-"u8))
                    throw new InvalidDataException("The processing report is not a valid PDF artifact.");
            }
            File.Move(pending, output);
            return await OpenSfmSurfaceSession.HashAsync(output, token).ConfigureAwait(false);
        }
        finally
        {
            OpenSfmInitialWorker.WorkerSlot.Release();
            File.Delete(pending);
        }
    }

    private static string UtcSeconds(DateTimeOffset time) =>
        time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
}
