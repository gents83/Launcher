using System.Security.Cryptography;
using Launcher.Update.Manifest;
using Launcher.Update.Sources;

namespace Launcher.Update.Tests.Sources;

public sealed class FileShareProjectContentSourceTests : IDisposable
{
    private readonly string _contentRoot = Path.Combine(Path.GetTempPath(), $"launcher-project-content-{Guid.NewGuid():N}");

    [Fact]
    public async Task ReadInventoryAsync_scans_loose_files_without_a_remote_manifest()
    {
        var files = CreateValidContentFiles();
        await WriteFilesAsync(files);
        var expected = CreateInventory(files);
        var source = new FileShareProjectContentSource(_contentRoot);

        var actual = await source.ReadInventoryAsync(CancellationToken.None);

        Assert.Equal(expected.ContentVersion, actual.ContentVersion);
        Assert.Equal(
            ["images/sub/hurricane.png", "projects.json", "projects/hurricane.json"],
            actual.Files.Select(static file => file.Path).ToArray());
        Assert.False(File.Exists(Path.Combine(_contentRoot, "content-manifest.json")));
    }

    [Fact]
    public async Task ReadInventoryAsync_ignores_legacy_root_manifest_and_temporary_manifest_files()
    {
        var files = CreateValidContentFiles();
        await WriteFilesAsync(files);
        await File.WriteAllBytesAsync(
            Path.Combine(_contentRoot, "content-manifest.json"),
            new byte[ProjectContentManifest.MaximumManifestBytes + 1]);
        await File.WriteAllTextAsync(
            Path.Combine(_contentRoot, ".content-manifest.json.legacy.tmp"),
            "legacy temporary metadata");

        var actual = await new FileShareProjectContentSource(_contentRoot)
            .ReadInventoryAsync(CancellationToken.None);

        Assert.Equal(files.Length, actual.Files.Count);
        Assert.DoesNotContain(actual.Files, static file => file.Path == "content-manifest.json");
        Assert.DoesNotContain(actual.Files, static file => file.Path == ".content-manifest.json.legacy.tmp");
    }

    [Fact]
    public async Task CopyFileAsync_copies_nested_loose_files_from_the_content_root()
    {
        var fileBytes = new byte[] { 1, 2, 3, 4 };
        await WriteFilesAsync([new ContentFile("images/sub/hurricane.png", fileBytes)]);
        var file = CreateManifestFile("images/sub/hurricane.png", fileBytes);
        var destination = Path.Combine(Path.GetTempPath(), $"launcher-project-content-copy-{Guid.NewGuid():N}.tmp");
        var source = new FileShareProjectContentSource(_contentRoot);

        try
        {
            await source.CopyFileAsync(file, destination, CancellationToken.None);

            Assert.Equal(fileBytes, await File.ReadAllBytesAsync(destination));
        }
        finally
        {
            File.Delete(destination);
        }
    }

    [Fact]
    public async Task CopyFileAsync_rejects_traversal_without_reading_a_remote_manifest()
    {
        var outsidePath = Path.Combine(Path.GetDirectoryName(_contentRoot)!, "outside-project-content.txt");
        await File.WriteAllTextAsync(outsidePath, "outside");
        var destination = Path.Combine(Path.GetTempPath(), $"launcher-project-content-copy-{Guid.NewGuid():N}.tmp");
        var source = new FileShareProjectContentSource(_contentRoot);

        try
        {
            await Assert.ThrowsAsync<UpdateManifestException>(() => source.CopyFileAsync(
                CreateManifestFile("../outside-project-content.txt", "outside"u8.ToArray()),
                destination,
                CancellationToken.None));

            Assert.False(File.Exists(destination));
        }
        finally
        {
            File.Delete(outsidePath);
            File.Delete(destination);
        }
    }

    private async Task WriteFilesAsync(IReadOnlyList<ContentFile> files)
    {
        Directory.CreateDirectory(_contentRoot);
        foreach (var file in files)
        {
            var path = Path.Combine(_contentRoot, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, file.Bytes);
        }
    }

    private static ContentFile[] CreateValidContentFiles() =>
    [
        new("projects.json", """{"DefaultProject":"hurricane","Projects":[{"Id":"hurricane","Config":"projects/hurricane.json"}]}"""u8.ToArray()),
        new("projects/hurricane.json", """{"Name":"Hurricane","Root":"../workspace","Buttons":[]}"""u8.ToArray()),
        new("images/sub/hurricane.png", [1, 2, 3, 4])
    ];

    private static ProjectContentManifest CreateInventory(IReadOnlyList<ContentFile> files)
    {
        var entries = files.Select(static file => CreateManifestFile(file.Path, file.Bytes)).ToArray();
        return new ProjectContentManifest
        {
            SchemaVersion = ProjectContentManifest.SupportedSchemaVersion,
            ContentVersion = ProjectContentManifest.ComputeContentVersion(entries),
            Files = entries
        };
    }

    private static ProjectContentManifestFile CreateManifestFile(string path, byte[] bytes) => new()
    {
        Path = path,
        Bytes = bytes.Length,
        Sha256 = Convert.ToHexString(SHA256.HashData(bytes))
    };

    public void Dispose()
    {
        if (Directory.Exists(_contentRoot))
        {
            Directory.Delete(_contentRoot, recursive: true);
        }
    }

    private sealed record ContentFile(string Path, byte[] Bytes);
}
