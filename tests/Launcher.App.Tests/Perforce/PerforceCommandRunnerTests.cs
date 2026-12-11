using System.Text;
using Launcher.App.Perforce;

namespace Launcher.App.Tests.Perforce;

public sealed class PerforceCommandRunnerTests
{
    [Fact]
    public void CreateStartInfo_uses_argument_list_without_password_or_shell_interpretation()
    {
        var startInfo = PerforceCommandRunner.CreateStartInfo(
            "p4",
            "p4.example.test:1666",
            "fixture-user",
            "workspace with spaces",
            ["sync"],
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        Assert.False(startInfo.UseShellExecute);
        Assert.Equal(
            ["-p", "p4.example.test:1666", "-u", "fixture-user", "-c", "workspace with spaces", "sync"],
            startInfo.ArgumentList);
        Assert.DoesNotContain("fixture-password", startInfo.ArgumentList);
    }

    [Fact]
    public void CreateStartInfo_omits_workspace_context_for_new_client_commands()
    {
        var startInfo = PerforceCommandRunner.CreateStartInfo(
            "p4",
            "p4.example.test:1666",
            "fixture-user",
            null,
            ["client", "-i"],
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        Assert.Equal(
            ["-p", "p4.example.test:1666", "-u", "fixture-user", "client", "-i"],
            startInfo.ArgumentList);
    }

    [Fact]
    public void CreateStartInfo_uses_the_discovered_cli_path_instead_of_requiring_path_updates()
    {
        var installDirectory = Directory.CreateTempSubdirectory("perforce-cli-");
        try
        {
            var executable = Path.Combine(installDirectory.FullName, "p4.exe");
            File.WriteAllText(executable, "fixture");
            var runner = new PerforceCommandRunner(new PerforceToolLocator(installDirectory.FullName, []));

            var startInfo = runner.CreateStartInfo(
                "p4.example.test:1666",
                "fixture-user",
                null,
                ["clients"]);

            Assert.Equal(executable, startInfo.FileName);
        }
        finally
        {
            installDirectory.Delete(recursive: true);
        }
    }
}
