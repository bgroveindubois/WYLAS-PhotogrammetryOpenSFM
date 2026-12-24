using Wylas.Gnss.Desktop;

namespace Wylas.Photogrammetry;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args) => DesktopStartup.RunPhotogrammetry(args);
}
