using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Launcher.Core.Actions;
using Launcher.Core.Processes;

namespace Launcher.Core.Tests.Processes;

public sealed class ProcessLauncherTests
{
    private const string ApplicationType = "Application";
    private const string TeaBoxPlaylistType = "TeaBoxPlaylist";
    private const int FixtureProcessLifetimeMilliseconds = 15_000;

    [Fact]
    public async Task TestModeReturnsLaunchDescriptionWithoutStartingProcess()
    {
        var temporaryDirectory = Directory.CreateTempSubdirectory("launcher-process-test-");
        try
        {
            var executable = Path.Combine(temporaryDirectory.FullName, "missing-executable.exe");
            var arguments = new[] { "argument with spaces", "quoted \"value\" and trailing slash\\" };
            var plan = CreatePlan(ApplicationType, executable, arguments, temporaryDirectory.FullName);

            var result = await new ProcessLauncher().LaunchAsync(plan, testMode: true);

            Assert.True(result.TestMode);
            Assert.Equal(plan.Executable, result.Executable);
            Assert.Equal(plan.Arguments, result.Arguments);
            Assert.Equal(plan.WorkingDirectory, result.WorkingDirectory);
            Assert.Null(result.ProcessId);
            Assert.Null(result.ExitCode);
        }
        finally
        {
            Directory.Delete(temporaryDirectory.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task ApplicationLaunchPreservesArgumentsAndReturnsAfterProcessStart()
    {
        var temporaryDirectory = Directory.CreateTempSubdirectory("launcher-process-test-");
        var workingDirectory = Path.Combine(temporaryDirectory.FullName, "working directory");
        Directory.CreateDirectory(workingDirectory);
        var capturePath = Path.Combine(temporaryDirectory.FullName, "capture.json");
        var specialArgument = "argument with spaces, \"quotes\", and trailing backslash\\";
        var arguments = new[]
        {
            "capture",
            capturePath,
            FixtureProcessLifetimeMilliseconds.ToString(),
            specialArgument
        };
        var plan = CreatePlan(ApplicationType, GetFixtureExecutablePath(), arguments, workingDirectory);
        var processId = 0;

        try
        {
            var result = await new ProcessLauncher().LaunchAsync(plan, testMode: false);

            Assert.False(result.TestMode);
            Assert.Equal(plan.Arguments, result.Arguments);
            Assert.Equal(plan.WorkingDirectory, result.WorkingDirectory);
            Assert.Null(result.ExitCode);
            processId = Assert.IsType<int>(result.ProcessId);

            using var process = Process.GetProcessById(processId);
            var capture = await ReadCaptureAsync(capturePath, TimeSpan.FromSeconds(10));

            Assert.Equal(arguments, capture.Arguments);
            Assert.Equal(workingDirectory, capture.WorkingDirectory);
            Assert.False(process.HasExited);
        }
        finally
        {
            await TerminateProcessAsync(processId);
            Directory.Delete(temporaryDirectory.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task ApplicationLaunchAppliesEnvironmentOverridesToChildWithoutChangingParent()
    {
        var temporaryDirectory = Directory.CreateTempSubdirectory("launcher-process-test-");
        var capturePath = Path.Combine(temporaryDirectory.FullName, "environment.json");
        const string expectedClient = "p4client-child-only";
        var parentClientBefore = Environment.GetEnvironmentVariable("P4CLIENT");
        var plan = CreatePlan(
            ApplicationType,
            GetFixtureExecutablePath(),
            ["capture-environment", capturePath, "P4CLIENT"],
            temporaryDirectory.FullName) with
        {
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["P4CLIENT"] = expectedClient
            }
        };

        try
        {
            await new ProcessLauncher().LaunchAsync(plan, testMode: false);
            var capture = await ReadCaptureAsync(capturePath, TimeSpan.FromSeconds(5));

            Assert.Equal(expectedClient, capture.EnvironmentValue);
            Assert.Equal(parentClientBefore, Environment.GetEnvironmentVariable("P4CLIENT"));
        }
        finally
        {
            temporaryDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TeaBoxWaitsForItsProcessAndReturnsItsExitCodeWithoutWaitingForChild()
    {
        var temporaryDirectory = Directory.CreateTempSubdirectory("launcher-process-test-");
        var childProcessIdPath = Path.Combine(temporaryDirectory.FullName, "child-process-id.txt");
        var arguments = new[]
        {
            "spawn-child",
            childProcessIdPath,
            FixtureProcessLifetimeMilliseconds.ToString(),
            "23"
        };
        var plan = CreatePlan(TeaBoxPlaylistType, GetFixtureExecutablePath(), arguments, temporaryDirectory.FullName);
        var childProcessId = 0;

        try
        {
            var result = await new ProcessLauncher().LaunchAsync(plan, testMode: false);

            Assert.False(result.TestMode);
            Assert.Equal(23, result.ExitCode);
            Assert.NotNull(result.ProcessId);
            childProcessId = await ReadProcessIdAsync(childProcessIdPath, TimeSpan.FromSeconds(10));

            using var childProcess = Process.GetProcessById(childProcessId);
            Assert.False(childProcess.HasExited);
        }
        finally
        {
            await TerminateProcessAsync(childProcessId);
            Directory.Delete(temporaryDirectory.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task TeaBoxPlaylistCapturesOutputAndRedactsCredentialLabeledLines()
    {
        var plan = CreatePlan(
            TeaBoxPlaylistType,
            GetFixtureExecutablePath(),
            ["write-output", "TeaBox playlist completed.", "password=fixture-secret", "0"],
            Path.GetTempPath());

        var result = await new ProcessLauncher().LaunchAsync(plan, testMode: false);
        var payload = JsonSerializer.SerializeToElement(result, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal("TeaBox playlist completed." + Environment.NewLine,
            payload.GetProperty("standardOutput").GetString());
        var standardError = payload.GetProperty("standardError").GetString();
        Assert.Contains("[REDACTED]", standardError, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-secret", standardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RedactsP4PasswdOutputBeforePublishing()
    {
        var plan = CreatePlan(
            TeaBoxPlaylistType,
            GetFixtureExecutablePath(),
            ["write-output", "P4PASSWD=fixture-value-123", "safe error", "0"],
            Path.GetTempPath());
        var progress = new RecordingOutputProgress();

        var result = await new ProcessLauncher().LaunchAsync(plan, testMode: false, outputProgress: progress);
        var streamedOutput = string.Concat(progress.Updates
            .Where(update => update.Stream == ProcessOutputStream.StandardOutput)
            .Select(update => update.Text));

        Assert.StartsWith("[REDACTED]", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-value-123", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-value-123", streamedOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TeaBoxPlaylistTruncatesOversizedOutputWhileDrainingTheProcess()
    {
        var plan = CreatePlan(
            TeaBoxPlaylistType,
            GetFixtureExecutablePath(),
            ["write-large-output", "50000", "0"],
            Path.GetTempPath());

        var result = await new ProcessLauncher().LaunchAsync(plan, testMode: false);
        var payload = JsonSerializer.SerializeToElement(result, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var standardOutput = payload.GetProperty("standardOutput").GetString();

        Assert.True(standardOutput!.Length <= 32_768);
        Assert.Contains("[output truncated]", standardOutput, StringComparison.Ordinal);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task TeaBoxStreamsSanitizedOutputBeforeExit()
    {
        var temporaryDirectory = Directory.CreateTempSubdirectory("launcher-process-test-");
        var plan = CreatePlan(
            TeaBoxPlaylistType,
            GetFixtureExecutablePath(),
            ["write-output-in-parts", "800", "0"],
            temporaryDirectory.FullName);
        var progress = new RecordingOutputProgress();

        try
        {
            var launchTask = new ProcessLauncher().LaunchAsync(plan, testMode: false, outputProgress: progress);
            await progress.FirstUpdate.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(launchTask.IsCompleted, "Expected output before the TeaBox process exits.");

            var result = await launchTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("first stdout line" + Environment.NewLine + "second stdout line" + Environment.NewLine, result.StandardOutput);
            Assert.Equal("first stderr line" + Environment.NewLine + "second stderr line" + Environment.NewLine, result.StandardError);
            Assert.Equal(result.StandardOutput, string.Concat(progress.Updates
                .Where(update => update.Stream == ProcessOutputStream.StandardOutput)
                .Select(update => update.Text)));
            Assert.Equal(result.StandardError, string.Concat(progress.Updates
                .Where(update => update.Stream == ProcessOutputStream.StandardError)
                .Select(update => update.Text)));
            Assert.Contains(progress.Updates, update => update.IsComplete);
        }
        finally
        {
            temporaryDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ApplicationLaunchReturnsBeforeProcessExitAndStreamsUntilExit()
    {
        var temporaryDirectory = Directory.CreateTempSubdirectory("launcher-process-test-");
        var plan = CreatePlan(
            ApplicationType,
            GetFixtureExecutablePath(),
            ["write-output-in-parts", "1000", "0"],
            temporaryDirectory.FullName);
        var progress = new RecordingOutputProgress();
        var processId = 0;

        try
        {
            var result = await new ProcessLauncher().LaunchAsync(plan, testMode: false, outputProgress: progress);

            processId = Assert.IsType<int>(result.ProcessId);
            Assert.Null(result.ExitCode);
            using (var process = Process.GetProcessById(processId))
                Assert.False(process.HasExited, "Application launch must return while the process remains alive.");

            await progress.WaitForCompletionAsync(TimeSpan.FromSeconds(5));

            var standardOutput = string.Concat(progress.Updates
                .Where(update => update.Stream == ProcessOutputStream.StandardOutput)
                .Select(update => update.Text));
            var standardError = string.Concat(progress.Updates
                .Where(update => update.Stream == ProcessOutputStream.StandardError)
                .Select(update => update.Text));
            Assert.Equal("first stdout line" + Environment.NewLine + "second stdout line" + Environment.NewLine, standardOutput);
            Assert.Equal("first stderr line" + Environment.NewLine + "second stderr line" + Environment.NewLine, standardError);
        }
        finally
        {
            await TerminateProcessAsync(processId);
            temporaryDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SensitiveOutputLineIsRedactedAcrossSplitWrites()
    {
        var temporaryDirectory = Directory.CreateTempSubdirectory("launcher-process-test-");
        var plan = CreatePlan(
            TeaBoxPlaylistType,
            GetFixtureExecutablePath(),
            ["write-fragmented-output", "200", "0"],
            temporaryDirectory.FullName);
        var progress = new RecordingOutputProgress();

        try
        {
            var result = await new ProcessLauncher().LaunchAsync(plan, testMode: false, outputProgress: progress);

            Assert.Contains("[REDACTED]", result.StandardOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("fixture-value-123", result.StandardOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("fixture-secret", string.Concat(progress.Updates.Select(update => update.Text)), StringComparison.Ordinal);
            Assert.Equal(result.StandardOutput, string.Concat(progress.Updates
                .Where(update => update.Stream == ProcessOutputStream.StandardOutput)
                .Select(update => update.Text)));
        }
        finally
        {
            temporaryDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OversizedOutputIsCappedWhileReaderContinuesDraining()
    {
        var plan = CreatePlan(
            TeaBoxPlaylistType,
            GetFixtureExecutablePath(),
            ["write-large-output", "50000", "0"],
            Path.GetTempPath());
        var progress = new RecordingOutputProgress();

        var result = await new ProcessLauncher().LaunchAsync(plan, testMode: false, outputProgress: progress);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.StandardOutput.Length <= 32_768);
        Assert.Contains("[output truncated]", result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(result.StandardOutput, string.Concat(progress.Updates
            .Where(update => update.Stream == ProcessOutputStream.StandardOutput)
            .Select(update => update.Text)));
    }

    [Fact]
    public async Task ApplicationMonitorDoesNotWaitForInheritedChildHandles()
    {
        var temporaryDirectory = Directory.CreateTempSubdirectory("launcher-process-test-");
        var childProcessIdPath = Path.Combine(temporaryDirectory.FullName, "child-process-id.txt");
        var plan = CreatePlan(
            ApplicationType,
            GetFixtureExecutablePath(),
            ["spawn-child-inherit-output", childProcessIdPath, "5000", "0"],
            temporaryDirectory.FullName);
        var progress = new RecordingOutputProgress();
        var processId = 0;
        var childProcessId = 0;

        try
        {
            var result = await new ProcessLauncher().LaunchAsync(plan, testMode: false, outputProgress: progress);
            processId = Assert.IsType<int>(result.ProcessId);
            childProcessId = await ReadProcessIdAsync(childProcessIdPath, TimeSpan.FromSeconds(5));

            await progress.WaitForCompletionAsync(TimeSpan.FromSeconds(2));

            using var childProcess = Process.GetProcessById(childProcessId);
            Assert.False(childProcess.HasExited, "The output monitor must not wait for an inherited child process.");
        }
        finally
        {
            await TerminateProcessAsync(processId);
            await TerminateProcessAsync(childProcessId);
            temporaryDirectory.Delete(recursive: true);
        }
    }

    private static LaunchPlan CreatePlan(
        string actionType,
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory) =>
        new(
            "fixture-project",
            "Fixture Project",
            actionType == ApplicationType ? "button:fixture" : "playlist:fixture",
            "Fixture action",
            actionType,
            executable,
            arguments,
            workingDirectory);

    private static string GetFixtureExecutablePath()
    {
        var testOutputDirectory = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = testOutputDirectory.Parent?.Name ??
            throw new InvalidOperationException("The test build configuration could not be determined.");
        var targetFramework = testOutputDirectory.Name;
        var testsDirectory = testOutputDirectory.Parent?.Parent?.Parent?.Parent ??
            throw new InvalidOperationException("The test project directory could not be determined.");
        var fixtureOutputDirectory = Path.Combine(
            testsDirectory.FullName,
            "Launcher.ProcessFixture",
            "bin",
            configuration,
            targetFramework);
        var fixtureExecutable = Path.Combine(
            fixtureOutputDirectory,
            OperatingSystem.IsWindows() ? "Launcher.ProcessFixture.exe" : "Launcher.ProcessFixture");

        return File.Exists(fixtureExecutable)
            ? fixtureExecutable
            : throw new FileNotFoundException("The built process fixture was not found.", fixtureExecutable);
    }

    private static async Task<FixtureCapture> ReadCaptureAsync(string path, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (File.Exists(path))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(path);
                    var capture = JsonSerializer.Deserialize<FixtureCapture>(json);
                    if (capture is not null)
                    {
                        return capture;
                    }
                }
                catch (IOException)
                {
                }
                catch (JsonException)
                {
                }
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"Fixture capture was not written to '{path}'.");
    }

    private static async Task<int> ReadProcessIdAsync(string path, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (File.Exists(path))
            {
                var processIdText = await File.ReadAllTextAsync(path);
                if (int.TryParse(processIdText, out var processId))
                {
                    return processId;
                }
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"Fixture child process ID was not written to '{path}'.");
    }

    private static async Task TerminateProcessAsync(int processId)
    {
        if (processId <= 0)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync();
        }
        catch (ArgumentException)
        {
        }
    }

    private sealed class RecordingOutputProgress : IProgress<ProcessOutputUpdate>
    {
        private readonly ConcurrentQueue<ProcessOutputUpdate> _updates = new();
        private readonly TaskCompletionSource<ProcessOutputUpdate> _firstUpdate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<ProcessOutputUpdate> Updates => _updates.ToArray();

        public Task<ProcessOutputUpdate> FirstUpdate => _firstUpdate.Task;

        public Task WaitForCompletionAsync(TimeSpan timeout) => _completed.Task.WaitAsync(timeout);

        public void Report(ProcessOutputUpdate update)
        {
            _updates.Enqueue(update);
            if (update.Stream is not null && !string.IsNullOrEmpty(update.Text))
                _firstUpdate.TrySetResult(update);
            if (update.IsComplete)
                _completed.TrySetResult();
        }
    }

    private sealed record FixtureCapture(string[] Arguments, string WorkingDirectory)
    {
        public string? EnvironmentValue { get; init; }
    }
}
