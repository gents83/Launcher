using System.Diagnostics;

namespace Launcher.App.Perforce;

internal interface IPerforceInstallerRuntime
{
    Task DownloadFileAsync(
        Uri downloadUri,
        string destinationPath,
        IProgress<PerforceInstallProgress>? progress,
        CancellationToken cancellationToken);

    Task<int> InstallVerifiedAsync(
        string installerPath,
        string expectedSha256,
        string installDirectory,
        string logPath,
        CancellationToken cancellationToken);

    Task<int> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken);

    Task<bool> HasValidPerforceSignatureAsync(string installerPath, CancellationToken cancellationToken);
}
