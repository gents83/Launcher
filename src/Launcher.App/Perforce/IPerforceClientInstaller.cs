namespace Launcher.App.Perforce;

public interface IPerforceClientInstaller
{
    Task InstallLatestAsync(
        CancellationToken cancellationToken = default,
        IProgress<PerforceInstallProgress>? progress = null);
}
