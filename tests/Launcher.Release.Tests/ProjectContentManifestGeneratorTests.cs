using System.Security.Cryptography;
using Launcher.Release;
using Launcher.Update.Manifest;

namespace Launcher.Release.Tests;

public sealed class ProjectContentManifestGeneratorTests : IDisposable
{
    private readonly string _contentRoot = Path.Combine(Path.GetTempPath(), $"launcher-project-content-source-{Guid.NewGuid():N}");

    [Fact]
    public async Task GenerateAsync_indexes_loose_nested_files_and_atomically_writes_the_manifest_last()
    {
        await CreateValidContentAsync();
        var generator = new ProjectContentManifestGenerator();

        var generated = await generator.GenerateAsync(_contentRoot, CancellationToken.None);

        var stored = ProjectContentManifest.Parse(await File.ReadAllBytesAsync(
            Path.Combine(_contentRoot, "content-manifest.json")));
        Assert.Equal(generated.ContentVersion, stored.ContentVersion);
        Assert.Equal(
            ["images/hurricane.png", "projects.json", "projects/hurricane.json", "scripts/setup.ps1", "tools/nested/content-manifest.json", "tools/nested/readme.txt"],
            stored.Files.Select(static file => file.Path).ToArray());
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(
                Path.Combine(_contentRoot, "images", "hurricane.png")))),
            stored.Files.Single(static file => file.Path == "images/hurricane.png").Sha256);
        Assert.DoesNotContain(stored.Files, static file => file.Path == "content-manifest.json");
        Assert.Empty(Directory.GetFiles(_contentRoot, ".content-manifest.json.*.tmp"));
    }

    [Fact]
    public async Task GenerateAsync_rejects_invalid_project_configuration_without_replacing_the_current_manifest()
    {
        await CreateValidContentAsync();
        var manifestPath = Path.Combine(_contentRoot, "content-manifest.json");
        var previousManifest = "previous manifest"u8.ToArray();
        await File.WriteAllBytesAsync(manifestPath, previousManifest);
        await File.WriteAllTextAsync(Path.Combine(_contentRoot, "projects.json"), "{");

        await Assert.ThrowsAsync<InvalidDataException>(() => new ProjectContentManifestGenerator()
            .GenerateAsync(_contentRoot, CancellationToken.None));

        Assert.Equal(previousManifest, await File.ReadAllBytesAsync(manifestPath));
    }

    [Fact]
    public async Task GenerateAsync_rejects_reserved_runtime_files_without_replacing_the_current_manifest()
    {
        await CreateValidContentAsync();
        var manifestPath = Path.Combine(_contentRoot, "content-manifest.json");
        var previousManifest = "previous manifest"u8.ToArray();
        await File.WriteAllBytesAsync(manifestPath, previousManifest);
        await File.WriteAllTextAsync(Path.Combine(_contentRoot, "launcher.json"), "{}");

        await Assert.ThrowsAsync<InvalidDataException>(() => new ProjectContentManifestGenerator()
            .GenerateAsync(_contentRoot, CancellationToken.None));

        Assert.Equal(previousManifest, await File.ReadAllBytesAsync(manifestPath));
    }

    private async Task CreateValidContentAsync()
    {
        Directory.CreateDirectory(Path.Combine(_contentRoot, "projects"));
        Directory.CreateDirectory(Path.Combine(_contentRoot, "images"));
        Directory.CreateDirectory(Path.Combine(_contentRoot, "scripts"));
        Directory.CreateDirectory(Path.Combine(_contentRoot, "tools", "nested"));
        await File.WriteAllTextAsync(
            Path.Combine(_contentRoot, "projects.json"),
            """{"DefaultProject":"hurricane","Projects":[{"Id":"hurricane","Config":"projects/hurricane.json"}]}""");
        await File.WriteAllTextAsync(
            Path.Combine(_contentRoot, "projects", "hurricane.json"),
            """{"Name":"Hurricane","Root":"../workspace"}""");
        await File.WriteAllBytesAsync(Path.Combine(_contentRoot, "images", "hurricane.png"), [1, 2, 3]);
        await File.WriteAllTextAsync(Path.Combine(_contentRoot, "scripts", "setup.ps1"), "Write-Output ready");
        await File.WriteAllTextAsync(Path.Combine(_contentRoot, "tools", "nested", "content-manifest.json"), "nested resource manifest");
        await File.WriteAllTextAsync(Path.Combine(_contentRoot, "tools", "nested", "readme.txt"), "tool data");
    }

    public void Dispose()
    {
        if (Directory.Exists(_contentRoot))
        {
            Directory.Delete(_contentRoot, recursive: true);
        }
    }
}
