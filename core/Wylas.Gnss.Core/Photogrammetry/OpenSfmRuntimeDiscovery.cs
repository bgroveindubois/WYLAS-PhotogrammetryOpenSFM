namespace Wylas.Gnss.Core.Photogrammetry;

public enum OpenSfmRuntimeOrigin { Portable, Configured, Development }

public sealed record OpenSfmRuntimeDiscovery(OpenSfmInitialRuntime? Runtime, string? BuildDirectory,
    OpenSfmRuntimeOrigin? Origin, string? Issue);

public sealed partial record OpenSfmInitialRuntime
{
    public static string PortableBuildDirectory(string executableDirectory) =>
        Path.Combine(Path.GetFullPath(executableDirectory), "runtime", "opensfm");

    /// <summary>Locates the worker files without loading the engine. Processing still verifies the pinned fingerprints.</summary>
    public static OpenSfmRuntimeDiscovery Discover(string executableDirectory, string? configuredBuild = null)
    {
        string application = Path.GetFullPath(executableDirectory);
        string portable = PortableBuildDirectory(application);
        var issues = new List<string>();
        if (Directory.Exists(portable))
        {
            if (Check(portable) is { } missing)
                issues.Add($"The bundled OpenSfM folder is incomplete ({missing}). Re-extract the entire Studio archive.");
            else
                return Located(portable, OpenSfmRuntimeOrigin.Portable);
        }

        if (!string.IsNullOrWhiteSpace(configuredBuild))
        {
            var chosen = DiscoverSelectedBuild(configuredBuild, application);
            if (chosen.BuildDirectory is { } configured)
                return Located(configured, OpenSfmRuntimeOrigin.Configured);
            if (chosen.Issue is { } configuredIssue)
                issues.Add("WYLAS_OPENSFM_BUILD · " + configuredIssue);
        }

        for (var ancestor = new DirectoryInfo(application); ancestor is not null; ancestor = ancestor.Parent)
        {
            string development = Path.Combine(ancestor.FullName, ".local", "opensfm-v10-build");
            if (!Directory.Exists(development))
                continue;
            if (Check(development) is { } missing)
                issues.Add($"A development OpenSfM folder is incomplete ({missing}).");
            else
                return Located(development, OpenSfmRuntimeOrigin.Development);
        }

        if (issues.Count == 0)
            issues.Add("OpenSfM was not found beside Studio. Extract the full Studio archive and keep its runtime folder with the executable.");
        return new(null, null, null, string.Join(" ", issues));

        OpenSfmRuntimeDiscovery Located(string path, OpenSfmRuntimeOrigin origin) => new(FromBuildDirectory(path), path, origin,
            issues.Count > 0 ? string.Join(" ", issues) : null);
    }

    public static OpenSfmRuntimeDiscovery DiscoverSelectedBuild(string selection, string executableDirectory)
    {
        try
        {
            string requested = Path.GetFullPath(selection, Path.GetFullPath(executableDirectory));
            string selected = File.Exists(requested) ? Path.GetDirectoryName(requested)! : requested;
            string? issue = Check(selected);
            if (issue is null)
                return Located(selected);
            string embedded = PortableBuildDirectory(selected);
            if (Directory.Exists(embedded) && Check(embedded) is null)
                return Located(embedded);

            // A selected wheel, source directory or supplied interpreter often sits inside the complete build.
            for (var path = new DirectoryInfo(selected); path.Parent is { } parent; path = parent)
            {
                if (path.Name.Equals("built-compat", StringComparison.OrdinalIgnoreCase) ||
                    path.Name.Equals("compat-src", StringComparison.OrdinalIgnoreCase) ||
                    path.Name.Equals("determinism-v2", StringComparison.OrdinalIgnoreCase) ||
                    path.Name.Equals("runtime", StringComparison.OrdinalIgnoreCase))
                {
                    if (Check(parent.FullName) is null)
                        return Located(parent.FullName);
                }
                if (parent.FullName.Equals(Path.GetPathRoot(parent.FullName), StringComparison.OrdinalIgnoreCase))
                    break;
            }
            return new(null, null, null, $"The selected OpenSfM build is incomplete ({issue}). Extract the complete portable archive or choose a complete verified build folder.");
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new(null, null, null, "The selected path is not a valid OpenSfM build folder.");
        }

        static OpenSfmRuntimeDiscovery Located(string root) => new(FromBuildDirectory(root), root, OpenSfmRuntimeOrigin.Configured, null);
    }

    private static string? Check(string build)
    {
        var runtime = FromBuildDirectory(build);
        string prefix = Path.GetDirectoryName(runtime.PythonExecutable)!;
        string[] required =
        [
            runtime.PythonExecutable, runtime.EntryPoint, runtime.WheelPath,
            Path.Combine(prefix, "python310.dll"),
            Path.Combine(prefix, "Lib", "site-packages", "opensfm", "__init__.py")
        ];
        string? missing = required.FirstOrDefault(path => !File.Exists(path));
        if (missing is not null)
            return Path.GetRelativePath(build, missing);
        string dlls = Path.Combine(prefix, "Library", "bin");
        return Directory.Exists(dlls) ? null : Path.GetRelativePath(build, dlls);
    }
}
