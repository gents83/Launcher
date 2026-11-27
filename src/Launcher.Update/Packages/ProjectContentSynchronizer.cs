using System.Security.Cryptography;
using System.Text.Json;
using Launcher.Core.Configuration;
using Launcher.Update.Manifest;
using Launcher.Update.Sources;

namespace Launcher.Update.Packages;

public sealed record ProjectContentSyncResult(
    string ContentVersion,
    int UpdatedFiles,
    int DeletedFiles);

public interface IProjectContentSynchronizer
{
    Task<ProjectContentSyncResult> SynchronizeAsync(
        IProjectContentSource source,
        string installRoot,
        CancellationToken cancellationToken);
}

/// <summary>
/// Mirrors a validated NAS inventory into an existing launcher root without changing its layout.
/// </summary>
public sealed class ProjectContentSynchronizer : IProjectContentSynchronizer
{
    private const string StateFileName = ".project-content-state.json";
    private const string StagingDirectoryName = ".project-content-staging";
    private const string JournalFileName = "journal.json";
    private const int BufferSize = 81920;

    private static readonly JsonSerializerOptions JournalJsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    public async Task<ProjectContentSyncResult> SynchronizeAsync(
        IProjectContentSource source,
        string installRoot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(installRoot);
        cancellationToken.ThrowIfCancellationRequested();

        var canonicalRoot = Path.GetFullPath(installRoot);
        Directory.CreateDirectory(canonicalRoot);
        EnsureNoReparsePointComponents(canonicalRoot, canonicalRoot);
        var stagingRoot = Path.Combine(canonicalRoot, StagingDirectoryName);
        await RecoverPendingTransactionsAsync(canonicalRoot, stagingRoot, cancellationToken).ConfigureAwait(false);

        var inventory = ProjectContentManifestValidator.Validate(
            await source.ReadInventoryAsync(cancellationToken).ConfigureAwait(false));
        var statePath = Path.Combine(canonicalRoot, StateFileName);
        var previousState = await ReadStateAsync(canonicalRoot, statePath, cancellationToken).ConfigureAwait(false);
        var previousFiles = previousState?.Files.ToDictionary(
            static file => file.Path,
            StringComparer.OrdinalIgnoreCase) ?? new Dictionary<string, ProjectContentManifestFile>(StringComparer.OrdinalIgnoreCase);
        var currentFiles = inventory.Files.ToDictionary(
            static file => file.Path,
            StringComparer.OrdinalIgnoreCase);
        var changedFiles = new List<ProjectContentManifestFile>();
        Directory.CreateDirectory(stagingRoot);
        EnsureNoReparsePointComponents(canonicalRoot, stagingRoot);
        var transactionRoot = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(transactionRoot);
        EnsureNoReparsePointComponents(stagingRoot, transactionRoot);
        Directory.CreateDirectory(Path.Combine(transactionRoot, "new"));

        try
        {
            foreach (var file in inventory.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destinationPath = ResolveLocalPath(canonicalRoot, file.Path);
                if (await IsFileCurrentAsync(canonicalRoot, destinationPath, file, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                var stagedPath = ResolveLocalPath(Path.Combine(transactionRoot, "new"), file.Path);
                await source.CopyFileAsync(file, stagedPath, cancellationToken).ConfigureAwait(false);
                if (!await VerifyFileAsync(stagedPath, file.Bytes, file.Sha256, cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidDataException($"Project-content file '{file.Path}' does not match its inventory size and SHA-256 digest.");
                }

                changedFiles.Add(file);
            }

            var staleFiles = previousFiles.Keys
                .Where(path => !currentFiles.ContainsKey(path))
                .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (changedFiles.Count == 0
                && staleFiles.Length == 0
                && string.Equals(previousState?.ContentVersion, inventory.ContentVersion, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteDirectory(transactionRoot);
                return new ProjectContentSyncResult(inventory.ContentVersion, 0, 0);
            }

            await ValidateConfigurationSnapshotAsync(
                canonicalRoot,
                transactionRoot,
                inventory,
                changedFiles,
                cancellationToken).ConfigureAwait(false);

            var finalInventory = ProjectContentManifestValidator.Validate(
                await source.ReadInventoryAsync(cancellationToken).ConfigureAwait(false));
            if (!string.Equals(finalInventory.ContentVersion, inventory.ContentVersion, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "The project-content source changed during synchronization; installed files were left unchanged.");
            }

            var operations = await CreateOperationsAsync(
                canonicalRoot,
                transactionRoot,
                changedFiles,
                staleFiles,
                cancellationToken).ConfigureAwait(false);
            var journal = new ProjectContentUpdateJournal(inventory.ContentVersion, previousState, operations);
            await WriteJournalAsync(transactionRoot, journal, cancellationToken).ConfigureAwait(false);

            try
            {
                await ApplyOperationsAsync(
                    canonicalRoot,
                    transactionRoot,
                    operations,
                    cancellationToken).ConfigureAwait(false);
                await SaveStateAsync(canonicalRoot, statePath, transactionRoot, inventory, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                try
                {
                    await RollBackAsync(canonicalRoot, statePath, transactionRoot, journal, CancellationToken.None)
                        .ConfigureAwait(false);
                    TryDeleteDirectory(transactionRoot);
                }
                catch (Exception rollbackException)
                {
                    throw new InvalidOperationException(
                        "Project content could not be applied, and rollback is pending recovery on the next launch.",
                        new AggregateException(exception, rollbackException));
                }

                throw;
            }

            TryDeleteDirectory(transactionRoot);
            return new ProjectContentSyncResult(
                inventory.ContentVersion,
                changedFiles.Count,
                staleFiles.Length);
        }
        catch
        {
            if (!File.Exists(Path.Combine(transactionRoot, JournalFileName)))
            {
                TryDeleteDirectory(transactionRoot);
            }

            throw;
        }
    }

    private static async Task ValidateConfigurationSnapshotAsync(
        string installRoot,
        string transactionRoot,
        ProjectContentManifest inventory,
        IReadOnlyList<ProjectContentManifestFile> changedFiles,
        CancellationToken cancellationToken)
    {
        var changedByPath = changedFiles.ToDictionary(
            static file => file.Path,
            StringComparer.OrdinalIgnoreCase);
        var validationRoot = Path.Combine(transactionRoot, "validate");
        Directory.CreateDirectory(validationRoot);
        foreach (var file in inventory.Files.Where(static file =>
                     file.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourcePath = changedByPath.ContainsKey(file.Path)
                ? ResolveLocalPath(Path.Combine(transactionRoot, "new"), file.Path)
                : ResolveLocalPath(installRoot, file.Path);
            if (!File.Exists(sourcePath))
            {
                throw new InvalidDataException($"Project-content JSON file '{file.Path}' is missing from the staged and installed content.");
            }

            EnsureNoReparsePointComponents(installRoot, sourcePath);
            var validationPath = ResolveLocalPath(validationRoot, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(validationPath)!);
            File.Copy(sourcePath, validationPath, overwrite: false);
        }

        var stagedIndexPath = Path.Combine(validationRoot, "projects.json");
        if (!File.Exists(stagedIndexPath))
        {
            throw new InvalidDataException("The project-content snapshot does not contain root projects.json.");
        }

        var configuration = await LauncherConfigLoader.LoadAsync(stagedIndexPath, cancellationToken).ConfigureAwait(false);
        var invalidProject = configuration.Projects.FirstOrDefault(static project => project.Error is not null);
        if (invalidProject is not null)
        {
            throw new InvalidDataException(
                $"Project '{invalidProject.Id}' config is invalid: {invalidProject.Error}");
        }
    }

    private static async Task<IReadOnlyList<ProjectContentUpdateOperation>> CreateOperationsAsync(
        string installRoot,
        string transactionRoot,
        IReadOnlyList<ProjectContentManifestFile> changedFiles,
        IReadOnlyList<string> staleFiles,
        CancellationToken cancellationToken)
    {
        var operations = new List<ProjectContentUpdateOperation>(changedFiles.Count + staleFiles.Count);
        foreach (var file in changedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetPath = ResolveLocalPath(installRoot, file.Path);
            EnsureNoReparsePointComponents(installRoot, targetPath);
            operations.Add(await CreateOperationAsync(
                installRoot,
                transactionRoot,
                file.Path,
                delete: false,
                cancellationToken).ConfigureAwait(false));
        }

        foreach (var path in staleFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetPath = ResolveLocalPath(installRoot, path);
            EnsureNoReparsePointComponents(installRoot, targetPath);
            if (Directory.Exists(targetPath))
            {
                throw new InvalidDataException($"Managed project-content file '{path}' was replaced by a directory.");
            }

            if (File.Exists(targetPath))
            {
                operations.Add(await CreateOperationAsync(
                    installRoot,
                    transactionRoot,
                    path,
                    delete: true,
                    cancellationToken).ConfigureAwait(false));
            }
        }

        return operations;
    }

    private static async Task<ProjectContentUpdateOperation> CreateOperationAsync(
        string installRoot,
        string transactionRoot,
        string relativePath,
        bool delete,
        CancellationToken cancellationToken)
    {
        var targetPath = ResolveLocalPath(installRoot, relativePath);
        if (Directory.Exists(targetPath))
        {
            throw new InvalidDataException($"Project-content file '{relativePath}' conflicts with a local directory.");
        }

        if (!File.Exists(targetPath))
        {
            return new ProjectContentUpdateOperation(relativePath, delete, HadOriginal: false, BackupFileName: null);
        }

        EnsureNoReparsePointComponents(installRoot, targetPath);
        var backupFileName = $"{Guid.NewGuid():N}.bak";
        var backupPath = Path.Combine(transactionRoot, "backup", backupFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
        await using var source = new FileStream(
            targetPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destination = new FileStream(
            backupPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        return new ProjectContentUpdateOperation(relativePath, delete, HadOriginal: true, BackupFileName: backupFileName);
    }

    private static async Task ApplyOperationsAsync(
        string installRoot,
        string transactionRoot,
        IReadOnlyList<ProjectContentUpdateOperation> operations,
        CancellationToken cancellationToken)
    {
        foreach (var operation in operations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetPath = ResolveLocalPath(installRoot, operation.Path);
            EnsureNoReparsePointComponents(installRoot, Path.GetDirectoryName(targetPath)!);
            if (operation.Delete)
            {
                if (File.Exists(targetPath))
                {
                    File.Delete(targetPath);
                }

                continue;
            }

            var stagedPath = ResolveLocalPath(Path.Combine(transactionRoot, "new"), operation.Path);
            if (!File.Exists(stagedPath))
            {
                throw new InvalidDataException($"Staged project-content file '{operation.Path}' is missing.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            EnsureNoReparsePointComponents(installRoot, Path.GetDirectoryName(targetPath)!);
            File.Move(stagedPath, targetPath, overwrite: true);
        }
    }

    private static async Task WriteJournalAsync(
        string transactionRoot,
        ProjectContentUpdateJournal journal,
        CancellationToken cancellationToken)
    {
        var journalBytes = JsonSerializer.SerializeToUtf8Bytes(journal, JournalJsonOptions);
        var temporaryPath = Path.Combine(transactionRoot, $"{JournalFileName}.{Guid.NewGuid():N}.tmp");
        await File.WriteAllBytesAsync(temporaryPath, journalBytes, cancellationToken).ConfigureAwait(false);
        File.Move(temporaryPath, Path.Combine(transactionRoot, JournalFileName));
    }

    private static async Task SaveStateAsync(
        string installRoot,
        string statePath,
        string transactionRoot,
        ProjectContentManifest inventory,
        CancellationToken cancellationToken)
    {
        var temporaryPath = Path.Combine(transactionRoot, "content-state.json");
        await File.WriteAllBytesAsync(
            temporaryPath,
            JsonSerializer.SerializeToUtf8Bytes(inventory),
            cancellationToken).ConfigureAwait(false);
        EnsureNoReparsePointComponents(installRoot, statePath);
        File.Move(temporaryPath, statePath, overwrite: true);
    }

    private static async Task<ProjectContentManifest?> ReadStateAsync(
        string installRoot,
        string statePath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(statePath))
        {
            return null;
        }

        EnsureNoReparsePointComponents(installRoot, statePath);
        try
        {
            await using var stateStream = new FileStream(
                statePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stateStream.Length > ProjectContentManifest.MaximumManifestBytes)
            {
                return null;
            }

            using var contents = new MemoryStream();
            await stateStream.CopyToAsync(contents, cancellationToken).ConfigureAwait(false);
            return ProjectContentManifest.Parse(contents.ToArray());
        }
        catch (UpdateManifestException)
        {
            // A damaged state file cannot authorize deletion of any local content.
            return null;
        }
    }

    private static async Task RecoverPendingTransactionsAsync(
        string installRoot,
        string stagingRoot,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(stagingRoot))
        {
            return;
        }

        EnsureNoReparsePointComponents(installRoot, stagingRoot);
        foreach (var transactionRoot in Directory.EnumerateDirectories(stagingRoot)
                     .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoReparsePointComponents(stagingRoot, transactionRoot);
            var journalPath = Path.Combine(transactionRoot, JournalFileName);
            if (!File.Exists(journalPath))
            {
                TryDeleteDirectory(transactionRoot);
                continue;
            }

            var journalBytes = await File.ReadAllBytesAsync(journalPath, cancellationToken).ConfigureAwait(false);
            ProjectContentUpdateJournal journal;
            try
            {
                journal = JsonSerializer.Deserialize<ProjectContentUpdateJournal>(journalBytes, JournalJsonOptions)
                    ?? throw new InvalidDataException("The project-content recovery journal is empty.");
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("The project-content recovery journal is invalid.", exception);
            }

            var currentState = await ReadStateAsync(
                installRoot,
                Path.Combine(installRoot, StateFileName),
                cancellationToken).ConfigureAwait(false);
            if (string.Equals(currentState?.ContentVersion, journal.TargetContentVersion, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteDirectory(transactionRoot);
                continue;
            }

            await RollBackAsync(
                installRoot,
                Path.Combine(installRoot, StateFileName),
                transactionRoot,
                journal,
                cancellationToken).ConfigureAwait(false);
            TryDeleteDirectory(transactionRoot);
        }
    }

    private static async Task RollBackAsync(
        string installRoot,
        string statePath,
        string transactionRoot,
        ProjectContentUpdateJournal journal,
        CancellationToken cancellationToken)
    {
        foreach (var operation in journal.Operations.Reverse())
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProjectContentManifestValidator.ValidateProjectContentPath(operation.Path);
            var targetPath = ResolveLocalPath(installRoot, operation.Path);
            EnsureNoReparsePointComponents(installRoot, Path.GetDirectoryName(targetPath)!);
            if (operation.HadOriginal)
            {
                var backupPath = ResolveBackupPath(transactionRoot, operation.BackupFileName);
                if (!File.Exists(backupPath))
                {
                    throw new InvalidDataException($"The project-content rollback backup for '{operation.Path}' is missing.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                var temporaryPath = Path.Combine(
                    Path.GetDirectoryName(targetPath)!,
                    $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.rollback");
                File.Copy(backupPath, temporaryPath, overwrite: false);
                File.Move(temporaryPath, targetPath, overwrite: true);
            }
            else if (File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }
        }

        if (journal.PreviousState is null)
        {
            File.Delete(statePath);
        }
        else
        {
            await SaveStateAsync(
                installRoot,
                statePath,
                transactionRoot,
                journal.PreviousState,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static string ResolveBackupPath(string transactionRoot, string? backupFileName)
    {
        if (string.IsNullOrWhiteSpace(backupFileName)
            || Path.GetFileName(backupFileName) != backupFileName
            || !backupFileName.EndsWith(".bak", StringComparison.Ordinal)
            || !Guid.TryParseExact(backupFileName[..^4], "N", out _))
        {
            throw new InvalidDataException("The project-content recovery journal has an invalid backup path.");
        }

        var backupRoot = Path.Combine(transactionRoot, "backup");
        var backupPath = Path.GetFullPath(Path.Combine(backupRoot, backupFileName));
        EnsureContainedPath(backupRoot, backupPath);
        EnsureNoReparsePointComponents(transactionRoot, backupPath);
        return backupPath;
    }

    private static async Task<bool> IsFileCurrentAsync(
        string installRoot,
        string path,
        ProjectContentManifestFile file,
        CancellationToken cancellationToken)
    {
        if (Directory.Exists(path))
        {
            throw new InvalidDataException($"Project-content file '{file.Path}' conflicts with a local directory.");
        }

        if (!File.Exists(path))
        {
            return false;
        }

        EnsureNoReparsePointComponents(installRoot, path);
        return await VerifyFileAsync(path, file.Bytes, file.Sha256, cancellationToken).ConfigureAwait(false);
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

    private static string ResolveLocalPath(string rootPath, string relativePath)
    {
        ProjectContentManifestValidator.ValidateProjectContentPath(relativePath);
        var fullPath = Path.GetFullPath(Path.Combine(
            rootPath,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        EnsureContainedPath(rootPath, fullPath);
        return fullPath;
    }

    private static void EnsureContainedPath(string rootPath, string candidatePath)
    {
        var relativePath = Path.GetRelativePath(Path.GetFullPath(rootPath), Path.GetFullPath(candidatePath));
        if (Path.IsPathRooted(relativePath)
            || relativePath is "." or ".."
            || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("A project-content path escapes its configured root.");
        }
    }

    private static void EnsureNoReparsePointComponents(string rootPath, string candidatePath)
    {
        var canonicalRoot = Path.GetFullPath(rootPath);
        var canonicalCandidate = Path.GetFullPath(candidatePath);
        var relativePath = Path.GetRelativePath(canonicalRoot, canonicalCandidate);
        if (relativePath != ".")
        {
            EnsureContainedPath(canonicalRoot, canonicalCandidate);
        }

        EnsureNoReparsePointsFromVolumeRoot(canonicalRoot);
        var currentPath = canonicalRoot;
        if (relativePath == ".")
        {
            return;
        }

        foreach (var component in relativePath.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            currentPath = Path.Combine(currentPath, component);
            if (!File.Exists(currentPath) && !Directory.Exists(currentPath))
            {
                break;
            }

            if ((File.GetAttributes(currentPath) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("Project-content install paths must not contain reparse points.");
            }
        }
    }

    private static void EnsureNoReparsePointsFromVolumeRoot(string path)
    {
        var volumeRoot = Path.GetPathRoot(path)
            ?? throw new InvalidDataException("The project-content install path has no filesystem root.");
        var relative = Path.GetRelativePath(volumeRoot, path);
        var currentPath = volumeRoot;
        if ((File.GetAttributes(currentPath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("The project-content install path cannot use a reparse-point root.");
        }

        if (relative == ".")
        {
            return;
        }

        foreach (var component in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            currentPath = Path.Combine(currentPath, component);
            if (!File.Exists(currentPath) && !Directory.Exists(currentPath))
            {
                break;
            }

            if ((File.GetAttributes(currentPath) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("The project-content install path cannot contain reparse points.");
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Keep the primary update result or failure; recovery will clean any remaining state.
        }
    }

    private sealed record ProjectContentUpdateJournal(
        string TargetContentVersion,
        ProjectContentManifest? PreviousState,
        IReadOnlyList<ProjectContentUpdateOperation> Operations);

    private sealed record ProjectContentUpdateOperation(
        string Path,
        bool Delete,
        bool HadOriginal,
        string? BackupFileName);
}
