namespace Wylas.Gnss.Core.Photogrammetry;

public sealed class PhotogrammetryProjectLayout
{
    public const string ProjectExtension = ".pwylas";

    private static readonly string[] ManagedFolderNames =
    [
        "00_Project", "01_Initial", "02_Dense", "03_DSM_Ortho", "04_Exports",
        "05_Reports", "06_Logs", "07_SavePoints", "08_Cache"
    ];

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³"
    };

    public string? WylasProjectRoot { get; }
    public string OutputDirectory { get; }
    public string ProjectFilePath { get; }
    public string ManagedDirectory { get; }
    public IReadOnlyList<string> ManagedSubdirectories { get; }

    private PhotogrammetryProjectLayout(string? wylasProjectRoot, string outputDirectory, string projectName)
    {
        WylasProjectRoot = wylasProjectRoot;
        OutputDirectory = outputDirectory;
        ProjectFilePath = Path.Combine(outputDirectory, projectName + ProjectExtension);
        ManagedDirectory = Path.Combine(outputDirectory, projectName);
        ManagedSubdirectories = Array.AsReadOnly(ManagedFolderNames
            .Select(name => Path.Combine(ManagedDirectory, name)).ToArray());
    }

    public static PhotogrammetryProjectLayout Resolve(string selectedDirectory, string projectName,
        string? outputDirectory = null)
    {
        ValidateProjectName(projectName);
        if (outputDirectory is not null)
            return new(null, ExistingDirectory(outputDirectory), projectName);

        var projectRoot = FindWylasProjectRoot(selectedDirectory);
        if (projectRoot is null)
            throw new ArgumentException("Select a WYLAS project folder or specify a custom output folder.",
                nameof(selectedDirectory));
        return new(projectRoot, Path.Combine(projectRoot, "001_Survey", "002_Photogrammetry"), projectName);
    }

    public static string? FindWylasProjectRoot(string selectedDirectory)
    {
        var selected = ExistingDirectory(selectedDirectory);
        for (var directory = new DirectoryInfo(selected); directory is not null; directory = directory.Parent)
        {
            var survey = Path.Combine(directory.FullName, "001_Survey");
            if (!IsDirectory(Path.Combine(survey, "002_Photogrammetry")))
                continue;
            if (IsDirectory(Path.Combine(survey, "000_RawGNSS")) ||
                IsDirectory(Path.Combine(survey, "RawSensorData")) ||
                IsDirectory(Path.Combine(survey, "001_RawSensorData")) ||
                IsDirectory(Path.Combine(survey, "001 RawSensorData")) ||
                IsDirectory(Path.Combine(directory.FullName, "RawSensorData")))
                return directory.FullName;
        }
        return null;
    }

    internal static void ValidateProjectName(string projectName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        const string invalidWindowsCharacters = "<>:\"/\\|?*";
        var firstDot = projectName.IndexOf('.');
        var stem = firstDot < 0 ? projectName : projectName[..firstDot];
        if (projectName.Length + ProjectExtension.Length > 255 ||
            projectName.EndsWith('.') || projectName.EndsWith(' ') ||
            projectName.Any(c => c < ' ' || invalidWindowsCharacters.Contains(c)) ||
            ReservedWindowsNames.Contains(stem.TrimEnd(' ')))
        {
            throw new ArgumentException("Enter a project name that can be used as a Windows file and folder name.",
                nameof(projectName));
        }
    }

    private static string ExistingDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!IsDirectory(fullPath))
            throw new DirectoryNotFoundException($"Folder was not found at '{fullPath}'.");
        return fullPath;
    }

    private static bool IsDirectory(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.Directory) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }
}
