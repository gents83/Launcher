using System.IO;
using System.Text;

namespace Launcher.App.Perforce;

public static class PerforceWorkspaceDefaults
{
    private const string WorkspaceRootBase = @"D:\p4ws";
    private const int MaximumWorkspaceNameLength = 128;

    public static string CreateSuggestedWorkspaceName(
        string userName,
        string machineName,
        string projectName,
        IEnumerable<string>? existingWorkspaceNames = null)
    {
        ArgumentNullException.ThrowIfNull(userName);
        ArgumentNullException.ThrowIfNull(machineName);
        ArgumentNullException.ThrowIfNull(projectName);

        var user = NormalizeNameSegment(userName, "user").ToLowerInvariant();
        var machine = NormalizeNameSegment(machineName, "machine").ToLowerInvariant();
        var project = NormalizeNameSegment(projectName, "project");
        var projectCode = project[..Math.Min(3, project.Length)].ToLowerInvariant();
        var maximumUserLength = Math.Min(user.Length, 48);
        user = user[..maximumUserLength];
        var maximumMachineLength = MaximumWorkspaceNameLength - user.Length - projectCode.Length - 2;
        machine = machine[..Math.Min(machine.Length, maximumMachineLength)];

        var baseName = $"{user}_{machine}_{projectCode}";
        var existingNames = new HashSet<string>(
            existingWorkspaceNames ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        if (!existingNames.Contains(baseName))
            return baseName;

        for (var suffix = 2; ; suffix++)
        {
            var suffixText = $"_{suffix}";
            var prefixLength = MaximumWorkspaceNameLength - suffixText.Length;
            var candidate = $"{baseName[..Math.Min(baseName.Length, prefixLength)].TrimEnd('_', '-', '.')}{suffixText}";
            if (!existingNames.Contains(candidate))
                return candidate;
        }
    }

    public static string CreateSuggestedWorkspaceNameForProjectUser(
        string windowsUserName,
        string projectName,
        IEnumerable<string>? existingWorkspaceNames = null)
    {
        ArgumentNullException.ThrowIfNull(windowsUserName);
        ArgumentNullException.ThrowIfNull(projectName);

        var user = NormalizeNameSegment(windowsUserName, "user");
        var project = NormalizeNameSegment(projectName, "project");
        user = user[..Math.Min(user.Length, 48)];
        project = project[..Math.Min(project.Length, MaximumWorkspaceNameLength - user.Length - 1)];

        // Keep the suggested client name stable; local discovery is not a reservation.
        return $"{user}_{project}";
    }

    public static bool IsValidWorkspaceName(string? workspaceName) =>
        !string.IsNullOrWhiteSpace(workspaceName)
        && workspaceName.Length <= MaximumWorkspaceNameLength
        && char.IsAsciiLetterOrDigit(workspaceName[0])
        && workspaceName.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');

    public static string ResolveSuggestedWorkspaceRoot(string? rootTemplate, string workspaceName)
    {
        if (!IsValidWorkspaceName(workspaceName))
            throw new ArgumentException("The workspace name contains unsupported characters.", nameof(workspaceName));

        var rootBase = Path.GetFullPath(WorkspaceRootBase);
        var fallbackRoot = Path.GetFullPath(Path.Combine(rootBase, workspaceName));
        if (string.IsNullOrWhiteSpace(rootTemplate))
            return fallbackRoot;

        try
        {
            var candidate = rootTemplate.Contains("{Workspace}", StringComparison.Ordinal)
                ? rootTemplate.Replace("{Workspace}", workspaceName, StringComparison.Ordinal)
                : rootTemplate;
            if (!Path.IsPathRooted(candidate))
                return fallbackRoot;

            var fullCandidate = Path.GetFullPath(candidate);
            if (string.Equals(fullCandidate, rootBase, StringComparison.OrdinalIgnoreCase))
                return fallbackRoot;

            return IsWithinRootBase(fullCandidate, rootBase) ? fullCandidate : fallbackRoot;
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or NotSupportedException or PathTooLongException)
        {
            return fallbackRoot;
        }
    }

    private static string NormalizeNameSegment(string value, string fallback)
    {
        var result = new StringBuilder(value.Length);
        foreach (var character in value.Trim())
        {
            if (char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.')
            {
                result.Append(character);
            }
            else if (result.Length == 0 || result[^1] != '_')
            {
                result.Append('_');
            }
        }

        var normalized = result.ToString().Trim('_', '-', '.');
        return normalized.Length == 0 ? fallback : normalized;
    }

    private static bool IsWithinRootBase(string candidate, string rootBase)
    {
        var relative = Path.GetRelativePath(rootBase, candidate);
        return relative != "."
            && !Path.IsPathRooted(relative)
            && !string.Equals(relative, "..", StringComparison.Ordinal)
            && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }
}
