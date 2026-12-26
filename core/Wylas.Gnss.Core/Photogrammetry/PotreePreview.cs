using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wylas.Gnss.Core.Photogrammetry;

public sealed record PotreePreview(string Directory, string SourceSha256, long Points)
{
    public const int DefaultPointBudget = 1_000_000;
    public const string ConverterSha256 = "bf86aa540bfaa2c2b41fbd1155e40c5c0a1e7a53ab8aeeb1442c786bc5f9f12d";
    private const string Server = "Wylas.Gnss.Core.Photogrammetry.PotreePreviewServer.py";

    public static string? DiscoverConverter(string applicationDirectory)
    {
        string? configured = Environment.GetEnvironmentVariable("WYLAS_POTREE_CONVERTER");
        string bundled = Path.Combine(applicationDirectory, "runtime", "potree", "PotreeConverter.exe");
        return File.Exists(bundled) ? bundled : File.Exists(configured) ? configured : null;
    }

    public static async Task<PotreePreview> PrepareAsync(PhotogrammetryProject project, PhotogrammetryDeliveryVersion version,
        string converter, CancellationToken token = default)
    {
        if (Path.GetExtension(version.RelativePath).ToLowerInvariant() is not (".las" or ".laz") ||
            !(await PhotogrammetryProjectDeliveryHistory.ExportableVersionsAsync(project, token).ConfigureAwait(false)).Contains(version))
            throw new InvalidDataException("Select a verified LAS or LAZ from project delivery history.");
        string exe = Path.GetFullPath(converter);
        if (await OpenSfmSurfaceSession.HashAsync(exe, token).ConfigureAwait(false) != ConverterSha256)
            throw new InvalidDataException("Select the verified official PotreeConverter 2.1.5 Windows x64 executable.");
        string parent = Path.GetDirectoryName(project.Path)!;
        string source = OpenSfmSurfaceSession.OwnedFile(parent, version.RelativePath);
        await using var lease = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(lease, token).ConfigureAwait(false)) != version.Sha256)
            throw new InvalidDataException("The selected LAS changed after publication.");
        string cache = OpenSfmSurfaceSession.OwnedFile(parent, $"{project.Name}/08_Cache/Potree");
        System.IO.Directory.CreateDirectory(cache);
        await using var cacheLock = new FileStream(Path.Combine(cache, "index.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string output = OpenSfmSurfaceSession.OwnedFile(cache, $"{version.Sha256}-{ConverterSha256[..12]}");
        if (System.IO.Directory.Exists(output))
            return await OpenAsync(output, version.Sha256, token).ConfigureAwait(false);

        string staging = Path.Combine(cache, $".building-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(staging);
        try
        {
            string runtime = Path.GetDirectoryName(exe)!;
            // A child is explicitly requested by the operator and can be cancelled independently of Step 2.
            var start = new ProcessStartInfo(exe) { WorkingDirectory = runtime, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (string value in new[] { source, "-o", staging, "-p", "preview" })
                start.ArgumentList.Add(value);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start PotreeConverter.");
            try
            {
                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (Exception priorityError) when (priorityError is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
                var stderr = process.StandardError.ReadToEndAsync(token);
                await process.WaitForExitAsync(token).ConfigureAwait(false);
                await stdout.ConfigureAwait(false);
                string error = await stderr.ConfigureAwait(false);
                if (process.ExitCode != 0)
                    throw new InvalidDataException($"PotreeConverter exited with code {process.ExitCode}. {error.Trim()}");
            }
            finally { Stop(process); }
            string page = Path.Combine(staging, "preview.html");
            string generated = await File.ReadAllTextAsync(page, token).ConfigureAwait(false);
            const string upstreamDefault = "viewer.setPointBudget(2_000_000);";
            if (!generated.Contains(upstreamDefault, StringComparison.Ordinal))
                throw new InvalidDataException("PotreeConverter returned an unsupported viewer template.");
            string budget = DefaultPointBudget.ToString(CultureInfo.InvariantCulture);
            generated = generated.Replace(upstreamDefault, $"viewer.setPointBudget({budget});", StringComparison.Ordinal)
                .Replace("url('../build/potree/resources/images/background.jpg')", "none", StringComparison.Ordinal)
                .Replace("viewer.loadSettingsFromURL();", "", StringComparison.Ordinal);
            await File.WriteAllTextAsync(page, generated, token).ConfigureAwait(false);
            var package = await InspectIndexAsync(staging, version.Sha256, token).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(staging, "index-evidence.json"), JsonSerializer.Serialize(package), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            System.IO.Directory.Move(staging, output);
            return new(output, version.Sha256, package.Points);
        }
        finally
        {
            if (System.IO.Directory.Exists(staging))
                System.IO.Directory.Delete(staging, recursive: true);
        }
    }

    public async Task<PotreePreviewBrowser> OpenBrowserAsync(OpenSfmInitialRuntime worker, CancellationToken token = default)
    {
        string script = Path.Combine(Path.GetDirectoryName(Directory)!, "serve-potree.py");
        await using (var resource = typeof(PotreePreview).Assembly.GetManifestResourceStream(Server)
            ?? throw new InvalidOperationException("The portable Potree viewer server is missing."))
        await using (var destination = new FileStream(script, FileMode.Create, FileAccess.Write, FileShare.Read))
            await resource.CopyToAsync(destination, token).ConfigureAwait(false);
        string key = Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo(worker.PythonExecutable) { WorkingDirectory = Directory, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string value in new[] { "-I", "-B", script, Directory, key })
            start.ArgumentList.Add(value);
        var process = Process.Start(start) ?? throw new InvalidOperationException("Could not open the Potree viewer server.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            string? port = await process.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            if (!int.TryParse(port, out int number) || number is < 1024 or > 65535)
                throw new InvalidOperationException("The local Potree viewer did not start.");
            return new(process, new Uri($"http://127.0.0.1:{number}/{key}/preview.html"));
        }
        catch
        {
            Stop(process);
            process.Dispose();
            throw;
        }
    }

    private static async Task<PotreePreview> OpenAsync(string path, string expected, CancellationToken token)
    {
        var record = JsonSerializer.Deserialize<IndexEvidence>(await File.ReadAllTextAsync(
            OpenSfmSurfaceSession.OwnedFile(path, "index-evidence.json"), token).ConfigureAwait(false));
        if (record is null || record != await InspectIndexAsync(path, expected, token).ConfigureAwait(false))
            throw new InvalidDataException("The cached Potree index is incomplete or changed. Use a fresh preview revision.");
        return new(path, expected, record.Points);
    }

    private static async Task<IndexEvidence> InspectIndexAsync(string path, string sourceSha, CancellationToken token)
    {
        string index = OpenSfmSurfaceSession.OwnedFile(path, "pointclouds/preview/metadata.json");
        using var metadata = JsonDocument.Parse(await File.ReadAllBytesAsync(index, token).ConfigureAwait(false));
        if (!metadata.RootElement.TryGetProperty("points", out var count) || !count.TryGetInt64(out long points) || points <= 0)
            throw new InvalidDataException("The Potree index has no readable point count.");
        return new(sourceSha, ConverterSha256, points,
            await OpenSfmSurfaceSession.HashAsync(index, token).ConfigureAwait(false),
            await OpenSfmSurfaceSession.HashAsync(OpenSfmSurfaceSession.OwnedFile(path, "preview.html"), token).ConfigureAwait(false),
            new FileInfo(OpenSfmSurfaceSession.OwnedFile(path, "pointclouds/preview/hierarchy.bin")).Length,
            new FileInfo(OpenSfmSurfaceSession.OwnedFile(path, "pointclouds/preview/octree.bin")).Length);
    }

    internal static void Stop(Process child)
    {
        try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private sealed record IndexEvidence(string SourceSha256, string ConverterSha256, long Points, string MetadataSha256,
        string PageSha256, long HierarchyLength, long OctreeLength);
}

public sealed class PotreePreviewBrowser(Process process, Uri address) : IDisposable
{
    public Uri Address { get; } = address;

    public void Dispose()
    {
        PotreePreview.Stop(process);
        process.Dispose();
    }
}
