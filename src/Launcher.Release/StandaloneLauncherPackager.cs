using System.Security.Cryptography;
using Launcher.Core.Configuration;
using Launcher.Update.Manifest;
using Launcher.Update.Packages;
using Launcher.Update.Sources;

namespace Launcher.Release;

public sealed record StandaloneLauncherPackageResult(
    string OutputDirectory,
    string ContentVersion,
    int ProjectContentFileCount);

/// <summary>
/// Combines the bootstrapper runtime with loose NAS project content for a standalone installer.
/// </summary>
public sealed class StandaloneLauncherPackager
{
    private const int BufferSize = 81920;

    public async Task<StandaloneLauncherPackageResult> CreateAsync(
        string runtimeDirectory,
        string projectContentDirectory,
        string outputDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectContentDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        var runtimeRoot = Path.GetFullPath(runtimeDirectory);
        var contentRoot = Path.GetFullPath(projectContentDirectory);
        var outputRoot = Path.GetFullPath(outputDirectory);
        if (!Directory.Exists(runtimeRoot))
        {
            throw new DirectoryNotFoundException("The standalone runtime directory does not exist.");
        }

        if (Directory.Exists(outputRoot) || File.Exists(outputRoot))
        {
            throw new IOException("The standalone installer payload output must not already exist.");
        }

        EnsureOutputOutsideSource(runtimeRoot, outputRoot);
        EnsureOutputOutsideSource(contentRoot, outputRoot);
        var runtimeFiles = ReleasePayloadValidator.EnumerateFiles(runtimeRoot);
        var runtimeByPath = runtimeFiles.ToDictionary(
            static file => NormalizePath(file.RelativePath),
            StringComparer.OrdinalIgnoreCase);
        RequireRuntimeFile(runtimeByPath, "LAUNCHER.exe");
        RequireRuntimeFile(runtimeByPath, "launcher.json");
        RequireRuntimeFile(runtimeByPath, "deps/Launcher.Bootstrapper.exe");
        if (!runtimeByPath.Keys.Any(static path =>
                path.StartsWith("deps/", StringComparison.OrdinalIgnoreCase)
                && Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("The standalone runtime does not contain bootstrapper dependencies under deps/.");
        }

        _ = await ReleaseFeedFiles.LoadAsync(
            Path.Combine(runtimeRoot, "seed-feed"),
            cancellationToken).ConfigureAwait(false);

        var contentSource = new FileShareProjectContentSource(contentRoot);
        var inventory = await contentSource.ReadInventoryAsync(cancellationToken).ConfigureAwait(false);
        var outputParent = Path.GetDirectoryName(outputRoot)
            ?? throw new ArgumentException("The standalone payload output must have a parent directory.", nameof(outputDirectory));
        Directory.CreateDirectory(outputParent);
        var stagingRoot = Path.Combine(outputParent, $".launcher-standalone-stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingRoot);
        try
        {
            await CopyRuntimePayloadAsync(runtimeRoot, stagingRoot, runtimeByPath, cancellationToken).ConfigureAwait(false);
            foreach (var file in inventory.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destinationPath = ResolveOutputPath(stagingRoot, file.Path);
                await contentSource.CopyFileAsync(file, destinationPath, cancellationToken).ConfigureAwait(false);
                if (!await VerifyFileAsync(destinationPath, file.Bytes, file.Sha256, cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidDataException(
                        $"Project-content file '{file.Path}' changed or does not match its scanned hash while packaging.");
                }
            }

            await ValidateStagedConfigurationAsync(stagingRoot, cancellationToken).ConfigureAwait(false);
            var finalInventory = await contentSource.ReadInventoryAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(finalInventory.ContentVersion, inventory.ContentVersion, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Project content changed while packaging; no standalone payload was promoted.");
            }

            await DirectoryPromotion.MoveWithRetryAsync(
                stagingRoot,
                outputRoot,
                Directory.Move,
                cancellationToken).ConfigureAwait(false);
            return new StandaloneLauncherPackageResult(outputRoot, inventory.ContentVersion, inventory.Files.Count);
        }
        finally
        {
            if (Directory.Exists(stagingRoot))
            {
                Directory.Delete(stagingRoot, recursive: true);
            }
        }
    }

    private static async Task CopyRuntimePayloadAsync(
        string runtimeRoot,
        string outputRoot,
        IReadOnlyDictionary<string, ReleasePayloadFile> runtimeFiles,
        CancellationToken cancellationToken)
    {
        foreach (var file in runtimeFiles.Values.OrderBy(static file => file.RelativePath, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalizedPath = NormalizePath(file.RelativePath);
            if (!IsStandaloneRuntimeFile(normalizedPath)
                || Path.GetExtension(normalizedPath).Equals(".pdb", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var destinationPath = ResolveRuntimeOutputPath(outputRoot, normalizedPath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            await using var source = new FileStream(
                Path.Combine(runtimeRoot, file.RelativePath),
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var destination = new FileStream(
                destinationPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsStandaloneRuntimeFile(string relativePath) =>
        relativePath.Equals("LAUNCHER.exe", StringComparison.OrdinalIgnoreCase)
        || relativePath.Equals("launcher.json", StringComparison.OrdinalIgnoreCase)
        || relativePath.StartsWith("deps/", StringComparison.OrdinalIgnoreCase)
        || relativePath.StartsWith("seed-feed/", StringComparison.OrdinalIgnoreCase);

    private static async Task ValidateStagedConfigurationAsync(
        string stagingRoot,
        CancellationToken cancellationToken)
    {
        var configuration = await LauncherConfigLoader.LoadAsync(
            Path.Combine(stagingRoot, "projects.json"),
            cancellationToken).ConfigureAwait(false);
        var invalidProject = configuration.Projects.FirstOrDefault(static project => project.Error is not null);
        if (invalidProject is not null)
        {
            throw new InvalidDataException(
                $"Project '{invalidProject.Id}' config is invalid: {invalidProject.Error}");
        }
    }

    private static async Task<bool> VerifyFileAsync(
        string path,
        long expectedBytes,
        string expectedHash,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != expectedBytes)
        {
            return false;
        }

        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        return string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase);
    }

    private static void RequireRuntimeFile(
        IReadOnlyDictionary<string, ReleasePayloadFile> runtimeFiles,
        string relativePath)
    {
        if (!runtimeFiles.ContainsKey(relativePath))
        {
            throw new InvalidDataException($"The standalone runtime is missing required file '{relativePath}'.");
        }
    }

    private static string ResolveRuntimeOutputPath(string rootPath, string relativePath) =>
        ResolveContainedPath(rootPath, relativePath);

    private static string ResolveOutputPath(string rootPath, string relativePath)
    {
        ProjectContentManifestValidator.ValidateProjectContentPath(relativePath);
        return ResolveContainedPath(rootPath, relativePath);
    }

    private static string ResolveContainedPath(string rootPath, string relativePath)
    {
        var fullRoot = Path.GetFullPath(rootPath);
        var fullPath = Path.GetFullPath(Path.Combine(
            fullRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var contained = Path.GetRelativePath(fullRoot, fullPath);
        if (Path.IsPathRooted(contained)
            || contained is "." or ".."
            || contained.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || contained.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("A standalone payload path escapes its output directory.");
        }

        return fullPath;
    }

    private static void EnsureOutputOutsideSource(string sourceRoot, string outputRoot)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(sourceRoot), outputRoot);
        if (relative == "."
            || (!Path.IsPathRooted(relative)
                && relative is not ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("The standalone payload output must not be inside a source directory.", nameof(outputRoot));
        }
    }

    private static string NormalizePath(string relativePath) => relativePath.Replace('\\', '/');
}
