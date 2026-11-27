using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Launcher.UninstallCleanup;

/// <summary>Preflights and removes an install tree without following reparse points.</summary>
public static class InstallRootCleaner
{
    private const uint DeleteAccess = 0x00010000;
    private const uint ReadAttributesAccess = 0x00000080;
    private const uint WriteAttributesAccess = 0x00000100;
    private const uint FileListDirectoryAccess = 0x00000001;
    private const uint ShareRead = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint DirectoryAttribute = 0x00000010;
    private const uint ReadOnlyAttribute = 0x00000001;
    private const uint ReparsePointAttribute = 0x00000400;
    private const uint NormalAttribute = 0x00000080;
    private const uint SymbolicLinkTag = 0xA000000C;
    private const uint MountPointTag = 0xA0000003;
    private const int FileBasicInfoClass = 0;
    private const int FileAttributeTagInfoClass = 9;
    private const int FileDispositionInfoClass = 4;
    private const int MaximumEntries = 100_000;
    private const int MaximumDepth = 128;

    public static void ValidateInstallRoot(string installationRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationRoot);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installationRoot));
        var volumeRoot = Path.GetPathRoot(root);
        if (string.IsNullOrWhiteSpace(volumeRoot)
            || string.Equals(
                Path.TrimEndingDirectorySeparator(root),
                Path.TrimEndingDirectorySeparator(volumeRoot),
                StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(root))
        {
            throw new IOException("The Launcher install directory could not be verified.");
        }

        var ancestorHandles = OpenAndValidateAncestors(root);
        try
        {
            using var rootHandle = OpenNoFollowNode(root);
            ValidateDirectoryHandle(rootHandle);
            if (!HasRegularLauncherMarker(root))
                throw new IOException("The Launcher install directory could not be verified.");
        }
        finally
        {
            DisposeHandles(ancestorHandles);
        }
    }

    public static void Preflight(string installationRoot, IEnumerable<string>? preservedFiles = null)
    {
        using var tree = BuildTree(installationRoot, preservedFiles);
    }

    public static void Clean(string installationRoot, IEnumerable<string>? preservedFiles = null)
    {
        using var tree = BuildTree(installationRoot, preservedFiles);
        if (tree is null)
            return;

        DeleteNode(tree.Root, tree.PreservedPaths);
    }

    private static CleanupTree? BuildTree(string installationRoot, IEnumerable<string>? preservedFiles)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Install cleanup is supported only on Windows.");
        ArgumentException.ThrowIfNullOrWhiteSpace(installationRoot);

        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installationRoot));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            throw new IOException("The install directory path is invalid.", exception);
        }

        var volumeRoot = Path.GetPathRoot(root);
        if (string.IsNullOrWhiteSpace(volumeRoot)
            || string.Equals(
                Path.TrimEndingDirectorySeparator(root),
                Path.TrimEndingDirectorySeparator(volumeRoot),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("Refusing to clean a filesystem root.");
        }

        if (!Directory.Exists(root))
            return null;

        var preserved = NormalizePreservedPaths(root, preservedFiles);
        var ancestorHandles = OpenAndValidateAncestors(root);
        CleanupNode? rootNode = null;
        try
        {
            var entryCount = 0;
            rootNode = BuildNode(root, preserved, depth: 0, ref entryCount, isRoot: true);
            if (!rootNode.IsDirectory || rootNode.IsReparsePoint)
                throw new IOException("The install directory is not a regular directory.");
            if (!ContainsLauncherMarker(rootNode))
                throw new IOException("The install directory could not be verified as a Launcher installation.");

            return new CleanupTree(rootNode, ancestorHandles, preserved);
        }
        catch
        {
            rootNode?.Dispose();
            DisposeHandles(ancestorHandles);
            throw;
        }
    }

    private static HashSet<string> NormalizePreservedPaths(
        string root,
        IEnumerable<string>? preservedFiles)
    {
        var preserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (preservedFiles is null)
            return preserved;

        foreach (var file in preservedFiles)
        {
            if (string.IsNullOrWhiteSpace(file))
                throw new IOException("An uninstall-preserved path is invalid.");

            var fullPath = Path.GetFullPath(file);
            if (!IsWithin(root, fullPath))
                throw new IOException("An uninstall-preserved path is outside the install directory.");
            preserved.Add(fullPath);
        }

        return preserved;
    }

    private static List<SafeFileHandle> OpenAndValidateAncestors(string root)
    {
        var volumeRoot = Path.GetPathRoot(root)
            ?? throw new IOException("The install directory has no filesystem root.");
        var handles = new List<SafeFileHandle>();
        try
        {
            var current = Path.TrimEndingDirectorySeparator(volumeRoot);
            var rootHandle = OpenNoFollowAncestor(current);
            handles.Add(rootHandle);
            ValidateDirectoryHandle(rootHandle);

            var relative = Path.GetRelativePath(volumeRoot, root);
            if (relative == ".")
                throw new IOException("Refusing to clean a filesystem root.");

            var components = relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            for (var index = 0; index < components.Length - 1; index++)
            {
                current = Path.Combine(current, components[index]);
                var handle = OpenNoFollowAncestor(current);
                handles.Add(handle);
                ValidateDirectoryHandle(handle);
            }

            return handles;
        }
        catch
        {
            DisposeHandles(handles);
            throw;
        }
    }

    private static SafeFileHandle OpenNoFollowDirectory(string path)
    {
        var handle = CreateFileW(
            ToExtendedPath(path),
            DeleteAccess | ReadAttributesAccess | WriteAttributesAccess,
            ShareRead,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw CreateIoException("Could not safely inspect the install directory", error);
        }

        return handle;
    }

    private static SafeFileHandle OpenNoFollowAncestor(string path)
    {
        var handle = CreateFileW(
            ToExtendedPath(path),
            ReadAttributesAccess | FileListDirectoryAccess,
            ShareRead,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw CreateIoException("Could not safely inspect the install path", error);
        }

        return handle;
    }

    private static CleanupNode BuildNode(
        string path,
        HashSet<string> preservedPaths,
        int depth,
        ref int entryCount,
        bool isRoot = false)
    {
        if (depth > MaximumDepth || ++entryCount > MaximumEntries)
            throw new IOException("The install directory exceeds safe cleanup limits.");

        var fullPath = Path.GetFullPath(path);
        if (preservedPaths.Contains(fullPath))
        {
            ValidatePreservedFile(fullPath);
            return CleanupNode.Preserved(fullPath);
        }

        var handle = OpenNoFollowNode(fullPath);
        CleanupNode? node = null;
        try
        {
            var info = GetAttributeTagInfo(handle);
            var isDirectory = (info.FileAttributes & DirectoryAttribute) != 0;
            var isReparsePoint = (info.FileAttributes & ReparsePointAttribute) != 0;
            if (isRoot && (!isDirectory || isReparsePoint))
                throw new IOException("The install directory is a reparse point or not a directory.");

            node = new CleanupNode(fullPath, handle, isDirectory, isReparsePoint);
            handle = null!;
            if (isReparsePoint)
            {
                if (info.ReparseTag is not (SymbolicLinkTag or MountPointTag))
                    throw new IOException("The install directory contains an unsupported reparse point.");
                return node!;
            }

            if (!isDirectory)
                return node!;

            foreach (var childPath in Directory.EnumerateFileSystemEntries(fullPath, "*", SearchOption.TopDirectoryOnly))
            {
                node.Children.Add(BuildNode(childPath, preservedPaths, depth + 1, ref entryCount));
            }

            return node!;
        }
        catch
        {
            node?.Dispose();
            handle?.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenNoFollowNode(string path)
    {
        var handle = CreateFileW(
            ToExtendedPath(path),
            DeleteAccess | ReadAttributesAccess | WriteAttributesAccess,
            ShareRead,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw CreateIoException("Could not safely inspect an install entry", error);
        }

        return handle;
    }

    private static void ValidatePreservedFile(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new IOException("An Inno Setup uninstall file could not be verified.", exception);
        }

        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("An Inno Setup uninstall file is not a regular file.");
    }

    private static void ValidateDirectoryHandle(SafeFileHandle handle)
    {
        var info = GetAttributeTagInfo(handle);
        if ((info.FileAttributes & DirectoryAttribute) == 0
            || (info.FileAttributes & ReparsePointAttribute) != 0)
        {
            throw new IOException("The install path contains a reparse point or non-directory component.");
        }
    }

    private static FileAttributeTagInfo GetAttributeTagInfo(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(
                handle,
                FileAttributeTagInfoClass,
                out FileAttributeTagInfo info,
                (uint)Marshal.SizeOf<FileAttributeTagInfo>()))
        {
            throw CreateIoException("Could not inspect an install entry", Marshal.GetLastWin32Error());
        }

        return info;
    }

    private static void DeleteNode(CleanupNode node, HashSet<string> preservedPaths)
    {
        if (node.IsPreserved)
            return;

        var handle = node.Handle ?? throw new IOException("An install entry handle is unavailable.");
        if (node.IsDirectory && !node.IsReparsePoint)
        {
            foreach (var child in node.Children)
                DeleteNode(child, preservedPaths);

            var remaining = Directory.EnumerateFileSystemEntries(node.Path, "*", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFullPath)
                .ToArray();
            if (remaining.Length > 0)
            {
                if (remaining.All(path => IsPreservedOrAncestor(path, preservedPaths)))
                    return;

                throw new IOException("The install directory changed during cleanup.");
            }
        }

        ClearReadOnlyAttribute(handle);
        MarkForDeletion(handle);
        node.Dispose();
    }

    private static void ClearReadOnlyAttribute(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(
                handle,
                FileBasicInfoClass,
                out FileBasicInfo info,
                (uint)Marshal.SizeOf<FileBasicInfo>()))
        {
            throw CreateIoException("Could not inspect install file attributes", Marshal.GetLastWin32Error());
        }

        if ((info.FileAttributes & ReadOnlyAttribute) == 0)
            return;

        info.FileAttributes &= ~ReadOnlyAttribute;
        if (info.FileAttributes == 0)
            info.FileAttributes = NormalAttribute;
        if (!SetFileInformationByHandle(
                handle,
                FileBasicInfoClass,
                ref info,
                (uint)Marshal.SizeOf<FileBasicInfo>()))
        {
            throw CreateIoException("Could not clear an install file read-only flag", Marshal.GetLastWin32Error());
        }
    }

    private static void MarkForDeletion(SafeFileHandle handle)
    {
        var disposition = new FileDispositionInfo { DeleteFile = true };
        if (!SetFileInformationByHandle(
                handle,
                FileDispositionInfoClass,
                ref disposition,
                (uint)Marshal.SizeOf<FileDispositionInfo>()))
        {
            throw CreateIoException("Could not remove an install entry", Marshal.GetLastWin32Error());
        }
    }

    private static bool ContainsLauncherMarker(CleanupNode root) =>
        root.Children.Any(child =>
            !child.IsPreserved
            && !child.IsDirectory
            && !child.IsReparsePoint
            && (string.Equals(Path.GetFileName(child.Path), "LAUNCHER.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(child.Path), "launcher.json", StringComparison.OrdinalIgnoreCase)));

    private static bool HasRegularLauncherMarker(string root) =>
        IsRegularFile(Path.Combine(root, "LAUNCHER.exe"))
        || IsRegularFile(Path.Combine(root, "launcher.json"));

    private static bool IsRegularFile(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsPreservedOrAncestor(string path, HashSet<string> preservedPaths) =>
        preservedPaths.Contains(path)
        || preservedPaths.Any(preservedPath => IsWithin(path, preservedPath));

    private static bool IsWithin(string root, string candidate)
    {
        var relative = Path.GetRelativePath(root, candidate);
        return relative == "."
            || (!Path.IsPathRooted(relative)
                && relative is not ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    private static string ToExtendedPath(string path)
    {
        if (path.StartsWith("\\\\?\\", StringComparison.Ordinal))
            return path;
        if (path.StartsWith("\\\\", StringComparison.Ordinal))
            return "\\\\?\\UNC\\" + path[2..];
        return "\\\\?\\" + path;
    }

    private static IOException CreateIoException(string message, int error) =>
        new(message, new Win32Exception(error));

    private static void DisposeHandles(IEnumerable<SafeFileHandle> handles)
    {
        foreach (var handle in handles.Reverse())
            handle.Dispose();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file,
        int fileInformationClass,
        out FileAttributeTagInfo fileInformation,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file,
        int fileInformationClass,
        out FileBasicInfo fileInformation,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle file,
        int fileInformationClass,
        ref FileBasicInfo fileInformation,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle file,
        int fileInformationClass,
        ref FileDispositionInfo fileInformation,
        uint bufferSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo
    {
        [MarshalAs(UnmanagedType.U1)]
        public bool DeleteFile;
    }

    private sealed class CleanupNode(
        string path,
        SafeFileHandle? handle,
        bool isDirectory,
        bool isReparsePoint,
        bool isPreserved = false) : IDisposable
    {
        public string Path { get; } = path;
        public SafeFileHandle? Handle { get; private set; } = handle;
        public bool IsDirectory { get; } = isDirectory;
        public bool IsReparsePoint { get; } = isReparsePoint;
        public bool IsPreserved { get; } = isPreserved;
        public List<CleanupNode> Children { get; } = [];

        public static CleanupNode Preserved(string path) => new(path, null, false, false, isPreserved: true);

        public void Dispose()
        {
            foreach (var child in Children)
                child.Dispose();
            Children.Clear();
            Handle?.Dispose();
            Handle = null;
        }
    }

    private sealed class CleanupTree(
        CleanupNode root,
        List<SafeFileHandle> ancestorHandles,
        HashSet<string> preservedPaths) : IDisposable
    {
        public CleanupNode Root { get; } = root;
        public HashSet<string> PreservedPaths { get; } = preservedPaths;

        public void Dispose()
        {
            Root.Dispose();
            DisposeHandles(ancestorHandles);
        }
    }
}
