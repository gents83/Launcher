using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Launcher.App.Perforce;

/// <summary>
/// Executes non-password Perforce commands with separate arguments and bounded output capture.
/// </summary>
public sealed class PerforceCommandRunner : IPerforceCommandRunner
{
    private const int MaximumCapturedOutputCharacters = 1024 * 1024;
    private static readonly TimeSpan ProcessCleanupTimeout = TimeSpan.FromSeconds(3);

    private readonly IPerforceToolLocator _toolLocator;
    private readonly Encoding _textEncoding;
    private string? _resolvedExecutable;

    public PerforceCommandRunner()
        : this(new PerforceToolLocator())
    {
    }

    public PerforceCommandRunner(IPerforceToolLocator toolLocator)
    {
        _toolLocator = toolLocator ?? throw new ArgumentNullException(nameof(toolLocator));
        _textEncoding = PerforceLoginService.ResolveStandardInputEncoding(
            Environment.GetEnvironmentVariable("P4CHARSET"),
            (int)GetAnsiCodePage());
    }

    private string ResolveExecutable()
    {
        var executable = Volatile.Read(ref _resolvedExecutable);
        if (executable is not null)
            return executable;

        executable = _toolLocator.ResolveP4Executable();
        if (string.IsNullOrWhiteSpace(executable))
            return "p4";

        return Interlocked.CompareExchange(ref _resolvedExecutable, executable, null) ?? executable;
    }

    public async Task<PerforceCommandResult> RunAsync(
        string server,
        string user,
        string? workspace,
        IReadOnlyList<string> commandArguments,
        string? standardInput,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        ArgumentNullException.ThrowIfNull(commandArguments);
        if (commandArguments.Count == 0 || commandArguments.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("A Perforce command is required.", nameof(commandArguments));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = CreateStartInfo(server, user, workspace, commandArguments);
        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Perforce command could not be started.");
            }
        }
        catch (Exception exception) when (
            exception is Win32Exception or InvalidOperationException or UnauthorizedAccessException or IOException)
        {
            throw new InvalidOperationException("Perforce command could not be started.");
        }

        var standardOutputTask = ReadBoundedOutputAsync(process.StandardOutput);
        var standardErrorTask = ReadBoundedOutputAsync(process.StandardError);
        try
        {
            if (standardInput is not null)
            {
                await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            process.StandardInput.Close();
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(standardOutputTask, standardErrorTask).ConfigureAwait(false);
            return new PerforceCommandResult(
                process.ExitCode,
                await standardOutputTask.ConfigureAwait(false),
                await standardErrorTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            await WaitForProcessExitAsync(process).ConfigureAwait(false);
            await ObserveOutputTasksAsync(standardOutputTask, standardErrorTask).ConfigureAwait(false);
            throw new OperationCanceledException(cancellationToken);
        }
        catch (IOException)
        {
            TryKillProcessTree(process);
            await WaitForProcessExitAsync(process).ConfigureAwait(false);
            await ObserveOutputTasksAsync(standardOutputTask, standardErrorTask).ConfigureAwait(false);
            throw new InvalidOperationException("Perforce command failed while communicating with p4.");
        }
    }

    internal ProcessStartInfo CreateStartInfo(
        string server,
        string user,
        string? workspace,
        IReadOnlyList<string> commandArguments) =>
        CreateStartInfo(ResolveExecutable(), server, user, workspace, commandArguments, _textEncoding);

    internal static ProcessStartInfo CreateStartInfo(
        string executable,
        string server,
        string user,
        string? workspace,
        IReadOnlyList<string> commandArguments,
        Encoding textEncoding)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = textEncoding,
            StandardOutputEncoding = textEncoding,
            StandardErrorEncoding = textEncoding
        };
        startInfo.ArgumentList.Add("-p");
        startInfo.ArgumentList.Add(server);
        startInfo.ArgumentList.Add("-u");
        startInfo.ArgumentList.Add(user);
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(workspace);
        }

        foreach (var argument in commandArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private static async Task<string> ReadBoundedOutputAsync(StreamReader reader)
    {
        var output = new StringBuilder();
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (output.Length < MaximumCapturedOutputCharacters)
            {
                var remaining = MaximumCapturedOutputCharacters - output.Length;
                output.AppendLine(line.Length <= remaining ? line : line[..remaining]);
            }
        }

        return output.ToString();
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Win32Exception)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static async Task WaitForProcessExitAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(ProcessCleanupTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private static async Task ObserveOutputTasksAsync(Task<string> standardOutputTask, Task<string> standardErrorTask)
    {
        try
        {
            await Task.WhenAll(standardOutputTask, standardErrorTask)
                .WaitAsync(ProcessCleanupTimeout)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or TimeoutException)
        {
            _ = standardOutputTask.Exception;
            _ = standardErrorTask.Exception;
        }
    }

    private static uint GetAnsiCodePage() => OperatingSystem.IsWindows() ? GetACP() : 65001;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetACP();
}
