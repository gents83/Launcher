namespace Launcher.Update.Packages;

internal static class DirectoryPromotion
{
    private const int MaximumAttempts = 4;
    private const int Win32Facility = unchecked((int)0x80070000);

    internal static async Task MoveWithRetryAsync(
        string sourcePath,
        string destinationPath,
        Action<string, string> moveDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(moveDirectory);

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                moveDirectory(sourcePath, destinationPath);
                return;
            }
            catch (Exception exception) when (
                attempt + 1 < MaximumAttempts && IsRetryableWin32MoveError(exception))
            {
                var delay = TimeSpan.FromMilliseconds(100 * (1 << attempt));
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsRetryableWin32MoveError(Exception exception)
    {
        if (!OperatingSystem.IsWindows() || exception is not (IOException or UnauthorizedAccessException))
        {
            return false;
        }

        var hResult = exception.HResult;
        if ((hResult & unchecked((int)0xFFFF0000)) != Win32Facility)
        {
            return false;
        }

        var errorCode = hResult & 0xFFFF;
        return errorCode is 5 or 32 or 33;
    }
}
