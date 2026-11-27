using System.IO;
using System.Security.Cryptography;
using Launcher.Core.Configuration;
using Launcher.Update.Manifest;

namespace Launcher.Update.Sources;

public interface IProjectContentSource
{
    Task<ProjectContentManifest> ReadInventoryAsync(CancellationToken cancellationToken);

    Task CopyFileAsync(
        ProjectContentManifestFile file,
        string destinationPath,
        CancellationToken cancellationToken);
}

/// <summary>
/// Reads loose project-content files from a local directory or UNC share.
/// </summary>
public sealed class FileShareProjectContentSource : IProjectContentSource
{
    private const int BufferSize = 81920;
    private readonly string _contentRoot;

    public FileShareProjectContentSource(string contentRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        _contentRoot = Path.GetFullPath(contentRoot);
    }

    public async Task<ProjectContentManifest> ReadInventoryAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureDirectoryIsAvailable(_contentRoot);

        var files = new List<ProjectContentManifestFile>();
        long totalBytes = 0;
        foreach (var (relativePath, fullPath) in EnumerateContentFiles(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsLegacyManifestArtifact(relativePath))
            {
                continue;
            }

            try
            {
                ProjectContentManifestValidator.ValidateProjectContentPath(relativePath);
            }
            catch (UpdateManifestException exception)
            {
                throw new InvalidDataException(exception.Message, exception);
            }

            if (files.Count >= ProjectContentManifest.MaximumFiles)
            {
                throw new InvalidDataException(
                    $"The project-content tree contains more than {ProjectContentManifest.MaximumFiles} files.");
            }

            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                BufferSize,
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
                throw new IOException($"Project-content file '{relativePath}' changed while it was being scanned.");
            }

            files.Add(new ProjectContentManifestFile
            {
                Path = relativePath,
                Bytes = fileBytes,
                Sha256 = hash
            });
            totalBytes += fileBytes;
        }

        files.Sort(static (left, right) =>
        {
            var ignoreCaseComparison = StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path);
            return ignoreCaseComparison != 0
                ? ignoreCaseComparison
                : StringComparer.Ordinal.Compare(left.Path, right.Path);
        });

        var inventory = new ProjectContentManifest
        {
            SchemaVersion = ProjectContentManifest.SupportedSchemaVersion,
            ContentVersion = ProjectContentManifest.ComputeContentVersion(files),
            Files = files
        };
        ProjectContentManifestValidator.Validate(inventory);

        var configuration = await LauncherConfigLoader.LoadAsync(
            Path.Combine(_contentRoot, "projects.json"),
            cancellationToken).ConfigureAwait(false);
        var invalidProject = configuration.Projects.FirstOrDefault(static project => project.Error is not null);
        if (invalidProject is not null)
        {
            throw new InvalidDataException(
                $"Project '{invalidProject.Id}' config is invalid: {invalidProject.Error}");
        }

        return inventory;
    }

    public async Task CopyFileAsync(
        ProjectContentManifestFile file,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        cancellationToken.ThrowIfCancellationRequested();
        ProjectContentManifestValidator.ValidateProjectContentPath(file.Path);

        var sourcePath = ResolveSourcePath(file.Path);
        EnsureNoReparsePointComponents(_contentRoot, sourcePath);
        var destination = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        try
        {
            await using var source = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (source.Length != file.Bytes)
            {
                throw new InvalidDataException($"Project-content file '{file.Path}' does not match its scanned size.");
            }

            await using var output = new FileStream(
                destination,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = new byte[BufferSize];
            long bytesCopied = 0;
            int bytesRead;
            while ((bytesRead = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (bytesRead > file.Bytes - bytesCopied)
                {
                    throw new InvalidDataException($"Project-content file '{file.Path}' exceeds its scanned size.");
                }

                await output.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                bytesCopied += bytesRead;
            }

            if (bytesCopied != file.Bytes)
            {
                throw new InvalidDataException($"Project-content file '{file.Path}' does not match its scanned size.");
            }
        }
        catch
        {
            TryDeleteFile(destination);
            throw;
        }
    }

    private string ResolveSourcePath(string relativePath)
    {
        var fullPath = Path.GetFullPath(Path.Combine(
            _contentRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var containedRelativePath = Path.GetRelativePath(_contentRoot, fullPath);
        if (Path.IsPathRooted(containedRelativePath)
            || containedRelativePath is "." or ".."
            || containedRelativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || containedRelativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The project-content file path escapes its NAS content root.");
        }

        return fullPath;
    }

    private IEnumerable<(string RelativePath, string FullPath)> EnumerateContentFiles(
        CancellationToken cancellationToken)
    {
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(_contentRoot);
        while (pendingDirectories.TryPop(out var currentDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoReparsePointComponents(_contentRoot, currentDirectory);
            foreach (var entry in Directory.EnumerateFileSystemEntries(currentDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureNoReparsePointComponents(_contentRoot, entry);
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException("Project-content source paths must not contain reparse points.");
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pendingDirectories.Push(entry);
                    continue;
                }

                var relativePath = Path.GetRelativePath(_contentRoot, entry)
                    .Replace('\\', '/');
                yield return (relativePath, entry);
            }
        }
    }

    private static bool IsLegacyManifestArtifact(string relativePath)
    {
        if (relativePath.Contains('/'))
        {
            return false;
        }

        return string.Equals(relativePath, "content-manifest.json", StringComparison.OrdinalIgnoreCase)
            || (relativePath.StartsWith(".content-manifest.json.", StringComparison.OrdinalIgnoreCase)
                && relativePath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    private static void EnsureDirectoryIsAvailable(string path)
    {
        if (!Directory.Exists(path))
        {
            throw new DirectoryNotFoundException($"The project-content NAS directory is unavailable: {path}");
        }

        EnsureNoReparsePointComponents(path, path);
    }

    private static void EnsureNoReparsePointComponents(string rootPath, string fullPath)
    {
        var canonicalRoot = Path.GetFullPath(rootPath);
        var canonicalPath = Path.GetFullPath(fullPath);
        var relativePath = Path.GetRelativePath(canonicalRoot, canonicalPath);
        if (Path.IsPathRooted(relativePath)
            || relativePath == ".."
            || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The project-content source path escapes its configured root.");
        }

        var currentPath = canonicalRoot;
        EnsureNotReparsePoint(currentPath);
        if (relativePath == ".")
        {
            return;
        }

        foreach (var component in relativePath.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            currentPath = Path.Combine(currentPath, component);
            EnsureNotReparsePoint(currentPath);
        }
    }

    private static void EnsureNotReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("Project-content source paths must not contain reparse points.");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Preserve the original read/copy failure.
        }
    }
}
