using Launcher.Update.Packages;

namespace Launcher.Update.Tests.Packages;

public sealed class DirectoryPromotionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Launcher.Update.Tests", Guid.NewGuid().ToString("N"));

    public DirectoryPromotionTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task MoveWithRetryAsync_retries_transient_access_denied_before_promoting()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var source = Path.Combine(_root, "candidate");
        var destination = Path.Combine(_root, "versions", "1.2.3");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(Path.Combine(source, "payload.txt"), "payload");

        var attempts = 0;
        Action<string, string> moveDirectory = (sourcePath, destinationPath) =>
        {
            if (++attempts == 1)
            {
                throw new SimulatedWin32IOException(5);
            }

            Directory.Move(sourcePath, destinationPath);
        };

        await InvokeMoveWithRetryAsync(source, destination, moveDirectory);

        Assert.Equal(2, attempts);
        Assert.Equal("payload", File.ReadAllText(Path.Combine(destination, "payload.txt")));
        Assert.False(Directory.Exists(source));
    }

    [Fact]
    public async Task MoveWithRetryAsync_does_not_retry_non_transient_errors()
    {
        var source = Path.Combine(_root, "candidate");
        var destination = Path.Combine(_root, "versions", "1.2.3");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destination);

        var attempts = 0;
        Action<string, string> moveDirectory = (_, _) =>
        {
            attempts++;
            throw new IOException("Permanent move error.");
        };

        await Assert.ThrowsAsync<IOException>(() => InvokeMoveWithRetryAsync(source, destination, moveDirectory));

        Assert.Equal(1, attempts);
        Assert.True(Directory.Exists(source));
    }

    private static Task InvokeMoveWithRetryAsync(
        string source,
        string destination,
        Action<string, string> moveDirectory) =>
        DirectoryPromotion.MoveWithRetryAsync(
            source,
            destination,
            moveDirectory,
            CancellationToken.None);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class SimulatedWin32IOException : IOException
    {
        public SimulatedWin32IOException(int errorCode) : base("Simulated Win32 error.")
        {
            HResult = unchecked((int)(0x80070000u | (uint)errorCode));
        }
    }
}
