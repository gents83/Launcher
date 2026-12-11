namespace Launcher.App.Settings;

public sealed class TeaBoxPerforceCredentials
{
    public TeaBoxPerforceCredentials(
        string perforceServer,
        string perforceUserName,
        string perforceWorkspace,
        string password,
        string? workspaceRoot = null)
    {
        PerforceServer = perforceServer;
        PerforceUserName = perforceUserName;
        PerforceWorkspace = perforceWorkspace;
        Password = password;
        WorkspaceRoot = workspaceRoot;
    }

    public string PerforceServer { get; }

    public string PerforceUserName { get; }

    public string PerforceWorkspace { get; }

    public string Password { get; }

    public string? WorkspaceRoot { get; }

    public bool WorkspaceRootWasOverridden { get; init; }
}
