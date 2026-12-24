using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

namespace Wylas.Gnss.Core.Projects;

/// <summary>Offline NGS State Plane support for the verified NAD83(2011) Arizona West operation.</summary>
internal static class NcatStatePlane
{
    internal const string SourceRevision = "77bcff1ce4a78fe06d0312102ada008aefcc2c62";
    internal const string WorkerSha256 = "75c7e3519a945ee6adf1ee7194ed06de0016891c7e7800ab9b4e653f0dd392af";
    private const decimal CrossCheckLimitMetres = 0.001m;

    internal static async Task<((decimal East, decimal North)[] Coordinates, NcatProjectionEvidence? Evidence)>
        ProjectAsync(int source, int target, IReadOnlyList<(decimal East, decimal North)> longitudeLatitude,
            CancellationToken token)
    {
        var proj = await ProjectCoordinateTools.TransformAsync(source, target, longitudeLatitude, token)
            .ConfigureAwait(false);
        if (source != 6318 || target is not (6408 or 6409))
            return (proj, null);

        string? configured = Environment.GetEnvironmentVariable("WYLAS_NCAT_DIRECTORY");
        string directory = Path.GetFullPath(configured ?? Path.Combine(AppContext.BaseDirectory, "runtime", "ncat"));
        if (configured is null && !Directory.Exists(directory))
            return (proj, null);

        string java = Path.Combine(directory, "java", "bin", "java.exe");
        string worker = Path.Combine(directory, "ncat-state-plane.jar");
        if (!File.Exists(java) || !File.Exists(worker))
            throw new InvalidDataException("The offline NOAA NCAT runtime is incomplete. Restore the portable NCAT runtime.");

        await using (var file = File.OpenRead(worker))
        {
            var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
            if (digest != WorkerSha256)
                throw new InvalidDataException("The offline NOAA NCAT worker checksum differs from the verified build.");
        }

        if (proj.Length == 0)
            return (proj, null);
        var native = await RunAsync(java, worker, longitudeLatitude, token).ConfigureAwait(false);
        var outputUnit = target == 6408 ? LinearUnit.Meter : LinearUnit.InternationalFoot;
        var output = new (decimal East, decimal North)[proj.Length];
        double maximum = 0;
        for (int i = 0; i < output.Length; i++)
        {
            var row = native[i];
            decimal de = row.East - CoordinateUnits.Convert(proj[i].East, outputUnit, LinearUnit.Meter);
            decimal dn = row.North - CoordinateUnits.Convert(proj[i].North, outputUnit, LinearUnit.Meter);
            if (de * de + dn * dn > CrossCheckLimitMetres * CrossCheckLimitMetres)
                throw new InvalidDataException("NOAA NCAT and the project projection differ by more than 1 mm. Verify the CRS and units.");
            maximum = Math.Max(maximum, Math.Sqrt((double)(de * de + dn * dn)));
            output[i] = (CoordinateUnits.Convert(row.East, LinearUnit.Meter, outputUnit),
                CoordinateUnits.Convert(row.North, LinearUnit.Meter, outputUnit));
        }
        var evidence = new NcatProjectionEvidence("NOAA NGS NCAT", SourceRevision, WorkerSha256, "0203",
            target, outputUnit, output.Length, maximum, CrossCheckLimitMetres);
        return (output, evidence);
    }

    private static async Task<(decimal East, decimal North)[]> RunAsync(string java, string worker,
        IReadOnlyList<(decimal East, decimal North)> points, CancellationToken token)
    {
        var start = new ProcessStartInfo(java)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(worker)!
        };
        start.Environment.Remove("JDK_JAVA_OPTIONS");
        start.Environment.Remove("JAVA_TOOL_OPTIONS");
        start.Environment.Remove("_JAVA_OPTIONS");
        start.ArgumentList.Add("-XX:ActiveProcessorCount=2");
        start.ArgumentList.Add("-jar");
        start.ArgumentList.Add(worker);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the offline NOAA NCAT worker.");
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        using var cancellation = token.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        foreach (var point in points)
        {
            token.ThrowIfCancellationRequested();
            await process.StandardInput.WriteLineAsync(FormattableString.Invariant($"{point.East} {point.North}"))
                .ConfigureAwait(false);
        }
        process.StandardInput.Close();
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        string[] rows = (await stdout.ConfigureAwait(false))
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (process.ExitCode != 0 || rows.Length != points.Count || !string.IsNullOrWhiteSpace(await stderr.ConfigureAwait(false)))
            throw new InvalidDataException("The offline NOAA NCAT worker did not return one clean result per input coordinate.");
        return rows.Select(row =>
        {
            var cells = row.Split('\t');
            if (cells.Length != 2 ||
                !decimal.TryParse(cells[0], NumberStyles.Float, CultureInfo.InvariantCulture, out decimal east) ||
                !decimal.TryParse(cells[1], NumberStyles.Float, CultureInfo.InvariantCulture, out decimal north) ||
                Math.Abs(east) > 10_000_000m || Math.Abs(north) > 10_000_000m)
                throw new InvalidDataException("The offline NOAA NCAT worker returned an invalid grid coordinate.");
            return (east, north);
        }).ToArray();
    }
}

public sealed record NcatProjectionEvidence(string Provider, string SourceRevision, string WorkerSha256,
    string StatePlaneZone, int TargetEpsg, LinearUnit OutputUnit, int PointCount,
    double MaxHorizontalDifferenceMetres, decimal CrossCheckLimitMetres);
