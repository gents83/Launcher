using System.Text.Json;
using Launcher.Update.Manifest;

namespace Launcher.Update.Tests.Manifest;

public sealed class ProjectContentManifestTests
{
    [Fact]
    public void Parse_accepts_a_valid_manifest_with_a_flat_launcher_content_tree()
    {
        var entries = new[]
        {
            CreateFile("projects.json", "{}"u8.ToArray()),
            CreateFile("projects/hurricane.json", "{}"u8.ToArray()),
            CreateFile("images/hurricane.png", [1, 2, 3])
        };
        var manifest = CreateManifest(entries);

        var parsed = ProjectContentManifest.Parse(JsonSerializer.SerializeToUtf8Bytes(manifest));

        Assert.Equal(1, parsed.SchemaVersion);
        Assert.Equal(manifest.ContentVersion, parsed.ContentVersion);
        Assert.Equal(entries.Select(static entry => entry.Path), parsed.Files.Select(static entry => entry.Path));
    }

    [Theory]
    [InlineData("../outside.json")]
    [InlineData("/rooted.json")]
    [InlineData("C:/outside.json")]
    [InlineData("projects\\outside.json")]
    [InlineData("projects/../outside.json")]
    [InlineData("launcher.json")]
    [InlineData("deps/evil.dll")]
    [InlineData("content-manifest.json")]
    [InlineData("launcher.json/child.txt")]
    [InlineData("images/bad*.png")]
    [InlineData("images/bad<name>.png")]
    public void Parse_rejects_unsafe_or_reserved_paths(string path)
    {
        var manifest = CreateManifest([CreateFile(path, "x"u8.ToArray())]);

        Assert.Throws<UpdateManifestException>(() => ProjectContentManifest.Parse(
            JsonSerializer.SerializeToUtf8Bytes(manifest)));
    }

    [Fact]
    public void Parse_rejects_duplicate_paths_ignoring_case()
    {
        var manifest = CreateManifest(
        [
            CreateFile("projects.json", "{}"u8.ToArray()),
            CreateFile("images/icon.png", [1]),
            CreateFile("Images/ICON.PNG", [2])
        ]);

        Assert.Throws<UpdateManifestException>(() => ProjectContentManifest.Parse(
            JsonSerializer.SerializeToUtf8Bytes(manifest)));
    }

    [Fact]
    public void Parse_rejects_file_and_directory_path_collisions()
    {
        var manifest = CreateManifest(
        [
            CreateFile("projects.json", "{}"u8.ToArray()),
            CreateFile("images", [1]),
            CreateFile("images/icon.png", [2])
        ]);

        Assert.Throws<UpdateManifestException>(() => ProjectContentManifest.Parse(
            JsonSerializer.SerializeToUtf8Bytes(manifest)));
    }

    [Fact]
    public void Parse_rejects_a_manifest_without_the_root_projects_index()
    {
        var manifest = CreateManifest([CreateFile("theme.json", "{}"u8.ToArray())]);

        Assert.Throws<UpdateManifestException>(() => ProjectContentManifest.Parse(
            JsonSerializer.SerializeToUtf8Bytes(manifest)));
    }

    [Fact]
    public void Parse_rejects_a_content_version_that_does_not_match_the_file_inventory()
    {
        var manifest = CreateManifest([CreateFile("projects.json", "{}"u8.ToArray())]) with
        {
            ContentVersion = new string('0', 64)
        };

        Assert.Throws<UpdateManifestException>(() => ProjectContentManifest.Parse(
            JsonSerializer.SerializeToUtf8Bytes(manifest)));
    }

    [Fact]
    public void Parse_rejects_null_metadata_instead_of_throwing_null_reference_exceptions()
    {
        var nullVersion = """
            {"SchemaVersion":1,"ContentVersion":null,"Files":[{"Path":"projects.json","Bytes":2,"Sha256":"44136FA355B3678A1146AD16F7E8649E94FB4FC21FE77E8310C060F61CAaff8A"}]}
            """;
        var nullHash = """
            {"SchemaVersion":1,"ContentVersion":"0000000000000000000000000000000000000000000000000000000000000000","Files":[{"Path":"projects.json","Bytes":2,"Sha256":null}]}
            """;

        Assert.Throws<UpdateManifestException>(() => ProjectContentManifest.Parse(
            System.Text.Encoding.UTF8.GetBytes(nullVersion)));
        Assert.Throws<UpdateManifestException>(() => ProjectContentManifest.Parse(
            System.Text.Encoding.UTF8.GetBytes(nullHash)));
    }

    [Fact]
    public void Parse_rejects_unknown_fields_and_oversized_manifest_data()
    {
        var unknownField = """
            {"SchemaVersion":1,"ContentVersion":"0000000000000000000000000000000000000000000000000000000000000000","Files":[],"Extra":true}
            """;

        Assert.Throws<UpdateManifestException>(() => ProjectContentManifest.Parse(
            System.Text.Encoding.UTF8.GetBytes(unknownField)));
        Assert.Throws<UpdateManifestException>(() => ProjectContentManifest.Parse(
            new byte[ProjectContentManifest.MaximumManifestBytes + 1]));
    }

    private static ProjectContentManifestFile CreateFile(string path, byte[] bytes) => new()
    {
        Path = path,
        Bytes = bytes.Length,
        Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
    };

    private static ProjectContentManifest CreateManifest(IReadOnlyList<ProjectContentManifestFile> files) => new()
    {
        SchemaVersion = 1,
        ContentVersion = ProjectContentManifest.ComputeContentVersion(files),
        Files = files
    };
}
