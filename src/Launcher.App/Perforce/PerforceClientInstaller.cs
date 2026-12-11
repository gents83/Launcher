using System.IO;
using System.Security.Cryptography;

namespace Launcher.App.Perforce;

internal sealed class PerforceClientInstaller : IPerforceClientInstaller
{
    private const string InstallerFileName = "p4vinst64.exe";
    private readonly IPerforceInstallerPackageSource _packageSource;
    private readonly IPerforceInstallerRuntime _runtime;
    private readonly string _stagingRoot;
    private readonly string _installDirectory;

    public PerforceClientInstaller()
        : this(
            new PerforceInstallerPackageSource(),
            new WindowsPerforceInstallerRuntime(),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ProjectLauncher",
                "PerforceInstaller"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Perforce"))
    {
    }

    internal PerforceClientInstaller(
        IPerforceInstallerPackageSource packageSource,
        IPerforceInstallerRuntime runtime,
        string stagingRoot,
        string installDirectory)
    {
        _packageSource = packageSource ?? throw new ArgumentNullException(nameof(packageSource));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(installDirectory);
        _stagingRoot = Path.GetFullPath(stagingRoot);
        _installDirectory = Path.GetFullPath(installDirectory);
    }

    public async Task InstallLatestAsync(
        CancellationToken cancellationToken = default,
        IProgress<PerforceInstallProgress>? progress = null)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem)
            throw new PlatformNotSupportedException("Automatic Perforce installation requires 64-bit Windows.");

        progress?.Report(new PerforceInstallProgress(PerforceInstallPhase.CheckingLatest));
        var package = await _packageSource.GetLatestAsync(cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(_stagingRoot);
        var downloadDirectory = Path.Combine(_stagingRoot, $"perforce-{Guid.NewGuid():N}");
        var logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ProjectLauncher",
            "PerforceInstallerLogs",
            $"perforce-install-{Guid.NewGuid():N}.log");
        Directory.CreateDirectory(downloadDirectory);
        try
        {
            var installerPath = Path.Combine(downloadDirectory, InstallerFileName);
            await _runtime.DownloadFileAsync(package.DownloadUri, installerPath, progress, cancellationToken)
                .ConfigureAwait(false);

            progress?.Report(new PerforceInstallProgress(PerforceInstallPhase.Verifying));
            await using var installer = new FileStream(
                installerPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(installer, cancellationToken).ConfigureAwait(false));
            if (!string.Equals(actualHash, package.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The Perforce installer SHA-256 does not match the published package manifest.");

            if (!await _runtime.HasValidPerforceSignatureAsync(installerPath, cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("The downloaded Perforce installer does not have a valid Perforce signature.");

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new PerforceInstallProgress(PerforceInstallPhase.Installing));
            var exitCode = await _runtime.InstallVerifiedAsync(
                installerPath,
                package.Sha256,
                _installDirectory,
                logPath,
                CancellationToken.None).ConfigureAwait(false);
            if (exitCode == 21)
                throw new InvalidDataException($"The staged Perforce installer SHA-256 did not match the published manifest. Log: {logPath}");
            if (exitCode == 22)
                throw new InvalidDataException($"The staged Perforce installer signature was not valid for Perforce. Log: {logPath}");
            if (exitCode == 24)
                throw new InvalidOperationException($"The installer exited successfully but did not create p4.exe and P4V under '{_installDirectory}'. Log: {logPath}");
            if (exitCode != 0)
                throw new InvalidOperationException($"The Perforce installer did not complete successfully (exit code {exitCode}). Log: {logPath}");
        }
        finally
        {
            try
            {
                Directory.Delete(downloadDirectory, recursive: true);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

}
