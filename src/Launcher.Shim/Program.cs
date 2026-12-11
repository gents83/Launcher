using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace Launcher.Shim;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var testErrorFile = Environment.GetEnvironmentVariable("PROJECT_LAUNCHER_SHIM_TEST_ERROR_FILE");
        try
        {
            using var process = LauncherShimRunner.Start(AppContext.BaseDirectory, args);
            return 0;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidOperationException or Win32Exception)
        {
            if (!string.IsNullOrWhiteSpace(testErrorFile))
            {
                File.WriteAllText(testErrorFile, exception.ToString());
                return 1;
            }

            ShowNativeMessageBox(
                IntPtr.Zero,
                $"Project Launcher could not start its bootstrapper. Sync the complete Launcher folder and try again. {exception.Message}",
                "Project Launcher",
                MessageBoxErrorIcon);
            return 1;
        }
    }

    private const uint MessageBoxErrorIcon = 0x00000010;

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int ShowNativeMessageBox(
        IntPtr windowHandle,
        string text,
        string caption,
        uint type);
}
