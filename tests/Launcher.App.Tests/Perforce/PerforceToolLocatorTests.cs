using Launcher.App.Perforce;

namespace Launcher.App.Tests.Perforce;

public sealed class PerforceToolLocatorTests
{
    [Fact]
    public void Locate_finds_both_tools_in_a_path_directory()
    {
        var installDirectory = Directory.CreateTempSubdirectory("perforce-tools-");
        try
        {
            var p4 = Path.Combine(installDirectory.FullName, "p4.exe");
            var p4v = Path.Combine(installDirectory.FullName, "p4v.exe");
            File.WriteAllText(p4, "fixture");
            File.WriteAllText(p4v, "fixture");
            var locator = new PerforceToolLocator(installDirectory.FullName, []);

            var result = locator.Locate();

            Assert.Equal(p4, result.P4Executable);
            Assert.Equal(p4v, result.P4vExecutable);
            Assert.True(result.IsComplete);
        }
        finally
        {
            installDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Locate_reports_each_missing_tool_independently()
    {
        var installDirectory = Directory.CreateTempSubdirectory("perforce-tools-");
        try
        {
            var p4 = Path.Combine(installDirectory.FullName, "p4.exe");
            File.WriteAllText(p4, "fixture");
            var locator = new PerforceToolLocator(installDirectory.FullName, []);

            var result = locator.Locate();

            Assert.Equal(p4, result.P4Executable);
            Assert.Null(result.P4vExecutable);
            Assert.False(result.IsComplete);
        }
        finally
        {
            installDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ResolveP4Executable_finds_the_cli_without_requiring_p4v()
    {
        var installDirectory = Directory.CreateTempSubdirectory("perforce-cli-");
        try
        {
            var p4 = Path.Combine(installDirectory.FullName, "p4.exe");
            File.WriteAllText(p4, "fixture");
            var locator = new PerforceToolLocator(installDirectory.FullName, []);

            Assert.Equal(p4, locator.ResolveP4Executable());
        }
        finally
        {
            installDirectory.Delete(recursive: true);
        }
    }
}
