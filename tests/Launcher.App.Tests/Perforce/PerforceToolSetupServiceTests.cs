using Launcher.App.Perforce;

namespace Launcher.App.Tests.Perforce;

public sealed class PerforceToolSetupServiceTests
{
    [Fact]
    public async Task EnsureAvailableAsync_does_not_install_when_user_declines()
    {
        var tools = new MutablePerforceToolLocator(new PerforceToolAvailability(null, null));
        var installer = new RecordingPerforceClientInstaller();
        var service = new PerforceToolSetupService(tools, installer);

        var result = await service.EnsureAvailableAsync(installApproved: false);

        Assert.False(result.IsComplete);
        Assert.Equal(0, installer.InstallCount);
    }

    [Fact]
    public async Task EnsureAvailableAsync_skips_install_when_both_tools_are_already_available()
    {
        var available = new PerforceToolAvailability("C:\\Perforce\\p4.exe", "C:\\Perforce\\p4v.exe");
        var tools = new MutablePerforceToolLocator(available);
        var installer = new RecordingPerforceClientInstaller();
        var service = new PerforceToolSetupService(tools, installer);

        var result = await service.EnsureAvailableAsync(installApproved: true);

        Assert.Equal(available, result);
        Assert.Equal(0, installer.InstallCount);
    }

    [Fact]
    public async Task EnsureAvailableAsync_installs_then_rechecks_both_tools()
    {
        var tools = new MutablePerforceToolLocator(new PerforceToolAvailability(null, null));
        var installer = new RecordingPerforceClientInstaller(() =>
        {
            tools.Availability = new PerforceToolAvailability("C:\\Perforce\\p4.exe", "C:\\Perforce\\p4v.exe");
            return Task.CompletedTask;
        });
        var service = new PerforceToolSetupService(tools, installer);

        var result = await service.EnsureAvailableAsync(installApproved: true);

        Assert.True(result.IsComplete);
        Assert.Equal(1, installer.InstallCount);
    }

    [Fact]
    public async Task EnsureAvailableAsync_accepts_a_locally_valid_configured_p4v_path()
    {
        var installDirectory = Directory.CreateTempSubdirectory("perforce-project-p4v-");
        try
        {
            var configuredP4v = Path.Combine(installDirectory.FullName, "p4v.exe");
            File.WriteAllText(configuredP4v, "fixture");
            var tools = new MutablePerforceToolLocator(
                new PerforceToolAvailability("C:\\Perforce\\p4.exe", null));
            var installer = new RecordingPerforceClientInstaller();
            var service = new PerforceToolSetupService(tools, installer);

            var result = await service.EnsureAvailableAsync(
                installApproved: true,
                configuredP4vPath: configuredP4v);

            Assert.True(result.IsComplete);
            Assert.Equal(configuredP4v, result.P4vExecutable);
            Assert.Equal(0, installer.InstallCount);
        }
        finally
        {
            installDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task EnsureAvailableAsync_reports_missing_tools_when_installer_did_not_make_them_available()
    {
        var tools = new MutablePerforceToolLocator(new PerforceToolAvailability(null, null));
        var installer = new RecordingPerforceClientInstaller();
        var service = new PerforceToolSetupService(tools, installer);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.EnsureAvailableAsync(installApproved: true));

        Assert.Contains("p4", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("P4V", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, installer.InstallCount);
    }

    private sealed class MutablePerforceToolLocator(PerforceToolAvailability availability) : IPerforceToolLocator
    {
        public PerforceToolAvailability Availability { get; set; } = availability;

        public PerforceToolAvailability Locate() => Availability;

        public string? ResolveP4Executable() => Availability.P4Executable;

        public string? ResolveP4vExecutable(string configuredPath) =>
            File.Exists(configuredPath) ? configuredPath : Availability.P4vExecutable;
    }

    private sealed class RecordingPerforceClientInstaller(Func<Task>? install = null) : IPerforceClientInstaller
    {
        public int InstallCount { get; private set; }

        public async Task InstallLatestAsync(
            CancellationToken cancellationToken = default,
            IProgress<PerforceInstallProgress>? progress = null)
        {
            InstallCount++;
            if (install is not null)
                await install();
        }
    }
}
