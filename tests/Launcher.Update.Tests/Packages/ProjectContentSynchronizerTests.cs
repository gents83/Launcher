using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Launcher.Update.Manifest;
using Launcher.Update.Packages;
using Launcher.Update.Sources;

namespace Launcher.Update.Tests.Packages;

public sealed class ProjectContentSynchronizerTests : IDisposable
{
    private readonly string _contentRoot = Path.Combine(Path.GetTempPath(), $"launcher-content-feed-{Guid.NewGuid():N}");
    private readonly string _installRoot = Path.Combine(Path.GetTempPath(), $"launcher-content-install-{Guid.NewGuid():N}");

    [Fact]
    public async Task SynchronizeAsync_scans_and_syncs_files_without_a_remote_content_manifest()
    {
        var files = CreateProjectFiles()
            .Append(new ContentFile("images/hurricane.png", [1, 2, 3]))
            .ToArray();
        await WriteLooseFilesAsync(files);

        var result = await new ProjectContentSynchronizer().SynchronizeAsync(
            new FileShareProjectContentSource(_contentRoot),
            _installRoot,
            CancellationToken.None);

        Assert.Equal(files.Length, result.UpdatedFiles);
        Assert.Equal(0, result.DeletedFiles);
        Assert.Equal(files[2].Bytes, await File.ReadAllBytesAsync(Path.Combine(_installRoot, "images", "hurricane.png")));
        Assert.False(File.Exists(Path.Combine(_installRoot, "content-manifest.json")));
    }

    [Fact]
    public async Task SynchronizeAsync_updates_same_size_files_when_their_hash_changes_without_a_manifest()
    {
        var original = new ContentFile("images/current.png", [1, 2, 3]);
        await WriteLooseFilesAsync(CreateProjectFiles().Append(original).ToArray());
        var synchronizer = new ProjectContentSynchronizer();
        await synchronizer.SynchronizeAsync(
            new FileShareProjectContentSource(_contentRoot),
            _installRoot,
            CancellationToken.None);

        var replacement = new byte[] { 4, 5, 6 };
        await File.WriteAllBytesAsync(Path.Combine(_contentRoot, "images", "current.png"), replacement);

        var result = await synchronizer.SynchronizeAsync(
            new FileShareProjectContentSource(_contentRoot),
            _installRoot,
            CancellationToken.None);

        Assert.Equal(1, result.UpdatedFiles);
        Assert.Equal(replacement, await File.ReadAllBytesAsync(Path.Combine(_installRoot, "images", "current.png")));
    }

    [Fact]
    public async Task SynchronizeAsync_ignores_a_legacy_root_manifest_during_migration()
    {
        var files = CreateProjectFiles();
        await WriteLooseFilesAsync(files);
        await File.WriteAllTextAsync(Path.Combine(_contentRoot, "content-manifest.json"), "legacy manifest");

        var result = await new ProjectContentSynchronizer().SynchronizeAsync(
            new FileShareProjectContentSource(_contentRoot),
            _installRoot,
            CancellationToken.None);

        Assert.Equal(files.Length, result.UpdatedFiles);
        Assert.False(File.Exists(Path.Combine(_installRoot, "content-manifest.json")));
    }

    [Fact]
    public async Task SynchronizeAsync_copies_loose_files_to_the_existing_flat_layout()
    {
        var files = CreateProjectFiles()
            .Append(new ContentFile("images/hurricane.png", [1, 2, 3]))
            .ToArray();
        await PublishAsync(files);
        var synchronizer = new ProjectContentSynchronizer();

        var result = await synchronizer.SynchronizeAsync(
            new FileShareProjectContentSource(_contentRoot),
            _installRoot,
            CancellationToken.None);

        Assert.Equal(files.Length, result.UpdatedFiles);
        Assert.Equal(0, result.DeletedFiles);
        using var index = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_installRoot, "projects.json")));
        Assert.Equal("hurricane", index.RootElement.GetProperty("DefaultProject").GetString());
        using var project = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(_installRoot, "projects", "hurricane.json")));
        Assert.Equal("hurricane", project.RootElement.GetProperty("Name").GetString());
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(
            Path.Combine(_installRoot, "images", "hurricane.png")));
        Assert.True(File.Exists(Path.Combine(_installRoot, ".project-content-state.json")));
        Assert.False(File.Exists(Path.Combine(_installRoot, "content-manifest.json")));
    }

    [Fact]
    public async Task SynchronizeAsync_removes_stale_managed_files_but_preserves_untracked_local_files()
    {
        var initialFiles = CreateProjectFiles()
            .Append(new ContentFile("images/old.png", [1]))
            .Append(new ContentFile("retired.txt", "old"u8.ToArray()))
            .ToArray();
        await PublishAsync(initialFiles);
        var synchronizer = new ProjectContentSynchronizer();
        await synchronizer.SynchronizeAsync(
            new FileShareProjectContentSource(_contentRoot),
            _installRoot,
            CancellationToken.None);
        var untrackedPath = Path.Combine(_installRoot, "user-note.txt");
        await File.WriteAllTextAsync(untrackedPath, "keep");

        var nextFiles = CreateProjectFiles()
            .Append(new ContentFile("images/old.png", [1]))
            .Append(new ContentFile("scripts/setup.ps1", "Write-Output ready"u8.ToArray()))
            .ToArray();
        await PublishAsync(nextFiles);

        var result = await synchronizer.SynchronizeAsync(
            new FileShareProjectContentSource(_contentRoot),
            _installRoot,
            CancellationToken.None);

        Assert.Equal(1, result.DeletedFiles);
        Assert.False(File.Exists(Path.Combine(_installRoot, "retired.txt")));
        Assert.True(File.Exists(Path.Combine(_installRoot, "images", "old.png")));
        Assert.Equal("keep", await File.ReadAllTextAsync(untrackedPath));
        Assert.Equal("Write-Output ready", await File.ReadAllTextAsync(
            Path.Combine(_installRoot, "scripts", "setup.ps1")));
    }

    [Fact]
    public async Task SynchronizeAsync_rejects_file_hash_mismatch_without_changing_the_last_good_tree()
    {
        var originalImage = new ContentFile("images/current.png", [1, 2, 3]);
        var originalFiles = CreateProjectFiles().Append(originalImage).ToArray();
        await WriteLooseFilesAsync(originalFiles);
        var firstInventory = CreateInventory(originalFiles);
        var synchronizer = new ProjectContentSynchronizer();
        await synchronizer.SynchronizeAsync(
            new FileShareProjectContentSource(_contentRoot),
            _installRoot,
            CancellationToken.None);

        var expectedImage = new ContentFile("images/current.png", [7, 8, 9]);
        var transferredImage = new ContentFile("images/current.png", [4, 5, 6]);
        var nextFiles = CreateProjectFiles().Append(expectedImage).ToArray();
        var source = new ChangingProjectContentSource(
            CreateInventory(nextFiles),
            CreateInventory(nextFiles),
            CreateProjectFiles().Append(transferredImage).ToArray());

        await Assert.ThrowsAsync<InvalidDataException>(() => synchronizer.SynchronizeAsync(
            source,
            _installRoot,
            CancellationToken.None));

        Assert.Equal(originalImage.Bytes, await File.ReadAllBytesAsync(
            Path.Combine(_installRoot, originalImage.Path.Replace('/', Path.DirectorySeparatorChar))));
        var localState = ProjectContentManifest.Parse(await File.ReadAllBytesAsync(
            Path.Combine(_installRoot, ".project-content-state.json")));
        Assert.Equal(firstInventory.ContentVersion, localState.ContentVersion);
    }

    [Fact]
    public async Task SynchronizeAsync_keeps_last_good_tree_when_the_remote_inventory_changes_before_apply()
    {
        var originalImage = new ContentFile("images/current.png", [1, 2, 3]);
        var initialFiles = CreateProjectFiles().Append(originalImage).ToArray();
        await WriteLooseFilesAsync(initialFiles);
        var synchronizer = new ProjectContentSynchronizer();
        await synchronizer.SynchronizeAsync(
            new FileShareProjectContentSource(_contentRoot),
            _installRoot,
            CancellationToken.None);
        var previousState = ProjectContentManifest.Parse(await File.ReadAllBytesAsync(
            Path.Combine(_installRoot, ".project-content-state.json")));

        var nextFiles = CreateProjectFiles()
            .Append(new ContentFile("images/current.png", [4, 5, 6]))
            .ToArray();
        var changedFiles = nextFiles.Append(new ContentFile("images/added.png", [7, 8, 9])).ToArray();
        var source = new ChangingProjectContentSource(
            CreateInventory(nextFiles),
            CreateInventory(changedFiles),
            nextFiles);

        await Assert.ThrowsAsync<InvalidDataException>(() => synchronizer.SynchronizeAsync(
            source,
            _installRoot,
            CancellationToken.None));

        Assert.Equal(originalImage.Bytes, await File.ReadAllBytesAsync(
            Path.Combine(_installRoot, originalImage.Path.Replace('/', Path.DirectorySeparatorChar))));
        Assert.False(File.Exists(Path.Combine(_installRoot, "images", "added.png")));
        var state = ProjectContentManifest.Parse(await File.ReadAllBytesAsync(
            Path.Combine(_installRoot, ".project-content-state.json")));
        Assert.Equal(previousState.ContentVersion, state.ContentVersion);
    }

    [Fact]
    public async Task SynchronizeAsync_recovers_an_interrupted_file_transaction_before_contacting_nas()
    {
        Directory.CreateDirectory(_installRoot);
        var originalImage = new ContentFile("images/current.png", [1, 2, 3]);
        var previousFiles = CreateProjectFiles().Append(originalImage).Select(static file => new ProjectContentManifestFile
        {
            Path = file.Path,
            Bytes = file.Bytes.LongLength,
            Sha256 = Convert.ToHexString(SHA256.HashData(file.Bytes))
        }).ToArray();
        var previousState = new ProjectContentManifest
        {
            SchemaVersion = 1,
            ContentVersion = ProjectContentManifest.ComputeContentVersion(previousFiles),
            Files = previousFiles
        };
        await File.WriteAllBytesAsync(
            Path.Combine(_installRoot, ".project-content-state.json"),
            JsonSerializer.SerializeToUtf8Bytes(previousState));
        foreach (var file in CreateProjectFiles().Append(new ContentFile("images/current.png", [4, 5, 6])))
        {
            var path = Path.Combine(_installRoot, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, file.Bytes);
        }

        var stagingRoot = Path.Combine(_installRoot, ".project-content-staging");
        var transactionRoot = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
        var backupRoot = Path.Combine(transactionRoot, "backup");
        Directory.CreateDirectory(backupRoot);
        var backupFileName = $"{Guid.NewGuid():N}.bak";
        await File.WriteAllBytesAsync(Path.Combine(backupRoot, backupFileName), originalImage.Bytes);
        var addedPath = Path.Combine(_installRoot, "images", "added.png");
        await File.WriteAllBytesAsync(addedPath, [9, 9, 9]);
        var targetFiles = previousFiles.Append(new ProjectContentManifestFile
        {
            Path = "images/added.png",
            Bytes = 3,
            Sha256 = Convert.ToHexString(SHA256.HashData([9, 9, 9]))
        }).ToArray();
        var journal = new
        {
            TargetContentVersion = ProjectContentManifest.ComputeContentVersion(targetFiles),
            PreviousState = previousState,
            Operations = new object[]
            {
                new { Path = "images/current.png", Delete = false, HadOriginal = true, BackupFileName = backupFileName },
                new { Path = "images/added.png", Delete = false, HadOriginal = false, BackupFileName = (string?)null }
            }
        };
        await File.WriteAllBytesAsync(
            Path.Combine(transactionRoot, "journal.json"),
            JsonSerializer.SerializeToUtf8Bytes(journal));

        await Assert.ThrowsAsync<IOException>(() => new ProjectContentSynchronizer().SynchronizeAsync(
            new UnavailableProjectContentSource(),
            _installRoot,
            CancellationToken.None));

        Assert.Equal(originalImage.Bytes, await File.ReadAllBytesAsync(
            Path.Combine(_installRoot, originalImage.Path.Replace('/', Path.DirectorySeparatorChar))));
        Assert.False(File.Exists(addedPath));
        var restoredState = ProjectContentManifest.Parse(await File.ReadAllBytesAsync(
            Path.Combine(_installRoot, ".project-content-state.json")));
        Assert.Equal(previousState.ContentVersion, restoredState.ContentVersion);
        Assert.False(Directory.Exists(transactionRoot));
    }

    private static ProjectContentManifest CreateInventory(IReadOnlyList<ContentFile> files)
    {
        var entries = files.Select(static file => new ProjectContentManifestFile
        {
            Path = file.Path,
            Bytes = file.Bytes.LongLength,
            Sha256 = Convert.ToHexString(SHA256.HashData(file.Bytes))
        }).ToArray();
        return new ProjectContentManifest
        {
            SchemaVersion = ProjectContentManifest.SupportedSchemaVersion,
            ContentVersion = ProjectContentManifest.ComputeContentVersion(entries),
            Files = entries
        };
    }

    private async Task WriteLooseFilesAsync(IReadOnlyList<ContentFile> files)
    {
        if (Directory.Exists(_contentRoot))
        {
            Directory.Delete(_contentRoot, recursive: true);
        }

        Directory.CreateDirectory(_contentRoot);
        foreach (var file in files)
        {
            var path = Path.Combine(_contentRoot, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, file.Bytes);
        }
    }

    private async Task<ProjectContentManifest> PublishAsync(
        IReadOnlyList<ContentFile> files,
        IReadOnlyList<ContentFile>? sourceFiles = null)
    {
        if (Directory.Exists(_contentRoot))
        {
            Directory.Delete(_contentRoot, recursive: true);
        }

        Directory.CreateDirectory(_contentRoot);
        foreach (var file in sourceFiles ?? files)
        {
            var path = Path.Combine(_contentRoot, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, file.Bytes);
        }

        var manifestFiles = files.Select(static file => new ProjectContentManifestFile
        {
            Path = file.Path,
            Bytes = file.Bytes.LongLength,
            Sha256 = Convert.ToHexString(SHA256.HashData(file.Bytes))
        }).ToArray();
        return await PublishManifestAsync(manifestFiles);
    }

    private async Task<ProjectContentManifest> PublishAsync(
        IReadOnlyList<ProjectContentManifestFile> manifestFiles,
        IReadOnlyList<ContentFile> sourceFiles)
    {
        if (Directory.Exists(_contentRoot))
        {
            Directory.Delete(_contentRoot, recursive: true);
        }

        Directory.CreateDirectory(_contentRoot);
        foreach (var file in sourceFiles)
        {
            var path = Path.Combine(_contentRoot, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, file.Bytes);
        }

        return await PublishManifestAsync(manifestFiles);
    }

    private async Task<ProjectContentManifest> PublishManifestAsync(
        IReadOnlyList<ProjectContentManifestFile> files)
    {
        var manifest = new ProjectContentManifest
        {
            SchemaVersion = 1,
            ContentVersion = ProjectContentManifest.ComputeContentVersion(files),
            Files = files
        };
        await File.WriteAllBytesAsync(
            Path.Combine(_contentRoot, "content-manifest.json"),
            JsonSerializer.SerializeToUtf8Bytes(manifest));
        return manifest;
    }

    private static ContentFile[] CreateProjectFiles() =>
    [
        new("projects.json", """
            {"DefaultProject":"hurricane","Projects":[{"Id":"hurricane","Config":"projects/hurricane.json"}]}
            """u8.ToArray()),
        new("projects/hurricane.json", """
            {"Name":"hurricane","Root":"../workspace"}
            """u8.ToArray())
    ];

    public void Dispose()
    {
        if (Directory.Exists(_contentRoot))
        {
            Directory.Delete(_contentRoot, recursive: true);
        }

        if (Directory.Exists(_installRoot))
        {
            Directory.Delete(_installRoot, recursive: true);
        }
    }

    private sealed class ChangingProjectContentSource : IProjectContentSource
    {
        private readonly ProjectContentManifest _firstInventory;
        private readonly ProjectContentManifest _secondInventory;
        private readonly Dictionary<string, byte[]> _files;
        private int _readCount;

        public ChangingProjectContentSource(
            ProjectContentManifest firstInventory,
            ProjectContentManifest secondInventory,
            IReadOnlyList<ContentFile> files)
        {
            _firstInventory = firstInventory;
            _secondInventory = secondInventory;
            _files = files.ToDictionary(static file => file.Path, static file => file.Bytes, StringComparer.OrdinalIgnoreCase);
        }

        public Task<ProjectContentManifest> ReadInventoryAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var inventory = Interlocked.Increment(ref _readCount) == 1 ? _firstInventory : _secondInventory;
            return Task.FromResult(inventory);
        }

        public async Task CopyFileAsync(
            ProjectContentManifestFile file,
            string destinationPath,
            CancellationToken cancellationToken)
        {
            if (!_files.TryGetValue(file.Path, out var bytes))
            {
                throw new IOException($"Test source does not contain '{file.Path}'.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            await File.WriteAllBytesAsync(destinationPath, bytes, cancellationToken);
        }
    }

    private sealed class UnavailableProjectContentSource : IProjectContentSource
    {
        public Task<ProjectContentManifest> ReadInventoryAsync(CancellationToken cancellationToken) =>
            throw new IOException("NAS unavailable.");

        public Task CopyFileAsync(
            ProjectContentManifestFile file,
            string destinationPath,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed record ContentFile(string Path, byte[] Bytes);

}
