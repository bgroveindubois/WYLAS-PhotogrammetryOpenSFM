using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wylas.Gnss.Core.Projects;

/// <summary>Persists working coordinate settings and display units as a versioned profile.</summary>
public static class ProjectCoordinateProfile
{
    public const string FileExtension = ".wylas-coordinate-project.json";
    private const int CurrentVersion = 1;
    private const int MaximumBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        MaxDepth = 10,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public static void WriteTo(Stream output, ProjectCoordinateSettings settings)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Profile(CurrentVersion, settings), JsonOptions);
        if (bytes.Length > MaximumBytes)
            throw new InvalidDataException("The coordinate profile exceeds its size limit.");
        output.Write(bytes);
    }

    public static ProjectCoordinateSettings ReadFrom(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        byte[] bytes = new byte[MaximumBytes + 1];
        int size = input.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        if (size > MaximumBytes)
            throw new InvalidDataException("The coordinate profile exceeds its size limit.");
        try
        {
            var profile = JsonSerializer.Deserialize<Profile>(bytes.AsSpan(0, size), JsonOptions);
            if (profile is null || profile.SchemaVersion != CurrentVersion || profile.Settings is null)
                throw new InvalidDataException("Unsupported coordinate profile or missing project settings.");
            profile.Settings.Validate();
            return profile.Settings;
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            throw new InvalidDataException("The coordinate profile contains invalid project settings.", error);
        }
    }

    private sealed record Profile(int SchemaVersion, ProjectCoordinateSettings? Settings);
}
