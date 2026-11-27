using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Launcher.Update.Manifest;

/// <summary>
/// Describes the editable, loose project-content files published beside the app feed.
/// </summary>
public sealed record ProjectContentManifest
{
    public const int SupportedSchemaVersion = 1;
    public const int MaximumManifestBytes = 8 * 1024 * 1024;
    public const int MaximumFiles = 10_000;
    public const long MaximumTotalBytes = 1024L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    [JsonPropertyName("SchemaVersion")]
    public int SchemaVersion { get; init; }

    [JsonPropertyName("ContentVersion")]
    public string ContentVersion { get; init; } = string.Empty;

    [JsonPropertyName("Files")]
    public IReadOnlyList<ProjectContentManifestFile> Files { get; init; } = Array.Empty<ProjectContentManifestFile>();

    public static ProjectContentManifest Parse(ReadOnlySpan<byte> manifestBytes)
    {
        if (manifestBytes.Length == 0)
        {
            throw new UpdateManifestException("The project-content manifest is empty.");
        }

        if (manifestBytes.Length > MaximumManifestBytes)
        {
            throw new UpdateManifestException(
                $"The project-content manifest exceeds the {MaximumManifestBytes}-byte limit.");
        }

        ProjectContentManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ProjectContentManifest>(manifestBytes, JsonOptions)
                ?? throw new UpdateManifestException("The project-content manifest JSON is null.");
        }
        catch (JsonException exception)
        {
            throw new UpdateManifestException("The project-content manifest JSON is invalid.", exception);
        }

        return ProjectContentManifestValidator.Validate(manifest);
    }

    public static string ComputeContentVersion(IReadOnlyList<ProjectContentManifestFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files
                     .OrderBy(static file => file.Path, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(static file => file.Path, StringComparer.Ordinal))
        {
            var entry = Encoding.UTF8.GetBytes(
                $"{file.Path}\0{file.Bytes}\0{file.Sha256.ToUpperInvariant()}\n");
            hash.AppendData(entry);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

public sealed record ProjectContentManifestFile
{
    [JsonPropertyName("Path")]
    public string Path { get; init; } = string.Empty;

    [JsonPropertyName("Bytes")]
    public long Bytes { get; init; }

    [JsonPropertyName("Sha256")]
    public string Sha256 { get; init; } = string.Empty;
}

public static class ProjectContentManifestValidator
{
    private static readonly HashSet<string> ReservedRootFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "LAUNCHER.exe",
        "launcher.json",
        "content-manifest.json",
        ".project-content-state.json"
    };

    private static readonly HashSet<string> ReservedRootDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "deps",
        "seed-feed",
        ".project-content-staging"
    };

    private static readonly HashSet<string> ReservedDeviceNames = CreateReservedDeviceNames();

    public static ProjectContentManifest Validate(ProjectContentManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.SchemaVersion != ProjectContentManifest.SupportedSchemaVersion)
        {
            throw new UpdateManifestException(
                $"Unsupported project-content manifest schema version: {manifest.SchemaVersion}.");
        }

        if (manifest.Files is null || manifest.Files.Count is 0 or > ProjectContentManifest.MaximumFiles)
        {
            throw new UpdateManifestException(
                $"The project-content manifest must contain between 1 and {ProjectContentManifest.MaximumFiles} files.");
        }

        if (string.IsNullOrWhiteSpace(manifest.ContentVersion)
            || manifest.ContentVersion.Length != 64
            || !manifest.ContentVersion.All(Uri.IsHexDigit))
        {
            throw new UpdateManifestException("ContentVersion must contain a SHA-256 hexadecimal digest.");
        }

        var filesByPath = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        foreach (var file in manifest.Files)
        {
            if (file is null)
            {
                throw new UpdateManifestException("Each project-content file entry must be an object.");
            }

            ValidateProjectContentPath(file.Path);
            if (!filesByPath.Add(file.Path))
            {
                throw new UpdateManifestException($"The project-content manifest contains duplicate path '{file.Path}'.");
            }

            var pathSegments = file.Path.Split('/');
            for (var index = 0; index < pathSegments.Length - 1; index++)
            {
                var directory = string.Join('/', pathSegments.Take(index + 1));
                if (filesByPath.Contains(directory))
                {
                    throw new UpdateManifestException(
                        $"The project-content manifest path '{file.Path}' conflicts with file '{directory}'.");
                }

                directories.Add(directory);
            }

            if (directories.Contains(file.Path))
            {
                throw new UpdateManifestException(
                    $"The project-content manifest file '{file.Path}' conflicts with a directory path.");
            }

            if (file.Bytes < 0 || file.Bytes > ProjectContentManifest.MaximumTotalBytes - totalBytes)
            {
                throw new UpdateManifestException(
                    $"The project-content manifest exceeds the {ProjectContentManifest.MaximumTotalBytes}-byte total size limit.");
            }

            if (string.IsNullOrWhiteSpace(file.Sha256)
                || file.Sha256.Length != 64
                || !file.Sha256.All(Uri.IsHexDigit))
            {
                throw new UpdateManifestException(
                    $"The project-content file '{file.Path}' must have a SHA-256 hexadecimal digest.");
            }

            totalBytes += file.Bytes;
        }

        if (!filesByPath.Contains("projects.json"))
        {
            throw new UpdateManifestException("The project-content manifest must include root projects.json.");
        }

        var expectedVersion = ProjectContentManifest.ComputeContentVersion(manifest.Files);
        if (!string.Equals(expectedVersion, manifest.ContentVersion, StringComparison.OrdinalIgnoreCase))
        {
            throw new UpdateManifestException("ContentVersion does not match the project-content file inventory.");
        }

        return manifest;
    }

    public static void ValidateProjectContentPath(string path)
    {
        ValidateRelativePath(path);
        ValidateReservedPath(path);
    }

    private static void ValidateRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.Length > 1024
            || path[0] == '/'
            || path.Contains('\\')
            || path.Contains(':')
            || path.Contains('?')
            || path.Contains('#')
            || path.Contains('%')
            || path.Any(char.IsControl))
        {
            throw new UpdateManifestException("A project-content path is not a safe relative path.");
        }

        var segments = path.Split('/');
        if (segments.Any(static segment =>
                segment.Length == 0
                || segment is "." or ".."
                || segment.IndexOfAny(['<', '>', '"', '|', '*']) >= 0
                || segment.EndsWith(' ') || segment.EndsWith('.')))
        {
            throw new UpdateManifestException("A project-content path contains an invalid path segment.");
        }

        foreach (var segment in segments)
        {
            var baseName = segment.Split('.')[0];
            if (ReservedDeviceNames.Contains(baseName))
            {
                throw new UpdateManifestException("A project-content path contains a reserved Windows device name.");
            }
        }
    }

    private static void ValidateReservedPath(string path)
    {
        var firstSeparator = path.IndexOf('/');
        var rootName = firstSeparator < 0 ? path : path[..firstSeparator];
        if (ReservedRootFileNames.Contains(rootName)
            || ReservedRootDirectoryNames.Contains(rootName))
        {
            throw new UpdateManifestException($"The project-content path '{path}' is reserved for launcher runtime data.");
        }
    }

    private static HashSet<string> CreateReservedDeviceNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL"
        };
        for (var index = 1; index <= 9; index++)
        {
            names.Add($"COM{index}");
            names.Add($"LPT{index}");
        }

        return names;
    }
}
