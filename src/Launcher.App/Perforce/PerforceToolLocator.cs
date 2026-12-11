using System.IO;
using Microsoft.Win32;

namespace Launcher.App.Perforce;

public sealed class PerforceToolLocator : IPerforceToolLocator
{
    private const string AppPathsRegistryKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
    private readonly string[] _searchDirectories;

    public PerforceToolLocator()
        : this(Environment.GetEnvironmentVariable("PATH"), GetKnownInstallDirectories())
    {
    }

    internal PerforceToolLocator(string? pathValue, IEnumerable<string> additionalSearchDirectories)
    {
        ArgumentNullException.ThrowIfNull(additionalSearchDirectories);
        _searchDirectories = (pathValue ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(additionalSearchDirectories)
            .Where(directory => !string.IsNullOrWhiteSpace(directory))
            .Select(NormalizeDirectory)
            .Where(directory => directory is not null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public PerforceToolAvailability Locate() => new(
        ResolveP4Executable(),
        ResolveP4vExecutable(string.Empty));

    public string? ResolveP4Executable() => FindExecutable("p4.exe");

    public string? ResolveP4vExecutable(string configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
            return configuredPath;

        return FindExecutable("p4v.exe");
    }

    private string? FindExecutable(string fileName)
    {
        foreach (var directory in _searchDirectories)
        {
            var executable = Path.Combine(directory, fileName);
            if (File.Exists(executable))
                return executable;
        }

        return null;
    }

    private static IEnumerable<string> GetKnownInstallDirectories()
    {
        var paths = new List<string>();
        AddUnder(paths, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddUnder(paths, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        AddUnder(paths, localAppData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            paths.Add(Path.Combine(localAppData, "Programs", "Perforce"));

        AddAppPathDirectory(paths, Registry.CurrentUser);
        AddAppPathDirectory(paths, Registry.LocalMachine);
        return paths;
    }

    private static void AddUnder(List<string> paths, string root)
    {
        if (!string.IsNullOrWhiteSpace(root))
            paths.Add(Path.Combine(root, "Perforce"));
    }

    private static void AddAppPathDirectory(List<string> paths, RegistryKey hive)
    {
        using var key = hive.OpenSubKey(AppPathsRegistryKey);
        foreach (var executableName in new[] { "p4.exe", "p4v.exe" })
        {
            using var executableKey = key?.OpenSubKey(executableName);
            var executablePath = executableKey?.GetValue(null) as string;
            if (!string.IsNullOrWhiteSpace(executablePath))
                paths.Add(Path.GetDirectoryName(executablePath)!);
        }
    }

    private static string? NormalizeDirectory(string directory)
    {
        try
        {
            return Path.GetFullPath(directory.Trim().Trim('"'));
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
