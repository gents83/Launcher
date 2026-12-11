using Launcher.App.Perforce;

namespace Launcher.App.Tests.Perforce;

public sealed class PerforceToolPathResolutionTests
{
    [Fact]
    public void ResolveP4vExecutable_uses_the_configured_path_when_it_exists()
    {
        var root = Directory.CreateTempSubdirectory("perforce-p4v-");
        try
        {
            var configuredDirectory = Directory.CreateDirectory(Path.Combine(root.FullName, "configured"));
            var detectedDirectory = Directory.CreateDirectory(Path.Combine(root.FullName, "detected"));
            var configuredP4v = Path.Combine(configuredDirectory.FullName, "p4v.exe");
            File.WriteAllText(configuredP4v, "configured");
            File.WriteAllText(Path.Combine(detectedDirectory.FullName, "p4v.exe"), "detected");
            var locator = new PerforceToolLocator(string.Empty, [detectedDirectory.FullName]);

            var result = locator.ResolveP4vExecutable(configuredP4v);

            Assert.Equal(configuredP4v, result);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ResolveP4vExecutable_falls_back_to_the_detected_installation()
    {
        var root = Directory.CreateTempSubdirectory("perforce-p4v-");
        try
        {
            var detectedDirectory = Directory.CreateDirectory(Path.Combine(root.FullName, "detected"));
            var detectedP4v = Path.Combine(detectedDirectory.FullName, "p4v.exe");
            File.WriteAllText(detectedP4v, "detected");
            var locator = new PerforceToolLocator(string.Empty, [detectedDirectory.FullName]);

            var result = locator.ResolveP4vExecutable(Path.Combine(root.FullName, "missing", "p4v.exe"));

            Assert.Equal(detectedP4v, result);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
