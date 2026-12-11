namespace Launcher.App.Settings;

public sealed record TeaBoxPerforceConnectionProfile(
    string DisplayName,
    string Server,
    string UserName);

public sealed record TeaBoxFieldValue(
    string? Value,
    string? BranchValue,
    string? ProjectOptionsValue);

public sealed record TeaBoxPerforceConnectionSettings(
    TeaBoxFieldValue PerforceServer,
    TeaBoxFieldValue PerforceUserName,
    TeaBoxFieldValue PerforceWorkspace);

public sealed record TeaBoxProjectSettingsSnapshot(
    string ProjectName,
    TeaBoxFieldValue PerforceServer,
    TeaBoxFieldValue PerforceUserName,
    TeaBoxFieldValue PerforceWorkspace,
    TeaBoxFieldValue WorkspaceRoot,
    string ProjectFolderName,
    string EngineFolder,
    TeaBoxEngineFolderRole EngineFolderRole,
    TeaBoxPasswordState PasswordState)
{
    public string PerforceView { get; init; } = string.Empty;

    public bool WorkspaceViewRequired { get; init; }
}

public sealed record TeaBoxProjectSettingsSaveRequest(
    string PerforceServer,
    string PerforceUserName,
    string PerforceWorkspace,
    string WorkspaceRoot,
    string ProjectFolderName,
    string EngineFolder,
    TeaBoxFieldResolution[] Resolutions,
    TeaBoxPasswordResolution PasswordResolution,
    string? NewPassword)
{
    public string? WorkspaceView { get; init; }
}

public sealed record TeaBoxFieldResolution(string Field, TeaBoxFieldSource Source);

public enum TeaBoxEngineFolderRole
{
    Unselected,
    Programmer,
    NonProgrammer,
    Custom
}

public enum TeaBoxPasswordState
{
    Missing,
    Saved,
    Conflict,
    Unreadable
}

public enum TeaBoxFieldSource
{
    Branch,
    ProjectOptions,
    Custom
}

public enum TeaBoxPasswordResolution
{
    KeepCurrent,
    UseBranch,
    UseProjectOptions,
    Replace
}
