namespace Launcher.App.Perforce;

internal interface IPerforceInstallerPackageSource
{
    Task<PerforceInstallerPackage> GetLatestAsync(CancellationToken cancellationToken = default);
}
