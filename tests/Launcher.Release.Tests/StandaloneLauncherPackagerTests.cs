using System.Text.Json;
using Launcher.Release;

namespace Launcher.Release.Tests;

public sealed class StandaloneLauncherPackagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"launcher-standalone-package-{Guid.NewGuid():N}");
    private readonly string _runtimeRoot;
    private readonly string _contentRoot;

    public StandaloneLauncherPackagerTests()
    {
        _runtimeRoot = Path.Combine(_root, "runtime");
        _contentRoot = Path.Combine(_root, "nas-projects");
        Directory.CreateDirectory(Path.Combine(_runtimeRoot, "deps"));
        Directory.CreateDirectory(Path.Combine(_runtimeRoot, "seed-feed", "stable", "packages"));
        File.WriteAllText(Path.Combine(_runtimeRoot, "LAUNCHER.exe"), "shim");
        File.WriteAllText(Path.Combine(_runtimeRoot, "launcher.json"), "deployment descriptor");
        File.WriteAllText(Path.Combine(_runtimeRoot, "deps", "Launcher.Bootstrapper.exe"), "bootstrapper");
        File.WriteAllText(Path.Combine(_runtimeRoot, "deps", "Launcher.Bootstrapper.dll"), "runtime dependency");
        File.WriteAllText(
            Path.Combine(_runtimeRoot, "seed-feed", "stable", "latest.json"),
            """{"SchemaVersion":2,"Channel":"stable","Version":"1.2.3","RuntimeIdentifier":"win-x64","PackagePath":"packages/Launcher-1.2.3-win-x64.zip","PackageBytes":5,"PackageSha256":"2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B9824"}""");
        File.WriteAllBytes(
            Path.Combine(_runtimeRoot, "seed-feed", "stable", "packages", "Launcher-1.2.3-win-x64.zip"),
            "hello"u8.ToArray());
        File.WriteAllText(Path.Combine(_runtimeRoot, "projects.json"), "legacy config must not be copied");
    }

    [Fact]
    public async Task CreateAsync_does_not_seed_local_content_ownership_state()
    {
        await PublishContentAsync(CreateProjectFiles());
        var outputRoot = Path.Combine(_root, "standalone-without-state");

        await new StandaloneLauncherPackager().CreateAsync(
            _runtimeRoot,
            _contentRoot,
            outputRoot,
            CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(outputRoot, ".project-content-state.json")));
    }

    [Fact]
    public async Task CreateAsync_copies_only_runtime_files_and_loose_project_content()
    {
        var projectFiles = CreateProjectFiles();
        await PublishContentAsync(projectFiles);
        var outputRoot = Path.Combine(_root, "standalone");

        var result = await new StandaloneLauncherPackager().CreateAsync(
            _runtimeRoot,
            _contentRoot,
            outputRoot,
            CancellationToken.None);

        Assert.Equal(outputRoot, result.OutputDirectory);
        Assert.Equal(3, result.ProjectContentFileCount);
        Assert.Equal("bootstrapper", await File.ReadAllTextAsync(Path.Combine(outputRoot, "deps", "Launcher.Bootstrapper.exe")));
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(
            outputRoot, "seed-feed", "stable", "packages", "Launcher-1.2.3-win-x64.zip")));
        Assert.Equal("hurricane", JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(outputRoot, "projects.json"))).RootElement.GetProperty("DefaultProject").GetString());
        Assert.True(File.Exists(Path.Combine(outputRoot, "images", "icon.png")));
        Assert.False(File.Exists(Path.Combine(outputRoot, "content-manifest.json")));
        Assert.False(File.Exists(Path.Combine(outputRoot, ".project-content-state.json")));
    }

    [Fact]
    public async Task CreateAsync_packages_current_loose_files_without_a_remote_manifest()
    {
        var projectFiles = CreateProjectFiles();
        await PublishContentAsync(projectFiles);
        var modifiedBytes = "modified"u8.ToArray();
        await File.WriteAllBytesAsync(Path.Combine(_contentRoot, "images", "icon.png"), modifiedBytes);
        var outputRoot = Path.Combine(_root, "current-content");

        await new StandaloneLauncherPackager().CreateAsync(
            _runtimeRoot,
            _contentRoot,
            outputRoot,
            CancellationToken.None);

        Assert.Equal(modifiedBytes, await File.ReadAllBytesAsync(Path.Combine(outputRoot, "images", "icon.png")));
        Assert.False(File.Exists(Path.Combine(outputRoot, "content-manifest.json")));
        Assert.False(File.Exists(Path.Combine(outputRoot, ".project-content-state.json")));
    }

    private async Task PublishContentAsync(IReadOnlyList<ContentFile> files)
    {
        Directory.CreateDirectory(_contentRoot);
        foreach (var file in files)
        {
            var path = Path.Combine(_contentRoot, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, file.Bytes);
        }
    }

    private static ContentFile[] CreateProjectFiles() =>
    [
        new("projects.json", """
            {"DefaultProject":"hurricane","Projects":[{"Id":"hurricane","Config":"projects/hurricane.json"}]}
            """u8.ToArray()),
        new("projects/hurricane.json", """
            {"Name":"hurricane","Root":"../workspace"}
            """u8.ToArray()),
        new("images/icon.png", [1, 2, 3])
    ];

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed record ContentFile(string Path, byte[] Bytes);
}
