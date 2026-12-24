using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop;

public static partial class DesktopStartup
{
    public static int RunPhotogrammetry(string[] args)
    {
        bool check = args is ["--course-check", _];
        string? projectPath = args is [string path] && Path.GetExtension(path).Equals(PhotogrammetryProjectLayout.ProjectExtension,
            StringComparison.OrdinalIgnoreCase) ? path : null;
        if (args.Length > 0 && !check && projectPath is null)
        {
            MessageBox.Show("Open Wylas.Photogrammetry.exe directly or give it the path to an existing .pwylas project.",
                "WYLAS Photogrammetry", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 2;
        }
        if (check)
            Environment.SetEnvironmentVariable("WYLAS_STUDIO_SMOKE_MAP", "1");
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using var window = new PhotogrammetryProjectWindow(standalone: true);
        if (check)
        {
            int code = 1;
            window.Shown += async (_, _) =>
            {
                try { code = await window.RunPortableStackSmokeAsync(args[1]) ? 0 : 1; }
                catch (Exception error) { Console.Error.WriteLine(error); }
                finally { window.Close(); }
            };
            Application.Run(window);
            return code;
        }
        if (projectPath is not null)
            window.Shown += async (_, _) => await window.OpenFromPathAsync(projectPath);
        Application.Run(window);
        return 0;
    }
}
