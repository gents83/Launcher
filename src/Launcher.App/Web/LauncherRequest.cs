using System.Text.Json.Serialization;
using Launcher.App.Settings;

namespace Launcher.App.Web;

public sealed record LauncherRequest(
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("projectId")] string? ProjectId = null,
    [property: JsonPropertyName("actionId")] string? ActionId = null,
    [property: JsonPropertyName("settings")] TeaBoxSettingsRequest? Settings = null,
    [property: JsonPropertyName("perforceServer")] string? PerforceServer = null,
    [property: JsonPropertyName("perforceUserName")] string? PerforceUserName = null,
    [property: JsonPropertyName("perforceWorkspace")] string? PerforceWorkspace = null,
    [property: JsonPropertyName("perforceWorkspaceNameSuggestion")] string? PerforceWorkspaceNameSuggestion = null,
    [property: JsonPropertyName("perforceWorkspaceRootOverride")] string? PerforceWorkspaceRootOverride = null,
    [property: JsonPropertyName("operationId")] string? OperationId = null)
{
    [JsonIgnore]
    public bool HasSettingsProperty { get; init; }

    [JsonIgnore]
    internal string? NativeWorkspaceSetupSessionId { get; init; }
}

public sealed record TeaBoxSettingsRequest(
    [property: JsonPropertyName("perforceServer")] string? PerforceServer = null,
    [property: JsonPropertyName("perforceUserName")] string? PerforceUserName = null,
    [property: JsonPropertyName("perforceWorkspace")] string? PerforceWorkspace = null,
    [property: JsonPropertyName("workspaceRoot")] string? WorkspaceRoot = null,
    [property: JsonPropertyName("projectFolderName")] string? ProjectFolderName = null,
    [property: JsonPropertyName("engineFolder")] string? EngineFolder = null,
    [property: JsonPropertyName("resolutions")] TeaBoxFieldResolutionRequest[]? Resolutions = null,
    [property: JsonPropertyName("passwordResolution")] TeaBoxPasswordResolution? PasswordResolution = null,
    [property: JsonPropertyName("newPassword")] string? NewPassword = null,
    [property: JsonPropertyName("workspaceView")] string? WorkspaceView = null);

public sealed record TeaBoxFieldResolutionRequest(
    [property: JsonPropertyName("field")] string? Field = null,
    [property: JsonPropertyName("source")] TeaBoxFieldSource? Source = null);
