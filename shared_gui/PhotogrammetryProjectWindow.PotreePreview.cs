using System.Diagnostics;
using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private PotreePreviewBrowser? potreeBrowser;
    private string? potreeConverter;

    private Task OpenCurrentPotreePreviewAsync()
    {
        if (current is not { } project || IsWorkspaceBusy || initialRuntime is not { } runtime)
            return Task.CompletedTask;
        return RunAsync("Preparing the local Potree viewer…", async token =>
        {
            var runs = await OpenSfmSurfaceSession.StatusAsync(project, token);
            if (runs.Step2 is not { } dense || !CanOpenSurfaceReview(dense))
                throw new InvalidOperationException("Complete a verified Step 2 dense review before opening Potree.");
            if (await PhotogrammetryRegisteredDeliverables.PublishAsync(project, initialRuntime, token) is null)
                throw new InvalidOperationException(ShiftNotice());
            var versions = await PhotogrammetryProjectDeliveryHistory.ExportableVersionsAsync(project, token);
            var selected = versions.LastOrDefault(version => version.ProjectId == project.Id && version.Kind == "Dense cloud" &&
                !version.IsTileSet);
            if (selected is null)
                throw new InvalidDataException("The current dense LAS could not be located in delivery history.");
            await OpenPotreePreviewAsync(project, selected, runtime, TopLevelControl ?? this, token);
        });
    }

    private async Task OpenPotreePreviewAsync(PhotogrammetryProject project, PhotogrammetryDeliveryVersion version,
        OpenSfmInitialRuntime runtime, IWin32Window owner, CancellationToken token)
    {
        string? converter = potreeConverter ?? PotreePreview.DiscoverConverter(AppContext.BaseDirectory);
        if (converter is null)
        {
            using var picker = new OpenFileDialog { Title = "Select official PotreeConverter 2.1.5 for Windows x64",
                Filter = "PotreeConverter (PotreeConverter.exe)|PotreeConverter.exe", CheckFileExists = true };
            if (picker.ShowDialog(owner) != DialogResult.OK)
                return;
            converter = picker.FileName;
        }
        status.Text = $"Preparing the Potree index for {version.Stamp}…";
        var preview = await PotreePreview.PrepareAsync(project, version, converter, token);
        var browser = await preview.OpenBrowserAsync(runtime, token);
        try
        {
            Process.Start(new ProcessStartInfo(browser.Address.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch
        {
            browser.Dispose();
            throw;
        }
        if (potreeBrowser is null)
            Disposed += (_, _) => potreeBrowser?.Dispose();
        potreeBrowser?.Dispose();
        potreeBrowser = browser;
        potreeConverter = converter;
        status.Text = $"Local Potree viewer · {version.Stamp} · {preview.Points:N0} indexed points";
        audit.AppendText($"\r\nPotree index · {version.Frame} · {version.Sha256}\r\n{preview.Directory}");
    }
}
