using System.Globalization;
using System.IO;

namespace Launcher.App.Perforce;

public sealed record PerforceWorkspaceEntry(string Client, string Owner, string Root, string Host = "");

public sealed record PerforceWorkspaceSpec(string Client, string Owner, string Root, string View);

public interface IPerforceWorkspaceCatalog
{
    Task<IReadOnlyList<PerforceWorkspaceEntry>> ListWorkspacesAsync(
        string server,
        string user,
        CancellationToken cancellationToken = default);

    Task<PerforceWorkspaceSpec> ReadWorkspaceAsync(
        string server,
        string user,
        string workspace,
        CancellationToken cancellationToken = default);

    Task<long?> GetLatestSyncedChangeAsync(
        string server,
        string user,
        string workspace,
        CancellationToken cancellationToken = default);
}

/// <summary>Reads workspace metadata from Perforce without changing client specs.</summary>
public sealed class PerforceWorkspaceCatalog : IPerforceWorkspaceCatalog
{
    private readonly IPerforceCommandRunner _commandRunner;

    public PerforceWorkspaceCatalog(IPerforceCommandRunner commandRunner)
    {
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
    }

    public async Task<IReadOnlyList<PerforceWorkspaceEntry>> ListWorkspacesAsync(
        string server,
        string user,
        CancellationToken cancellationToken = default)
    {
        ValidateConnectionValue(server, nameof(server));
        ValidateConnectionValue(user, nameof(user));
        cancellationToken.ThrowIfCancellationRequested();

        var result = await _commandRunner.RunAsync(
            server,
            user,
            workspace: null,
            ["-ztag", "clients", "-u", user],
            standardInput: null,
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            throw new InvalidOperationException("Perforce workspaces could not be loaded. Log in to the selected connection, then return to this window to retry.");

        var entries = ParseWorkspaceList(result.StandardOutput, user)
            .Where(IsWorkspaceUsableOnThisComputer)
            .ToArray();
        return Array.AsReadOnly(entries);
    }

    public async Task<long?> GetLatestSyncedChangeAsync(
        string server,
        string user,
        string workspace,
        CancellationToken cancellationToken = default)
    {
        ValidateConnectionValue(server, nameof(server));
        ValidateConnectionValue(user, nameof(user));
        ValidateWorkspaceName(workspace);
        cancellationToken.ThrowIfCancellationRequested();

        var result = await _commandRunner.RunAsync(
            server,
            user,
            workspace,
            ["-ztag", "changes", "-m", "1", "-s", "submitted", "//...#have"],
            standardInput: null,
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            throw new InvalidOperationException("The latest Perforce changelist could not be loaded.");

        const string changeTag = "... change ";
        foreach (var line in result.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            if (!line.StartsWith(changeTag, StringComparison.OrdinalIgnoreCase))
                continue;

            if (long.TryParse(line[changeTag.Length..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var change)
                && change > 0)
            {
                return change;
            }

            throw new InvalidDataException("Perforce returned an invalid changelist number.");
        }

        return null;
    }

    public async Task<PerforceWorkspaceSpec> ReadWorkspaceAsync(
        string server,
        string user,
        string workspace,
        CancellationToken cancellationToken = default)
    {
        ValidateConnectionValue(server, nameof(server));
        ValidateConnectionValue(user, nameof(user));
        ValidateWorkspaceName(workspace);
        cancellationToken.ThrowIfCancellationRequested();

        var result = await _commandRunner.RunAsync(
            server,
            user,
            workspace: null,
            ["client", "-o", workspace],
            standardInput: null,
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            throw new InvalidOperationException("The selected Perforce workspace spec could not be read.");

        var client = PerforceWorkspaceProvisioner.ReadClientSpecField(result.StandardOutput, "Client");
        var owner = PerforceWorkspaceProvisioner.ReadClientSpecField(result.StandardOutput, "Owner");
        var root = PerforceWorkspaceProvisioner.ReadClientSpecField(result.StandardOutput, "Root");
        var host = PerforceWorkspaceProvisioner.ReadClientSpecField(result.StandardOutput, "Host");
        if (!string.Equals(client, workspace, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(owner, user, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(root)
            || !Path.IsPathFullyQualified(root)
            || root.Any(char.IsControl)
            || !PerforceWorkspaceProvisioner.TryReadClientSpecView(result.StandardOutput, workspace, out var normalizedView))
        {
            throw new InvalidDataException("The selected Perforce workspace spec is invalid or belongs to another user.");
        }

        var normalizedRoot = Path.GetFullPath(root!);
        if (!IsWorkspaceUsableOnThisComputer(
            new PerforceWorkspaceEntry(client!, owner!, normalizedRoot, host ?? string.Empty)))
        {
            throw new InvalidDataException("The selected Perforce workspace is no longer usable on this computer.");
        }

        return new PerforceWorkspaceSpec(
            client!,
            owner!,
            normalizedRoot,
            PerforceWorkspaceProvisioner.RestoreWorkspaceToken(normalizedView, workspace));
    }

    private static IReadOnlyList<PerforceWorkspaceEntry> ParseWorkspaceList(string output, string user)
    {
        var entries = new List<PerforceWorkspaceEntry>();
        string? client = null;
        string? owner = null;
        string? root = null;
        string? host = null;

        void AddCurrent()
        {
            if (!string.IsNullOrWhiteSpace(client)
                && !string.IsNullOrWhiteSpace(owner)
                && string.Equals(owner, user, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(root)
                && !root.Any(char.IsControl))
            {
                entries.Add(new PerforceWorkspaceEntry(client, owner, root, host ?? string.Empty));
            }
        }

        foreach (var line in output.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            if (line.StartsWith("... client ", StringComparison.OrdinalIgnoreCase))
            {
                AddCurrent();
                client = line[11..].Trim();
                owner = null;
                root = null;
                host = null;
            }
            else if (line.StartsWith("... Owner ", StringComparison.OrdinalIgnoreCase))
            {
                owner = line[10..].Trim();
            }
            else if (line.StartsWith("... Host ", StringComparison.OrdinalIgnoreCase))
            {
                host = line[9..].Trim();
            }
            else if (line.StartsWith("... Root ", StringComparison.OrdinalIgnoreCase))
            {
                root = line[9..].Trim().Trim('"');
            }
        }

        AddCurrent();
        return entries
            .Where(entry => IsValidWorkspaceName(entry.Client))
            .OrderBy(entry => entry.Client, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsWorkspaceUsableOnThisComputer(PerforceWorkspaceEntry workspace)
    {
        if (!string.IsNullOrWhiteSpace(workspace.Host)
            && !string.Equals(workspace.Host, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Path.IsPathFullyQualified(workspace.Root))
            return false;

        try
        {
            return Directory.Exists(Path.GetFullPath(workspace.Root));
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static void ValidateConnectionValue(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal)
            || value.Any(static character => char.IsControl(character) || char.IsWhiteSpace(character) || character == ','))
        {
            throw new ArgumentException("The Perforce connection value is invalid.", parameterName);
        }
    }

    private static void ValidateWorkspaceName(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (!IsValidWorkspaceName(value))
            throw new ArgumentException("The Perforce workspace name is invalid.", nameof(value));
    }

    private static bool IsValidWorkspaceName(string value) =>
        value.Length <= 128
        && value.Length > 0
        && char.IsAsciiLetterOrDigit(value[0])
        && value.All(static character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
}
