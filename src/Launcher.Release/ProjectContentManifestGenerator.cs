using System.Security.Cryptography;
using System.Text.Json;
using Launcher.Core.Configuration;
using Launcher.Update.Manifest;

namespace Launcher.Release;

/// <summary>
/// Creates the file inventory clients use to synchronize the editable NAS content tree.
/// </summary>
public sealed class ProjectContentManifestGenerator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public async Task<ProjectContentManifest> GenerateAsync(
        string contentDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentDirectory);
        cancellationToken.ThrowIfCancellationRequested();

        var contentRoot = Path.GetFullPath(contentDirectory);
        if (!Directory.Exists(contentRoot))
        {
            throw new DirectoryNotFoundException("The project-content NAS directory does not exist.");
        }

        if ((File.GetAttributes(contentRoot) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("The project-content root must not be a reparse point.");
        }

        var manifestFiles = new List<ProjectContentManifestFile>();
        long totalBytes = 0;
        var payloadFiles = ReleasePayloadValidator.EnumerateFiles(contentRoot)
            .Where(static file => !IsManifestOutput(file.RelativePath))
            .OrderBy(static file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static file => file.RelativePath, StringComparer.Ordinal)
            .ToArray();
        if (payloadFiles.Length > ProjectContentManifest.MaximumFiles)
        {
            throw new InvalidDataException(
                $"The project-content tree contains more than {ProjectContentManifest.MaximumFiles} files.");
        }

        foreach (var file in payloadFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = file.RelativePath.Replace('\\', '/');
            try
            {
                ProjectContentManifestValidator.ValidateProjectContentPath(relativePath);
            }
            catch (UpdateManifestException exception)
            {
                throw new InvalidDataException(exception.Message, exception);
            }

            await using var stream = new FileStream(
                file.FullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var fileBytes = stream.Length;
            if (fileBytes > ProjectContentManifest.MaximumTotalBytes - totalBytes)
            {
                throw new InvalidDataException(
                    $"The project-content tree exceeds the {ProjectContentManifest.MaximumTotalBytes}-byte size limit.");
            }

            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            if (stream.Length != fileBytes)
            {
                throw new IOException($"Project-content file '{relativePath}' changed while the manifest was being generated.");
            }

            manifestFiles.Add(new ProjectContentManifestFile
            {
                Path = relativePath,
                Bytes = fileBytes,
                Sha256 = hash
            });
            totalBytes += fileBytes;
        }

        var manifest = new ProjectContentManifest
        {
            SchemaVersion = ProjectContentManifest.SupportedSchemaVersion,
            ContentVersion = ProjectContentManifest.ComputeContentVersion(manifestFiles),
            Files = manifestFiles
        };
        try
        {
            ProjectContentManifestValidator.Validate(manifest);
        }
        catch (UpdateManifestException exception)
        {
            throw new InvalidDataException(exception.Message, exception);
        }

        var configuration = await LauncherConfigLoader.LoadAsync(
            Path.Combine(contentRoot, "projects.json"),
            cancellationToken).ConfigureAwait(false);
        var invalidProject = configuration.Projects.FirstOrDefault(static project => project.Error is not null);
        if (invalidProject is not null)
        {
            throw new InvalidDataException(
                $"Project '{invalidProject.Id}' config is invalid: {invalidProject.Error}");
        }

        await WriteManifestAtomicallyAsync(contentRoot, manifest, cancellationToken).ConfigureAwait(false);
        return manifest;
    }

    private static bool IsManifestOutput(string relativePath)
    {
        var normalizedPath = relativePath.Replace('\\', '/');
        if (normalizedPath.Contains('/'))
        {
            return false;
        }

        return string.Equals(normalizedPath, "content-manifest.json", StringComparison.OrdinalIgnoreCase)
            || (normalizedPath.StartsWith(".content-manifest.json.", StringComparison.OrdinalIgnoreCase)
                && normalizedPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task WriteManifestAtomicallyAsync(
        string contentRoot,
        ProjectContentManifest manifest,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(contentRoot, "content-manifest.json");
        if (File.Exists(manifestPath)
            && (File.GetAttributes(manifestPath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("The project-content manifest destination must not be a reparse point.");
        }

        var temporaryPath = Path.Combine(
            contentRoot,
            $".content-manifest.json.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 4096,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, manifest, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporaryPath, manifestPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
