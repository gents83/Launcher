using System.Diagnostics;
using System.Text;
using Launcher.App.Perforce;

namespace Launcher.App.Tests.Perforce;

public sealed class WindowsPerforceInstallerRuntimeTests
{
    [Fact]
    public async Task CopyToWithLimitAsync_rejects_streams_that_exceed_the_download_limit()
    {
        await using var source = new MemoryStream("12345"u8.ToArray());
        await using var destination = new MemoryStream();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            WindowsPerforceInstallerRuntime.CopyToWithLimitAsync(
                source,
                destination,
                maximumBytes: 4,
                CancellationToken.None));

        Assert.Equal(4, destination.Length);
    }

    [Fact]
    public async Task CopyToWithLimitAsync_reports_download_bytes()
    {
        await using var source = new MemoryStream("12345"u8.ToArray());
        await using var destination = new MemoryStream();
        var progress = new RecordingInstallProgress();

        await WindowsPerforceInstallerRuntime.CopyToWithLimitAsync(
            source,
            destination,
            maximumBytes: 5,
            CancellationToken.None,
            progress,
            totalBytes: 5);

        Assert.Equal(2, progress.Values.Count);
        var completedDownload = progress.Values[^1];
        Assert.Equal(PerforceInstallPhase.Downloading, completedDownload.Phase);
        Assert.Equal(5, completedDownload.BytesTransferred);
        Assert.Equal(5, completedDownload.TotalBytes);
    }

    [Fact]
    public void SignatureCheck_uses_certificate_simple_name_instead_of_formatted_subject()
    {
        var startInfo = WindowsPerforceInstallerRuntime.CreateSignatureCheckStartInfo(
            "C:\\Perforce\\p4vinst64.exe");
        var commandIndex = startInfo.ArgumentList.IndexOf("-Command");
        Assert.True(commandIndex >= 0);
        var script = startInfo.ArgumentList[commandIndex + 1];

        Assert.Contains("GetNameInfo", script, StringComparison.Ordinal);
        Assert.Contains("Perforce Software, Inc.", script, StringComparison.Ordinal);
        Assert.DoesNotContain(".Subject", script, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateElevatedInstallStartInfo_rechecks_and_runs_from_protected_staging()
    {
        const string sourcePath = "C:\\Users\\test\\AppData\\Local\\installer\\p4vinst64.exe";
        const string sha256 = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        const string installDirectory = "C:\\Program Files\\Perforce";
        const string logPath = "C:\\ProgramData\\ProjectLauncher\\PerforceInstallerLogs\\test.log";

        var startInfo = WindowsPerforceInstallerRuntime.CreateElevatedInstallStartInfo(
            sourcePath,
            sha256,
            installDirectory,
            logPath);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(startInfo.ArgumentList[^1]));

        Assert.True(startInfo.UseShellExecute);
        Assert.Equal("runas", startInfo.Verb);
        Assert.Equal(ProcessWindowStyle.Hidden, startInfo.WindowStyle);
        Assert.Contains("""$root = Join-Path (Join-Path $env:ProgramFiles 'ProjectLauncher') 'PerforceInstaller'""", script);
        Assert.Contains("Copy-Item -LiteralPath", script);
        Assert.Contains("Get-FileHash", script);
        Assert.Contains("Get-AuthenticodeSignature", script);
        Assert.Contains("GetNameInfo", script);
        Assert.Contains("Perforce Software, Inc.", script);
        Assert.Contains("/passive", script);
        Assert.Contains("/norestart", script);
        Assert.Contains("/log", script);
        Assert.Contains("WaitForExit", script);
        Assert.Contains("p4v.exe", script);
        Assert.Contains("p4.exe", script);
        Assert.DoesNotContain("Start-Process -FilePath", script);
        Assert.DoesNotContain(sourcePath, script);
        Assert.DoesNotContain(installDirectory, script);
        Assert.DoesNotContain(logPath, script);
    }

    private sealed class RecordingInstallProgress : IProgress<PerforceInstallProgress>
    {
        public List<PerforceInstallProgress> Values { get; } = [];

        public void Report(PerforceInstallProgress value) => Values.Add(value);
    }
}
