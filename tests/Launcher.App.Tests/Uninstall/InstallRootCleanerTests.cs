using System.Diagnostics;
using Launcher.UninstallCleanup;

namespace Launcher.App.Tests.Uninstall;

public sealed class InstallRootCleanerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LauncherUninstallTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Clean_removes_install_tree_and_junction_without_touching_its_target()
    {
        var installRoot = Path.Combine(_root, "install");
        var outsideRoot = Path.Combine(_root, "outside");
        Directory.CreateDirectory(Path.Combine(installRoot, "projects", "images"));
        Directory.CreateDirectory(outsideRoot);
        File.WriteAllText(Path.Combine(installRoot, "launcher.json"), "local config");
        File.WriteAllText(Path.Combine(installRoot, "projects", "images", "tile.png"), "image");
        var sentinelPath = Path.Combine(outsideRoot, "keep.txt");
        File.WriteAllText(sentinelPath, "outside sentinel");
        CreateJunction(Path.Combine(installRoot, "external"), outsideRoot);

        InstallRootCleaner.Clean(installRoot);

        Assert.False(Directory.Exists(installRoot));
        Assert.Equal("outside sentinel", File.ReadAllText(sentinelPath));
    }

    [Fact]
    public void Clean_preserves_only_uninstaller_files_and_the_running_helper_parent()
    {
        var installRoot = Path.Combine(_root, "install");
        var dependencyRoot = Path.Combine(installRoot, "deps");
        Directory.CreateDirectory(dependencyRoot);
        File.WriteAllText(Path.Combine(installRoot, "LAUNCHER.exe"), "launcher marker");
        File.WriteAllText(Path.Combine(installRoot, "launcher.json"), "config");
        var uninstaller = Path.Combine(installRoot, "unins000.exe");
        var uninstallerData = Path.Combine(installRoot, "unins000.dat");
        var cleanupHelper = Path.Combine(dependencyRoot, "Launcher.UninstallCleanup.exe");
        File.WriteAllText(uninstaller, "uninstaller");
        File.WriteAllText(uninstallerData, "uninstaller state");
        File.WriteAllText(cleanupHelper, "running helper");
        File.WriteAllText(Path.Combine(dependencyRoot, "bootstrapper.bin"), "runtime");
        File.WriteAllText(Path.Combine(installRoot, "user.txt"), "user data");

        InstallRootCleaner.Clean(installRoot, [uninstaller, uninstallerData, cleanupHelper]);

        Assert.True(Directory.Exists(installRoot));
        Assert.Equal(
            new[] { uninstaller, uninstallerData }.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray(),
            Directory.EnumerateFiles(installRoot).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray());
        Assert.Equal([cleanupHelper], Directory.EnumerateFiles(dependencyRoot).ToArray());

        File.Delete(cleanupHelper);
        Directory.Delete(dependencyRoot, recursive: false);
        Assert.True(File.Exists(uninstaller));
        Assert.True(File.Exists(uninstallerData));
    }

    [Fact]
    public void Clean_refuses_an_install_root_that_is_a_junction()
    {
        var realRoot = Path.Combine(_root, "real-install");
        var outsideRoot = Path.Combine(_root, "outside");
        Directory.CreateDirectory(realRoot);
        Directory.CreateDirectory(outsideRoot);
        var sentinelPath = Path.Combine(outsideRoot, "keep.txt");
        File.WriteAllText(sentinelPath, "outside sentinel");
        var installLink = Path.Combine(_root, "install-link");
        CreateJunction(installLink, outsideRoot);

        Assert.Throws<IOException>(() => InstallRootCleaner.ValidateInstallRoot(installLink));
        Assert.Throws<IOException>(() => InstallRootCleaner.Clean(installLink));

        Assert.Equal("outside sentinel", File.ReadAllText(sentinelPath));
        Assert.True(Directory.Exists(realRoot));
    }

    [Fact]
    public void Clean_refuses_a_reparse_ancestor_before_removing_install_files()
    {
        var realParent = Path.Combine(_root, "real-parent");
        var installRoot = Path.Combine(realParent, "install");
        var outsideRoot = Path.Combine(_root, "outside");
        Directory.CreateDirectory(installRoot);
        Directory.CreateDirectory(outsideRoot);
        File.WriteAllText(Path.Combine(installRoot, "LAUNCHER.exe"), "launcher marker");
        var sentinelPath = Path.Combine(installRoot, "keep.txt");
        File.WriteAllText(sentinelPath, "still installed");
        var parentLink = Path.Combine(_root, "ancestor-link");
        CreateJunction(parentLink, realParent);

        Assert.Throws<IOException>(() => InstallRootCleaner.ValidateInstallRoot(Path.Combine(parentLink, "install")));
        Assert.Throws<IOException>(() => InstallRootCleaner.Clean(Path.Combine(parentLink, "install")));

        Assert.Equal("still installed", File.ReadAllText(sentinelPath));
    }

    [Fact]
    public void Clean_preflights_locked_files_before_deleting_any_content()
    {
        var installRoot = Path.Combine(_root, "install");
        Directory.CreateDirectory(installRoot);
        File.WriteAllText(Path.Combine(installRoot, "LAUNCHER.exe"), "launcher marker");
        var ordinaryFile = Path.Combine(installRoot, "ordinary.txt");
        var lockedFile = Path.Combine(installRoot, "locked.txt");
        File.WriteAllText(ordinaryFile, "preserve until preflight succeeds");
        File.WriteAllText(lockedFile, "locked");
        using var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.Throws<IOException>(() => InstallRootCleaner.Clean(installRoot));

        Assert.Equal("preserve until preflight succeeds", File.ReadAllText(ordinaryFile));
        Assert.True(Directory.Exists(installRoot));
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        startInfo.Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"";
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not create the junction test fixture.");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Could not create the junction test fixture: {process.StandardError.ReadToEnd()}");
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            RemoveDirectoryTreeNoFollow(_root);
    }

    private static void RemoveDirectoryTreeNoFollow(string path)
    {
        foreach (var child in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.TopDirectoryOnly))
        {
            var attributes = File.GetAttributes(child);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if ((attributes & FileAttributes.Directory) != 0)
                    Directory.Delete(child, recursive: false);
                else
                    File.Delete(child);
            }
            else if ((attributes & FileAttributes.Directory) != 0)
            {
                RemoveDirectoryTreeNoFollow(child);
            }
            else
            {
                File.Delete(child);
            }
        }

        Directory.Delete(path, recursive: false);
    }
}
