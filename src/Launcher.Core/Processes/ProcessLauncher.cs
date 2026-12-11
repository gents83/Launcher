using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Launcher.Core.Actions;

namespace Launcher.Core.Processes;

public sealed class ProcessLauncher : IProcessLauncher
{
    private const string ApplicationType = "Application";
    private const string TeaBoxPlaylistType = "TeaBoxPlaylist";
    private const int MaximumCapturedOutputCharacters = 32_768;
    private const int OutputDrainGracePeriodMilliseconds = 250;
    private const string OutputTruncatedMarker = "\n[output truncated]";
    private static readonly Regex SensitiveOutputLinePattern = new(
        @"^.*(?:\b(?:password|passwd|passphrase|ticket|token|secret|authorization)\b|\bP4PASSWD\b).*$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    public async Task<LaunchResult> LaunchAsync(
        LaunchPlan plan,
        bool testMode,
        CancellationToken cancellationToken = default,
        IProgress<ProcessOutputUpdate>? outputProgress = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();

        var waitsForExit = plan.ActionType switch
        {
            ApplicationType => false,
            TeaBoxPlaylistType => true,
            _ => throw new LauncherException($"Unknown action type: {plan.ActionType}")
        };

        if (testMode)
        {
            return CreateResult(plan, testMode: true, processId: null, exitCode: null);
        }

        var redirectsOutput = waitsForExit || outputProgress is not null;
        var startInfo = new ProcessStartInfo(plan.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = waitsForExit,
            RedirectStandardOutput = redirectsOutput,
            RedirectStandardError = redirectsOutput,
            WorkingDirectory = plan.WorkingDirectory
        };
        foreach (var argument in plan.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in plan.EnvironmentVariables)
        {
            startInfo.Environment[name] = value;
        }

        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            process.Dispose();
            throw new LauncherException($"Failed to start action '{plan.ActionName}'.");
        }

        var processId = process.Id;
        if (!waitsForExit)
        {
            if (outputProgress is null)
            {
                process.Dispose();
                return CreateResult(plan, testMode: false, processId, exitCode: null);
            }

            var outputMonitor = MonitorApplicationOutputAsync(process, outputProgress, cancellationToken);
            ObserveTaskFailure(outputMonitor);
            return CreateResult(plan, testMode: false, processId, exitCode: null);
        }

        using (process)
        using (var outputCancellation = new CancellationTokenSource())
        {
            var (standardOutputTask, standardErrorTask) = StartOutputReaders(
                process,
                outputProgress,
                outputCancellation.Token);

            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (TryTerminateProcess(process))
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                outputCancellation.Cancel();
                if (TryTerminateProcess(process))
                    await ObserveOutputTasksAsync(standardOutputTask, standardErrorTask).ConfigureAwait(false);
                else
                {
                    ObserveTaskFailure(standardOutputTask);
                    ObserveTaskFailure(standardErrorTask);
                }

                ReportOutputComplete(outputProgress);
                throw;
            }

            var exitCode = process.ExitCode;
            await DrainOutputAsync(standardOutputTask, standardErrorTask, outputCancellation).ConfigureAwait(false);
            var standardOutput = await standardOutputTask.ConfigureAwait(false);
            var standardError = await standardErrorTask.ConfigureAwait(false);
            ReportOutputComplete(outputProgress);
            return CreateResult(plan, testMode: false, processId, exitCode, standardOutput, standardError);
        }
    }

    private static (Task<string> StandardOutput, Task<string> StandardError) StartOutputReaders(
        Process process,
        IProgress<ProcessOutputUpdate>? outputProgress,
        CancellationToken cancellationToken) =>
        (
            ReadBoundedOutputAsync(
                process.StandardOutput,
                ProcessOutputStream.StandardOutput,
                outputProgress,
                cancellationToken),
            ReadBoundedOutputAsync(
                process.StandardError,
                ProcessOutputStream.StandardError,
                outputProgress,
                cancellationToken));

    private static async Task MonitorApplicationOutputAsync(
        Process process,
        IProgress<ProcessOutputUpdate> outputProgress,
        CancellationToken cancellationToken)
    {
        using (process)
        using (var outputCancellation = new CancellationTokenSource())
        {
            var (standardOutputTask, standardErrorTask) = StartOutputReaders(
                process,
                outputProgress,
                outputCancellation.Token);

            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                await DrainOutputAsync(standardOutputTask, standardErrorTask, outputCancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                outputCancellation.Cancel();
                await ObserveOutputTasksAsync(standardOutputTask, standardErrorTask).ConfigureAwait(false);
            }
            finally
            {
                ReportOutputComplete(outputProgress);
            }
        }
    }

    private static LaunchResult CreateResult(
        LaunchPlan plan,
        bool testMode,
        int? processId,
        int? exitCode,
        string standardOutput = "",
        string standardError = "") =>
        new(
            plan.Executable,
            Array.AsReadOnly(plan.Arguments.ToArray()),
            plan.WorkingDirectory,
            testMode,
            processId,
            exitCode,
            standardOutput,
            standardError);

    private static async Task<string> ReadBoundedOutputAsync(
        StreamReader reader,
        ProcessOutputStream stream,
        IProgress<ProcessOutputUpdate>? outputProgress,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder(Math.Min(4_096, MaximumCapturedOutputCharacters));
        var currentLine = new StringBuilder(Math.Min(4_096, MaximumCapturedOutputCharacters));
        var buffer = new char[4_096];
        var isTruncated = false;
        var pendingCarriageReturn = false;

        void MarkTruncated()
        {
            if (isTruncated)
                return;

            isTruncated = true;
            var contentLimit = MaximumCapturedOutputCharacters - OutputTruncatedMarker.Length;
            if (output.Length > contentLimit)
                output.Length = contentLimit;
            output.Append(OutputTruncatedMarker);
            outputProgress?.Report(new ProcessOutputUpdate(stream, OutputTruncatedMarker));
        }

        void AppendOutput(string text)
        {
            if (isTruncated || text.Length == 0)
                return;

            var remainingCharacters = MaximumCapturedOutputCharacters - output.Length;
            if (text.Length <= remainingCharacters)
            {
                output.Append(text);
                outputProgress?.Report(new ProcessOutputUpdate(stream, text));
                return;
            }

            var contentLimit = MaximumCapturedOutputCharacters - OutputTruncatedMarker.Length;
            var appendableCharacters = Math.Max(0, contentLimit - output.Length);
            if (appendableCharacters > 0)
            {
                var prefix = text[..Math.Min(appendableCharacters, text.Length)];
                output.Append(prefix);
                outputProgress?.Report(new ProcessOutputUpdate(stream, prefix));
            }

            MarkTruncated();
        }

        void AppendCurrentLine(string lineEnding)
        {
            var line = currentLine.ToString() + lineEnding;
            currentLine.Clear();
            AppendOutput(SensitiveOutputLinePattern.Replace(line, "[REDACTED]"));
        }

        try
        {
            int charactersRead;
            while ((charactersRead = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                for (var index = 0; index < charactersRead && !isTruncated; index++)
                {
                    var character = buffer[index];
                    if (pendingCarriageReturn)
                    {
                        pendingCarriageReturn = false;
                        if (character == '\n')
                        {
                            AppendCurrentLine("\r\n");
                            continue;
                        }

                        AppendCurrentLine("\r");
                        if (isTruncated)
                            continue;
                    }

                    if (character == '\r')
                    {
                        pendingCarriageReturn = true;
                    }
                    else if (character == '\n')
                    {
                        AppendCurrentLine("\n");
                    }
                    else if (currentLine.Length >= MaximumCapturedOutputCharacters)
                    {
                        currentLine.Clear();
                        MarkTruncated();
                    }
                    else
                    {
                        currentLine.Append(character);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            currentLine.Clear();
            pendingCarriageReturn = false;
            MarkTruncated();
        }

        if (!isTruncated)
        {
            if (pendingCarriageReturn)
                AppendCurrentLine("\r");
            else if (currentLine.Length > 0)
                AppendCurrentLine(string.Empty);
        }

        return output.ToString();
    }

    private static void ReportOutputComplete(IProgress<ProcessOutputUpdate>? outputProgress) =>
        outputProgress?.Report(new ProcessOutputUpdate(null, string.Empty, IsComplete: true));

    private static async Task DrainOutputAsync(
        Task<string> standardOutputTask,
        Task<string> standardErrorTask,
        CancellationTokenSource outputCancellation)
    {
        var outputTasks = Task.WhenAll(standardOutputTask, standardErrorTask);
        var drainTimeout = Task.Delay(OutputDrainGracePeriodMilliseconds);
        if (await Task.WhenAny(outputTasks, drainTimeout).ConfigureAwait(false) != outputTasks)
            outputCancellation.Cancel();

        await outputTasks.ConfigureAwait(false);
    }

    private static bool TryTerminateProcess(Process process)
    {
        try
        {
            if (process.HasExited)
                return true;

            process.Kill(entireProcessTree: true);
            return true;
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return process.HasExited;
        }
    }

    private static async Task ObserveOutputTasksAsync(params Task<string>[] outputTasks)
    {
        try
        {
            await Task.WhenAll(outputTasks).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
        }
    }

    private static void ObserveTaskFailure(Task task)
    {
        _ = task.ContinueWith(
            static completedTask => _ = completedTask.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
