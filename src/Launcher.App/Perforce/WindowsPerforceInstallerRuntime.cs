using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Launcher.App.Perforce;

internal sealed class WindowsPerforceInstallerRuntime : IPerforceInstallerRuntime
{
    private const long MaximumInstallerBytes = 536_870_912;
    private static readonly HttpClient InstallerHttpClient = CreateInstallerHttpClient();
    private const string PerforceSignatureCheckScript = """
        $ErrorActionPreference = 'Stop'
        $signature = Get-AuthenticodeSignature -LiteralPath $env:LAUNCHER_PERFORCE_INSTALLER
        if ($signature.Status -ne 'Valid' -or $null -eq $signature.SignerCertificate) { exit 1 }
        $publisher = $signature.SignerCertificate.GetNameInfo([System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false)
        if ($publisher -ne 'Perforce Software, Inc.') { exit 1 }
        exit 0
        """;
    private const string SecureInstallScriptTemplate = """
        $ErrorActionPreference = 'Stop'
        $config = ConvertFrom-Json ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__CONFIG__')))
        $root = Join-Path (Join-Path $env:ProgramFiles 'ProjectLauncher') 'PerforceInstaller'
        $stagingDirectory = Join-Path $root ([guid]::NewGuid().ToString('N'))
        $stagedInstaller = Join-Path $stagingDirectory 'p4vinst64.exe'
        $logDirectory = Split-Path -Parent $config.LogPath
        $exitCode = 23
        try {
            New-Item -ItemType Directory -Path $root -Force -ErrorAction Stop | Out-Null
            New-Item -ItemType Directory -Path $stagingDirectory -ErrorAction Stop | Out-Null
            New-Item -ItemType Directory -Path $logDirectory -Force -ErrorAction Stop | Out-Null
            Add-Content -LiteralPath $config.LogPath -Value 'Starting the Perforce P4V installer.'
            Copy-Item -LiteralPath $config.SourcePath -Destination $stagedInstaller -ErrorAction Stop
            $actualHash = (Get-FileHash -LiteralPath $stagedInstaller -Algorithm SHA256 -ErrorAction Stop).Hash
            if ($actualHash -ne $config.Sha256) {
                $exitCode = 21
            } else {
                $signature = Get-AuthenticodeSignature -LiteralPath $stagedInstaller
                $publisher = if ($null -eq $signature.SignerCertificate) { '' } else {
                    $signature.SignerCertificate.GetNameInfo([System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false)
                }
                if ($signature.Status -ne 'Valid' -or $publisher -ne 'Perforce Software, Inc.') {
                    $exitCode = 22
                } else {
                    $installerArguments = '/passive /norestart /log "' + $config.LogPath + '" INSTDIR="' + $config.InstallDirectory + '"'
                    $processInfo = New-Object System.Diagnostics.ProcessStartInfo
                    $processInfo.FileName = $stagedInstaller
                    $processInfo.Arguments = $installerArguments
                    $processInfo.UseShellExecute = $false
                    $processInfo.CreateNoWindow = $false
                    $process = [System.Diagnostics.Process]::Start($processInfo)
                    $process.WaitForExit()
                    $exitCode = $process.ExitCode
                    if ($exitCode -eq 0) {
                        $p4Path = Join-Path $config.InstallDirectory 'p4.exe'
                        $p4vPath = Join-Path $config.InstallDirectory 'p4v.exe'
                        for ($attempt = 0; $attempt -lt 20; $attempt++) {
                            if ((Test-Path -LiteralPath $p4Path) -and (Test-Path -LiteralPath $p4vPath)) { break }
                            Start-Sleep -Milliseconds 500
                        }
                        if (-not (Test-Path -LiteralPath $p4Path) -or -not (Test-Path -LiteralPath $p4vPath)) {
                            $exitCode = 24
                            Add-Content -LiteralPath $config.LogPath -Value 'Installer exited successfully but p4.exe or p4v.exe was not created in the install directory.'
                        }
                    }
                }
            }
        } catch {
            $exitCode = 23
            try { Add-Content -LiteralPath $config.LogPath -Value $_.Exception.Message } catch {}
        } finally {
            Add-Content -LiteralPath $config.LogPath -Value ('Perforce installer exit code: ' + $exitCode) -ErrorAction SilentlyContinue
            if (Test-Path -LiteralPath $stagingDirectory) {
                Remove-Item -LiteralPath $stagingDirectory -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
        exit $exitCode
        """;

    public async Task DownloadFileAsync(
        Uri downloadUri,
        string destinationPath,
        IProgress<PerforceInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(downloadUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (downloadUri.Scheme != Uri.UriSchemeHttps
            || !string.Equals(downloadUri.Host, "filehost.perforce.com", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The Perforce installer download URL is not trusted.");
        }

        using var response = await InstallerHttpClient.GetAsync(
            downloadUri,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (!string.Equals(
            response.RequestMessage?.RequestUri?.Host,
            "filehost.perforce.com",
            StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The Perforce installer download redirected to an untrusted host.");
        }

        if (response.Content.Headers.ContentLength is > MaximumInstallerBytes)
            throw new InvalidDataException("The Perforce installer exceeds the allowed download size.");

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var destination = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var downloadedBytes = await CopyToWithLimitAsync(
            source,
            destination,
            MaximumInstallerBytes,
            cancellationToken,
            progress,
            response.Content.Headers.ContentLength).ConfigureAwait(false);
        if (downloadedBytes == 0)
            throw new InvalidDataException("The Perforce installer download is empty.");
    }

    internal static async Task<long> CopyToWithLimitAsync(
        Stream source,
        Stream destination,
        long maximumBytes,
        CancellationToken cancellationToken,
        IProgress<PerforceInstallProgress>? progress = null,
        long? totalBytes = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumBytes, 0);

        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        long copiedBytes = 0;
        var lastReportedPercent = -1;
        var lastReportedTimestamp = Stopwatch.GetTimestamp();
        ReportDownloadProgress(progress, copiedBytes, totalBytes, ref lastReportedPercent, ref lastReportedTimestamp, force: true);
        try
        {
            while (true)
            {
                var bytesRead = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (bytesRead == 0)
                {
                    ReportDownloadProgress(progress, copiedBytes, totalBytes, ref lastReportedPercent, ref lastReportedTimestamp, force: true);
                    return copiedBytes;
                }

                var bytesRemaining = maximumBytes - copiedBytes;
                var bytesToWrite = (int)Math.Min(bytesRead, bytesRemaining);
                if (bytesToWrite > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, bytesToWrite), cancellationToken)
                        .ConfigureAwait(false);
                    copiedBytes += bytesToWrite;
                    ReportDownloadProgress(progress, copiedBytes, totalBytes, ref lastReportedPercent, ref lastReportedTimestamp);
                }

                if (bytesToWrite < bytesRead)
                    throw new InvalidDataException("The Perforce installer exceeds the allowed download size.");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ReportDownloadProgress(
        IProgress<PerforceInstallProgress>? progress,
        long copiedBytes,
        long? totalBytes,
        ref int lastReportedPercent,
        ref long lastReportedTimestamp,
        bool force = false)
    {
        if (progress is null)
            return;

        if (totalBytes is > 0)
        {
            var percent = (int)Math.Min(100L, copiedBytes * 100L / totalBytes.Value);
            if (percent == lastReportedPercent)
                return;

            lastReportedPercent = percent;
        }
        else if (!force && Stopwatch.GetElapsedTime(lastReportedTimestamp) < TimeSpan.FromMilliseconds(250))
        {
            return;
        }

        lastReportedTimestamp = Stopwatch.GetTimestamp();
        progress.Report(new PerforceInstallProgress(
            PerforceInstallPhase.Downloading,
            copiedBytes,
            totalBytes));
    }

    public async Task<int> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("The Perforce installer process could not be started.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Perforce installation was canceled at the Windows administrator prompt.");
        }
        catch (Exception exception) when (
            exception is Win32Exception or InvalidOperationException or UnauthorizedAccessException or IOException)
        {
            throw new InvalidOperationException("The Perforce installer process could not be started.");
        }

        Task<string>? standardOutputTask = null;
        Task<string>? standardErrorTask = null;
        if (startInfo.RedirectStandardOutput)
            standardOutputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        if (startInfo.RedirectStandardError)
            standardErrorTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (standardOutputTask is not null)
                await standardOutputTask.ConfigureAwait(false);
            if (standardErrorTask is not null)
                await standardErrorTask.ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
            {
            }

            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<int> InstallVerifiedAsync(
        string installerPath,
        string expectedSha256,
        string installDirectory,
        string logPath,
        CancellationToken cancellationToken) =>
        RunAsync(
            CreateElevatedInstallStartInfo(installerPath, expectedSha256, installDirectory, logPath),
            cancellationToken);

    internal static ProcessStartInfo CreateElevatedInstallStartInfo(
        string installerPath,
        string expectedSha256,
        string installDirectory,
        string logPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installerPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSha256);
        ArgumentException.ThrowIfNullOrWhiteSpace(installDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        var payload = JsonSerializer.Serialize(new
        {
            SourcePath = Path.GetFullPath(installerPath),
            Sha256 = expectedSha256,
            InstallDirectory = Path.GetFullPath(installDirectory),
            LogPath = Path.GetFullPath(logPath)
        });
        var payloadBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        var script = SecureInstallScriptTemplate.Replace("__CONFIG__", payloadBase64, StringComparison.Ordinal);
        var encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var powershellPath = Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var startInfo = new ProcessStartInfo(powershellPath)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-EncodedCommand");
        startInfo.ArgumentList.Add(encodedCommand);
        return startInfo;
    }

    private static HttpClient CreateInstallerHttpClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ProjectLauncher");
        return client;
    }

    internal static ProcessStartInfo CreateSignatureCheckStartInfo(string installerPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installerPath);
        var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var powershellPath = Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var startInfo = new ProcessStartInfo(powershellPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(PerforceSignatureCheckScript);
        startInfo.Environment["LAUNCHER_PERFORCE_INSTALLER"] = Path.GetFullPath(installerPath);
        return startInfo;
    }

    public async Task<bool> HasValidPerforceSignatureAsync(
        string installerPath,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var startInfo = CreateSignatureCheckStartInfo(installerPath);
        try
        {
            return await RunAsync(startInfo, cancellationToken).ConfigureAwait(false) == 0;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }
}
