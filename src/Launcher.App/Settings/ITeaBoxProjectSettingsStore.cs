using Launcher.App.Perforce;
using Launcher.Core.Configuration;

namespace Launcher.App.Settings;

public interface ITeaBoxProjectSettingsStore
{
    IReadOnlyList<TeaBoxPerforceConnectionProfile> ListPerforceConnections();

    TeaBoxProjectSettingsSnapshot Load(ProjectConfig project);

    TeaBoxPerforceConnectionSettings LoadPerforceConnectionSettings(ProjectConfig project);

    TeaBoxPerforceCredentials LoadPerforceCredentials(ProjectConfig project);

    TeaBoxPerforceCredentials LoadPerforceConnectionCredentials(ProjectConfig project);

    TeaBoxProjectSettingsSnapshot Save(ProjectConfig project, TeaBoxProjectSettingsSaveRequest request);

    TeaBoxProjectSettingsSnapshot ImportPerforceWorkspace(
        ProjectConfig project,
        string server,
        string userName,
        PerforceWorkspaceSpec workspaceSpec,
        string? firstUsePassword = null);
}
