namespace Launcher.UninstallCleanup;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 2 || args[0] is not ("--validate-root" or "--preflight" or "--clean-root"))
            return 2;

        var preservePaths = new List<string>();
        for (var index = 2; index < args.Length; index++)
        {
            if (args[index] != "--preserve" || index + 1 >= args.Length)
                return 2;

            preservePaths.Add(args[++index]);
        }

        try
        {
            if (args[0] == "--validate-root")
            {
                InstallRootCleaner.ValidateInstallRoot(args[1]);
            }
            else if (args[0] == "--preflight")
            {
                InstallRootCleaner.Preflight(args[1], preservePaths);
            }
            else
            {
                InstallRootCleaner.Clean(args[1], preservePaths);
            }

            return 0;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException
                or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine("Safe install-folder cleanup failed. Close running applications and retry uninstall.");
            return 1;
        }
    }
}
