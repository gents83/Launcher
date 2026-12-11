namespace Launcher.App.Perforce;

public enum P4vWorkspaceFormAction
{
    Create,
    Edit,
    Switch
}

public sealed record P4vWorkspaceFormRequest(
    int ProcessId,
    string PerforceServer,
    string PerforceUserName,
    P4vWorkspaceFormAction Action,
    string WorkspaceName,
    string? WorkspaceRoot);

public interface IP4vWorkspaceFormAutomation
{
    Task OpenWorkspaceFormAsync(
        P4vWorkspaceFormRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class P4vWorkspaceFormAutomationException : Exception
{
    public P4vWorkspaceFormAutomationException(string safeMessage)
        : base(safeMessage)
    {
    }
}
