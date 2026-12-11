using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Launcher.App.Perforce;

namespace Launcher.App.Tests.Perforce;

public sealed class PerforceClientInstallerTests
{
    [Fact]
    public async Task InstallLatestAsync_verifies_hash_and_signature_before_silent_elevated_install()
    {
        var tempRoot = Directory.CreateTempSubdirectory("perforce-installer-");
        try
        {
            var installerBytes = Encoding.UTF8.GetBytes("signed Perforce installer fixture");
            var packageSource = new RecordingPerforceInstallerPackageSource(
                new PerforceInstallerPackage(
                    new Uri("https://filehost.perforce.com/perforce/r26.3/bin.ntx64/p4vinst64.exe"),
                    Convert.ToHexString(SHA256.HashData(installerBytes))));
            var runtime = new RecordingPerforceInstallerRuntime(installerBytes, signatureIsValid: true);
            var progress = new RecordingInstallProgress();
            var installDirectory = Path.Combine(tempRoot.FullName, "Perforce");
            var installer = new PerforceClientInstaller(
                packageSource,
                runtime,
                tempRoot.FullName,
                installDirectory);

            await installer.InstallLatestAsync(progress: progress);

            Assert.Equal(1, packageSource.RequestCount);
            Assert.Equal(packageSource.Package.DownloadUri, runtime.DownloadedUri);
            Assert.Equal(
                [
                    PerforceInstallPhase.CheckingLatest,
                    PerforceInstallPhase.Downloading,
                    PerforceInstallPhase.Downloading,
                    PerforceInstallPhase.Verifying,
                    PerforceInstallPhase.Installing
                ],
                progress.Values.Select(item => item.Phase));
            var completedDownload = progress.Values.Last(item => item.Phase == PerforceInstallPhase.Downloading);
            Assert.Equal(installerBytes.Length, completedDownload.BytesTransferred);
            Assert.Equal(installerBytes.Length, completedDownload.TotalBytes);
            Assert.Single(runtime.VerifiedInstallerPaths);
            var install = Assert.Single(runtime.InstallRequests);
            Assert.Equal(runtime.VerifiedInstallerPaths[0], install.InstallerPath);
            Assert.Equal(packageSource.Package.Sha256, install.Sha256);
            Assert.Equal(installDirectory, install.InstallDirectory);
            Assert.EndsWith(".log", install.LogPath, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.GetDirectories(tempRoot.FullName));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task InstallLatestAsync_includes_the_log_path_when_tools_are_not_created()
    {
        var tempRoot = Directory.CreateTempSubdirectory("perforce-installer-");
        try
        {
            var installerBytes = "installer fixture"u8.ToArray();
            var packageSource = new RecordingPerforceInstallerPackageSource(
                new PerforceInstallerPackage(
                    new Uri("https://filehost.perforce.com/perforce/r26.3/bin.ntx64/p4vinst64.exe"),
                    Convert.ToHexString(SHA256.HashData(installerBytes))));
            var runtime = new RecordingPerforceInstallerRuntime(
                installerBytes,
                signatureIsValid: true,
                installExitCode: 24);
            var installer = new PerforceClientInstaller(
                packageSource,
                runtime,
                tempRoot.FullName,
                Path.Combine(tempRoot.FullName, "Perforce"));

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => installer.InstallLatestAsync());

            var request = Assert.Single(runtime.InstallRequests);
            Assert.Contains("p4.exe", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(request.LogPath, exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task InstallLatestAsync_rejects_a_hash_mismatch_before_signature_check_or_install()
    {
        var tempRoot = Directory.CreateTempSubdirectory("perforce-installer-");
        try
        {
            var packageSource = new RecordingPerforceInstallerPackageSource(
                new PerforceInstallerPackage(
                    new Uri("https://filehost.perforce.com/perforce/r26.3/bin.ntx64/p4vinst64.exe"),
                    new string('A', 64)));
            var runtime = new RecordingPerforceInstallerRuntime("tampered installer"u8.ToArray(), signatureIsValid: true);
            var installer = new PerforceClientInstaller(packageSource, runtime, tempRoot.FullName, Path.Combine(tempRoot.FullName, "Perforce"));

            await Assert.ThrowsAsync<InvalidDataException>(() => installer.InstallLatestAsync());

            Assert.Empty(runtime.VerifiedInstallerPaths);
            Assert.Empty(runtime.InstallRequests);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task InstallLatestAsync_rejects_an_invalid_publisher_signature_before_install()
    {
        var tempRoot = Directory.CreateTempSubdirectory("perforce-installer-");
        try
        {
            var installerBytes = "installer fixture"u8.ToArray();
            var packageSource = new RecordingPerforceInstallerPackageSource(
                new PerforceInstallerPackage(
                    new Uri("https://filehost.perforce.com/perforce/r26.3/bin.ntx64/p4vinst64.exe"),
                    Convert.ToHexString(SHA256.HashData(installerBytes))));
            var runtime = new RecordingPerforceInstallerRuntime(installerBytes, signatureIsValid: false);
            var installer = new PerforceClientInstaller(packageSource, runtime, tempRoot.FullName, Path.Combine(tempRoot.FullName, "Perforce"));

            var exception = await Assert.ThrowsAsync<InvalidDataException>(() => installer.InstallLatestAsync());

            Assert.Contains("signature", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Single(runtime.VerifiedInstallerPaths);
            Assert.Empty(runtime.InstallRequests);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    private sealed class RecordingInstallProgress : IProgress<PerforceInstallProgress>
    {
        public List<PerforceInstallProgress> Values { get; } = [];

        public void Report(PerforceInstallProgress value) => Values.Add(value);
    }

    private sealed class RecordingPerforceInstallerPackageSource(PerforceInstallerPackage package)
        : IPerforceInstallerPackageSource
    {
        public int RequestCount { get; private set; }
        public PerforceInstallerPackage Package => package;

        public Task<PerforceInstallerPackage> GetLatestAsync(CancellationToken cancellationToken = default)
        {
            RequestCount++;
            return Task.FromResult(package);
        }
    }

    private sealed class RecordingPerforceInstallerRuntime(
        byte[] installerBytes,
        bool signatureIsValid,
        int installExitCode = 0)
        : IPerforceInstallerRuntime
    {
        public Uri? DownloadedUri { get; private set; }
        public List<string> VerifiedInstallerPaths { get; } = [];
        public List<(string InstallerPath, string Sha256, string InstallDirectory, string LogPath)> InstallRequests { get; } = [];

        public async Task DownloadFileAsync(
            Uri downloadUri,
            string destinationPath,
            IProgress<PerforceInstallProgress>? progress,
            CancellationToken cancellationToken)
        {
            DownloadedUri = downloadUri;
            await File.WriteAllBytesAsync(destinationPath, installerBytes, cancellationToken);
            progress?.Report(new PerforceInstallProgress(PerforceInstallPhase.Downloading, 0, installerBytes.Length));
            progress?.Report(new PerforceInstallProgress(
                PerforceInstallPhase.Downloading,
                installerBytes.Length,
                installerBytes.Length));
        }

        public Task<int> InstallVerifiedAsync(
            string installerPath,
            string expectedSha256,
            string installDirectory,
            string logPath,
            CancellationToken cancellationToken)
        {
            InstallRequests.Add((installerPath, expectedSha256, installDirectory, logPath));
            return Task.FromResult(installExitCode);
        }

        public Task<int> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken) => Task.FromResult(0);

        public Task<bool> HasValidPerforceSignatureAsync(string installerPath, CancellationToken cancellationToken)
        {
            VerifiedInstallerPaths.Add(installerPath);
            return Task.FromResult(signatureIsValid);
        }
    }
}
