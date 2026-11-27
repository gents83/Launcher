using System.ComponentModel;
using System.Text.Json;
using Launcher.App.Perforce;
using Launcher.App.Settings;
using Launcher.App.Web;
using Launcher.Core.Actions;
using Launcher.Core.Configuration;
using Launcher.Core.Processes;

namespace Launcher.App.Tests.Web;

public sealed class LauncherMessageRouterTests
{
    [Fact]
    public async Task Catalog_returns_serialized_actions_without_local_launch_details()
    {
        using var directory = new TemporaryDirectory();
        var configuration = CreateConfiguration(directory.Path, "Project Alpha");
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(configuration, processLauncher);

        var response = await router.HandleAsync(new LauncherRequest("catalog-1", "catalog"));

        Assert.True(response.Success);
        Assert.Equal("catalog-1", response.RequestId);
        var payload = GetPayload(response);
        Assert.Equal("project-a", payload.GetProperty("defaultProjectId").GetString());
        Assert.Equal("dark", payload.GetProperty("theme").GetString());
        var project = Assert.Single(payload.GetProperty("projects").EnumerateArray());
        Assert.Equal("Project Alpha", project.GetProperty("name").GetString());
        var action = Assert.Single(project.GetProperty("actions").EnumerateArray());
        Assert.Equal("button:editor", action.GetProperty("id").GetString());
        Assert.Equal("Open Editor", action.GetProperty("name").GetString());
        Assert.DoesNotContain(directory.Path, payload.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("executable", payload.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("arguments", payload.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, processLauncher.LaunchCalls);
    }

    [Fact]
    public async Task Catalog_includes_theme_colors_and_configured_art_urls_without_local_paths()
    {
        using var directory = new TemporaryDirectory();
        var backgroundPath = Path.Combine(directory.Path, "background.png");
        var localIconPath = Path.Combine(directory.Path, "local-icon.webp");
        File.WriteAllBytes(backgroundPath, [0x01, 0x02, 0x03]);
        File.WriteAllBytes(localIconPath, [0x04, 0x05, 0x06]);
        var configuration = new LauncherConfiguration
        {
            DefaultProjectId = "project-a",
            Theme = "light",
            ThemeColors = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
            {
                ["dark"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["canvas"] = "#101010" },
                ["light"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["canvas"] = "#fefefe" }
            },
            Projects =
            [
                new ProjectConfig
                {
                    Id = "project-a",
                    Name = "Project Alpha",
                    ConfigPath = Path.Combine(directory.Path, "project-a.json"),
                    ConfigDirectory = directory.Path,
                    Root = directory.Path,
                    BackgroundImage = backgroundPath,
                    Buttons =
                    [
                        new ProjectButtonConfig
                        {
                            Id = "editor",
                            Label = "Open Editor",
                            Icon = "https://cdn.example.test/editor.webp?fit=cover&v=7"
                        },
                        new ProjectButtonConfig
                        {
                            Id = "local",
                            Label = "Local Tool",
                            Icon = localIconPath
                        }
                    ]
                }
            ]
        };
        var router = CreateRouter(configuration, new RecordingProcessLauncher());

        var response = await router.HandleAsync(new LauncherRequest("catalog-art", "catalog"));

        Assert.True(response.Success);
        var payload = GetPayload(response);
        Assert.Equal("#101010", payload.GetProperty("themeColors").GetProperty("dark").GetProperty("canvas").GetString());
        Assert.Equal("#fefefe", payload.GetProperty("themeColors").GetProperty("light").GetProperty("canvas").GetString());
        var project = Assert.Single(payload.GetProperty("projects").EnumerateArray());
        var hostName = LauncherHostOrigin.CreateArtworkHost(typeof(LauncherMessageRouter).Assembly.GetName().Version!);
        Assert.Equal(
            $"https://{hostName}/artwork?projectId=project-a&kind=background",
            project.GetProperty("backgroundImageUrl").GetString());
        var actions = project.GetProperty("actions").EnumerateArray().ToArray();
        Assert.Equal("https://cdn.example.test/editor.webp?fit=cover&v=7", actions[0].GetProperty("artworkUrl").GetString());
        Assert.Equal(
            $"https://{hostName}/artwork?projectId=project-a&kind=action&actionId=button%3Alocal",
            actions[1].GetProperty("artworkUrl").GetString());
        Assert.DoesNotContain(directory.Path, payload.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Workspace_connections_returns_only_safe_native_connection_fields()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections =
            [
                new TeaBoxPerforceConnectionProfile(
                    "Project A",
                    "p4.example:1666",
                    "dev-user")
            ]
        };
        var configuration = CreateConfiguration(
            directory.Path,
            includeTeaBox: true,
            perforceServer: "p4.example:1666",
            perforceWorkspaceRoot: @"D:\project-root",
            perforceView: "//depot/... //{Workspace}/...");
        var router = CreateRouter(configuration, new RecordingProcessLauncher(), settingsStore: store);

        var response = await router.HandleMessageAsync(
            "{\"requestId\":\"workspace-connections\",\"type\":\"teabox-workspace-connections\",\"projectId\":\"project-a\"}");

        Assert.True(response.Success, response.Error);
        var payload = GetPayload(response);
        Assert.Equal("Project A", payload.GetProperty("projectName").GetString());
        Assert.Equal("p4.example:1666", payload.GetProperty("defaultServer").GetString());
        Assert.Equal("dev-user", payload.GetProperty("defaultUserName").GetString());
        Assert.Equal("dev_workspace", payload.GetProperty("defaultWorkspace").GetString());
        Assert.Equal(@"D:\project-root", payload.GetProperty("defaultWorkspaceRoot").GetString());
        Assert.Equal("//depot/... //{Workspace}/...", payload.GetProperty("defaultView").GetString());
        var connections = payload.GetProperty("connections").EnumerateArray().ToArray();
        var connection = Assert.Single(connections);
        Assert.Equal("Project A", connection.GetProperty("displayName").GetString());
        Assert.Equal("p4.example:1666", connection.GetProperty("server").GetString());
        Assert.Equal("dev-user", connection.GetProperty("userName").GetString());
        Assert.False(connection.TryGetProperty("workspace", out _));
        Assert.DoesNotContain("password", GetPayload(response).GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, store.LoadCalls);
    }

    [Fact]
    public async Task Workspace_connections_does_not_pick_a_connection_when_native_fields_conflict()
    {
        using var directory = new TemporaryDirectory();
        var snapshot = CreateSettingsSnapshot() with
        {
            PerforceServer = new TeaBoxFieldValue("p4.current:1666", "p4.branch:1666", "p4.options:1666"),
            PerforceUserName = new TeaBoxFieldValue("fixture-user", "branch-user", "options-user")
        };
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = snapshot,
            PerforceConnections =
            [
                new TeaBoxPerforceConnectionProfile("Branch", "p4.branch:1666", "branch-user"),
                new TeaBoxPerforceConnectionProfile("Project options", "p4.options:1666", "options-user")
            ]
        };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true, perforceServer: "p4.config:1666"),
            new RecordingProcessLauncher(),
            settingsStore: store);

        var response = await router.HandleMessageAsync(
            "{\"requestId\":\"workspace-connections-conflict\",\"type\":\"teabox-workspace-connections\",\"projectId\":\"project-a\"}");

        Assert.True(response.Success, response.Error);
        var payload = GetPayload(response);
        Assert.True(payload.GetProperty("connectionConflict").GetBoolean());
        Assert.Null(payload.GetProperty("defaultServer").GetString());
        Assert.Null(payload.GetProperty("defaultUserName").GetString());
        Assert.Null(payload.GetProperty("defaultWorkspace").GetString());
    }

    [Fact]
    public async Task Workspace_list_queries_only_a_saved_connection_without_client_context()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections =
            [new TeaBoxPerforceConnectionProfile("Project A", "p4.example:1666", "fixture-user")]
        };
        var catalog = new RecordingPerforceWorkspaceCatalog
        {
            Workspaces = [new PerforceWorkspaceEntry("fixture-client", "fixture-user", @"D:\\workspace")]
        };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            workspaceCatalog: catalog);

        var response = await router.HandleMessageAsync(
            "{\"requestId\":\"workspace-list\",\"type\":\"teabox-workspace-list\",\"projectId\":\"project-a\",\"perforceServer\":\"p4.example:1666\",\"perforceUserName\":\"fixture-user\"}");

        Assert.True(response.Success, response.Error);
        var workspace = Assert.Single(GetPayload(response).GetProperty("workspaces").EnumerateArray());
        Assert.Equal("fixture-client", workspace.GetProperty("client").GetString());
        Assert.Equal("fixture-user", catalog.LastUser);
        Assert.Equal("p4.example:1666", catalog.LastServer);
        Assert.Equal(1, catalog.ListCalls);
        Assert.DoesNotContain("password", GetPayload(response).GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Workspace_list_rejects_a_connection_not_saved_in_native_teabox_settings()
    {
        using var directory = new TemporaryDirectory();
        var catalog = new RecordingPerforceWorkspaceCatalog();
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: new RecordingTeaBoxProjectSettingsStore(),
            workspaceCatalog: catalog);

        var response = await router.HandleMessageAsync(
            "{\"requestId\":\"workspace-list-unknown\",\"type\":\"teabox-workspace-list\",\"projectId\":\"project-a\",\"perforceServer\":\"p4.attacker:1666\",\"perforceUserName\":\"other-user\"}");

        Assert.False(response.Success);
        Assert.Equal(0, catalog.ListCalls);
    }

    [Fact]
    public async Task Workspace_read_returns_the_live_client_spec_without_secrets()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections =
            [new TeaBoxPerforceConnectionProfile("Project A", "p4.example:1666", "fixture-user")]
        };
        var catalog = new RecordingPerforceWorkspaceCatalog
        {
            WorkspaceSpec = new PerforceWorkspaceSpec(
                "fixture-client", "fixture-user", @"D:\\workspace", "//depot/main/... //{Workspace}/...")
        };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            workspaceCatalog: catalog);

        var response = await router.HandleMessageAsync(
            "{\"requestId\":\"workspace-spec\",\"type\":\"teabox-workspace-read\",\"projectId\":\"project-a\",\"perforceServer\":\"p4.example:1666\",\"perforceUserName\":\"fixture-user\",\"perforceWorkspace\":\"fixture-client\"}");

        Assert.True(response.Success, response.Error);
        Assert.Equal("fixture-client", GetPayload(response).GetProperty("client").GetString());
        Assert.Equal("//depot/main/... //{Workspace}/...", GetPayload(response).GetProperty("view").GetString());
        Assert.Equal("fixture-client", catalog.LastWorkspace);
        Assert.DoesNotContain("password", GetPayload(response).GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Latest_synced_change_returns_the_saved_workspace_have_change_without_passwords()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", "p4.example:1666", "dev-user")]
        };
        var catalog = new RecordingPerforceWorkspaceCatalog { LatestSyncedChange = 432198 };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            workspaceCatalog: catalog);

        var response = await router.HandleAsync(
            new LauncherRequest("latest-sync", "perforce-latest-synced-change", "project-a"));

        Assert.True(response.Success, response.Error);
        Assert.Equal(432198L, GetPayload(response).GetProperty("changeNumber").GetInt64());
        Assert.Equal("dev_workspace", catalog.LastWorkspace);
        Assert.Equal(1, catalog.LatestSyncedChangeCalls);
        Assert.Equal(0, store.PerforceCredentialsLoadCalls);
        Assert.DoesNotContain("password", GetPayload(response).GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Latest_synced_change_returns_null_when_workspace_is_missing()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateSettingsSnapshot() with
            {
                PerforceWorkspace = new TeaBoxFieldValue(null, null, null)
            },
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", "p4.example:1666", "dev-user")]
        };
        var catalog = new RecordingPerforceWorkspaceCatalog { LatestSyncedChange = 432198 };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            workspaceCatalog: catalog);

        var response = await router.HandleAsync(
            new LauncherRequest("latest-sync-none", "perforce-latest-synced-change", "project-a"));

        Assert.True(response.Success, response.Error);
        Assert.Equal(JsonValueKind.Null, GetPayload(response).GetProperty("changeNumber").ValueKind);
        Assert.Equal(0, catalog.LatestSyncedChangeCalls);
    }

    [Fact]
    public async Task Workspace_setup_open_request_returns_a_native_window_signal_for_the_selected_project()
    {
        using var directory = new TemporaryDirectory();
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher());

        var response = await router.HandleAsync(
            new LauncherRequest("workspace-window", "teabox-workspace-setup-open", "project-a"));

        Assert.True(response.Success, response.Error);
        Assert.Equal("project-a", GetPayload(response).GetProperty("projectId").GetString());
        Assert.True(GetPayload(response).GetProperty("showWorkspaceSetupWindow").GetBoolean());
    }

    [Fact]
    public async Task Workspace_setup_window_is_not_offered_for_stream_projects()
    {
        using var directory = new TemporaryDirectory();
        var router = CreateRouter(
            CreateConfiguration(
                directory.Path,
                includeTeaBox: true,
                perforceStream: "//depot/Hurricane/main"),
            new RecordingProcessLauncher());

        var response = await router.HandleAsync(
            new LauncherRequest("workspace-window-stream", "teabox-workspace-setup-open", "project-a"));

        Assert.False(response.Success);
        Assert.Contains("stream", response.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Workspace_open_p4v_uses_selected_connection_without_a_workspace_for_creation()
    {
        using var directory = new TemporaryDirectory();
        var server = "p4.example:1666";
        var user = "fixture-user";
        var teaBoxExecutable = Path.Combine(directory.Path, "teabox.exe");
        File.WriteAllBytes(teaBoxExecutable, []);
        var configuration = new LauncherConfiguration
        {
            DefaultProjectId = "project-a",
            Theme = "dark",
            Projects =
            [
                new ProjectConfig
                {
                    Id = "project-a",
                    Name = "Project A",
                    ConfigPath = Path.Combine(directory.Path, "project-a.json"),
                    ConfigDirectory = directory.Path,
                    Root = directory.Path,
                    TeaBox = new TeaBoxConfig
                    {
                        Executable = teaBoxExecutable,
                        PlaylistDirectory = Path.Combine(directory.Path, "playlists"),
                        PlaylistPrefix = string.Empty
                    },
                    Buttons =
                    [
                        new ProjectButtonConfig
                        {
                            Id = "open-perforce",
                            Label = "Open P4V",
                            Executable = "C:\\Program Files\\Perforce\\p4v.exe",
                            Arguments = ["-p", "{PerforceServer}", "-u", "{PerforceUserName}", "-c", "{PerforceWorkspace}"],
                            WorkingDirectory = directory.Path
                        }
                    ]
                }
            ]
        };
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, user)]
        };
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(configuration, processLauncher, settingsStore: store);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-open-new",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user));

        Assert.True(response.Success, response.Error);
        Assert.Equal(["-p", server, "-u", user], processLauncher.LastPlan!.Arguments);
        Assert.DoesNotContain("-c", processLauncher.LastPlan.Arguments);
    }

    [Fact]
    public async Task Workspace_open_p4v_supplies_connection_arguments_when_project_action_has_none()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example:1666";
        const string user = "fixture-user";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, user)]
        };
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path, Array.Empty<string>()),
            processLauncher,
            settingsStore: store);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-open-empty-arguments",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user));

        Assert.True(response.Success, response.Error);
        Assert.Equal(["-p", server, "-u", user], processLauncher.LastPlan!.Arguments);
    }

    [Fact]
    public async Task Launch_p4v_uses_the_session_selected_saved_connection_without_a_workspace()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "playlists"));
        const string savedServer = "p4.saved:1666";
        const string savedUser = "saved-user";
        const string selectedServer = "p4.selected:1936";
        const string selectedUser = "selected-user";
        var snapshot = CreateSettingsSnapshot() with
        {
            PerforceServer = new TeaBoxFieldValue(savedServer, null, null),
            PerforceUserName = new TeaBoxFieldValue(savedUser, null, null),
            PerforceWorkspace = new TeaBoxFieldValue(null, null, null)
        };
        var settingsStore = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = snapshot,
            PerforceConnections =
            [
                new TeaBoxPerforceConnectionProfile("Saved", savedServer, savedUser),
                new TeaBoxPerforceConnectionProfile("Selected", selectedServer, selectedUser)
            ]
        };
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(
            CreatePerforceConfiguration(
                directory.Path,
                ["-p", "{PerforceServer}", "-u", "{PerforceUserName}"]),
            processLauncher,
            settingsStore: settingsStore);

        var selectionResponse = await router.HandleAsync(new LauncherRequest(
            "select-connection",
            "teabox-workspace-connection-select",
            "project-a",
            PerforceServer: selectedServer,
            PerforceUserName: selectedUser));
        var launchResponse = await router.HandleAsync(
            new LauncherRequest("launch-selected-p4v", "launch", "project-a", "button:open-perforce"));

        Assert.True(selectionResponse.Success, selectionResponse.Error);
        Assert.True(launchResponse.Success, launchResponse.Error);
        Assert.Equal(["-p", selectedServer, "-u", selectedUser], processLauncher.LastPlan!.Arguments);
        Assert.Equal(0, settingsStore.SaveCalls);
    }

    [Fact]
    public async Task Launch_p4v_with_empty_arguments_uses_the_session_selected_connection()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "playlists"));
        const string server = "p4.selected:1936";
        const string user = "selected-user";
        var settingsStore = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Selected", server, user)]
        };
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path, Array.Empty<string>()),
            processLauncher,
            settingsStore: settingsStore);

        var selectionResponse = await router.HandleAsync(new LauncherRequest(
            "select-empty-args-connection",
            "teabox-workspace-connection-select",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user));
        var launchResponse = await router.HandleAsync(
            new LauncherRequest("launch-empty-args-p4v", "launch", "project-a", "button:open-perforce"));

        Assert.True(selectionResponse.Success, selectionResponse.Error);
        Assert.True(launchResponse.Success, launchResponse.Error);
        Assert.Equal(["-p", server, "-u", user], processLauncher.LastPlan!.Arguments);
    }

    [Fact]
    public async Task Workspace_open_p4v_opens_create_form_with_suggested_name_and_root()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example:1666";
        const string user = "fixture-user";
        const string rootTemplate = @"D:\p4ws\{Workspace}";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, user)]
        };
        var processLauncher = new RecordingProcessLauncher();
        var formAutomation = new RecordingP4vWorkspaceFormAutomation();
        var router = CreateRouter(
            CreatePerforceConfiguration(
                directory.Path,
                perforceWorkspaceRoot: rootTemplate,
                perforceView: "//depot/... //{Workspace}/..."),
            processLauncher,
            settingsStore: store,
            p4vWorkspaceFormAutomation: formAutomation,
            testMode: false);

        var expectedName = PerforceWorkspaceDefaults.CreateSuggestedWorkspaceName(
            user, Environment.MachineName, "Project A") + "_2";
        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-open-create-form",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user,
            PerforceWorkspaceNameSuggestion: expectedName));

        Assert.True(response.Success, response.Error);
        var formRequest = Assert.Single(formAutomation.Requests);
        Assert.Equal(123, formRequest.ProcessId);
        Assert.Equal(server, formRequest.PerforceServer);
        Assert.Equal(user, formRequest.PerforceUserName);
        Assert.Equal(P4vWorkspaceFormAction.Create, formRequest.Action);
        Assert.Equal(expectedName, formRequest.WorkspaceName);
        Assert.Equal(
            PerforceWorkspaceDefaults.ResolveSuggestedWorkspaceRoot(rootTemplate, expectedName),
            formRequest.WorkspaceRoot);
    }

    [Fact]
    public async Task Workspace_open_p4v_uses_selected_client_for_edit()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example:1666";
        const string user = "fixture-user";
        const string workspace = "fixture-client";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, user)]
        };
        var catalog = new RecordingPerforceWorkspaceCatalog
        {
            WorkspaceSpec = new PerforceWorkspaceSpec(
                workspace, user, Path.Combine(directory.Path, "workspace"), "//depot/... //{Workspace}/...")
        };
        var processLauncher = new RecordingProcessLauncher();
        var formAutomation = new RecordingP4vWorkspaceFormAutomation();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path),
            processLauncher,
            settingsStore: store,
            workspaceCatalog: catalog,
            testMode: false,
            p4vWorkspaceFormAutomation: formAutomation);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-open-existing",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user,
            PerforceWorkspace: workspace));

        Assert.True(response.Success, response.Error);
        Assert.Equal(1, catalog.ReadCalls);
        Assert.Equal(workspace, catalog.LastWorkspace);
        Assert.Equal(["-p", server, "-u", user], processLauncher.LastPlan!.Arguments);
        Assert.DoesNotContain("-c", processLauncher.LastPlan.Arguments);
        var formRequest = Assert.Single(formAutomation.Requests);
        Assert.Equal(server, formRequest.PerforceServer);
        Assert.Equal(user, formRequest.PerforceUserName);
        Assert.Equal(P4vWorkspaceFormAction.Edit, formRequest.Action);
        Assert.Equal(workspace, formRequest.WorkspaceName);
        Assert.Null(formRequest.WorkspaceRoot);
    }

    [Fact]
    public async Task Workspace_open_p4v_reports_safe_process_start_failure()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example:1666";
        const string user = "fixture-user";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, user)]
        };
        var processLauncher = new RecordingProcessLauncher { LaunchException = new Win32Exception(2) };
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path),
            processLauncher,
            settingsStore: store);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-open-process-failure",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user));

        Assert.False(response.Success);
        Assert.Contains("P4V", response.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not found", response.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fixture-secret", response.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Workspace_import_rejects_stream_projects_before_writing_native_settings()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example:1666";
        const string user = "fixture-user";
        const string workspace = "fixture-client";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, user)],
            PerforceCredentials = new TeaBoxPerforceCredentials(
                server, user, workspace, "fixture-secret", Path.Combine(directory.Path, "workspace"))
        };
        var catalog = new RecordingPerforceWorkspaceCatalog
        {
            WorkspaceSpec = new PerforceWorkspaceSpec(
                workspace, user, Path.Combine(directory.Path, "workspace"), "//depot/main/... //{Workspace}/...")
        };
        var provisioner = new RecordingPerforceWorkspaceProvisioner();
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true, perforceStream: "//depot/Hurricane/main"),
            new RecordingProcessLauncher(),
            settingsStore: store,
            workspaceProvisioner: provisioner,
            workspaceCatalog: catalog,
            launcherRoot: Path.Combine(directory.Path, "Launcher"),
            testMode: false);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-import-stream",
            "teabox-workspace-import",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user,
            PerforceWorkspace: workspace));

        Assert.False(response.Success);
        Assert.Equal(0, catalog.ReadCalls);
        Assert.Equal(0, store.ImportCalls);
        Assert.Equal(0, provisioner.RecordImportedCalls);
    }

    [Fact]
    public async Task Workspace_import_requeries_and_applies_the_live_client_spec_explicitly()
    {
        using var directory = new TemporaryDirectory();
        var server = "p4.example:1666";
        var user = "fixture-user";
        var client = "fixture-client";
        var workspaceRoot = Path.Combine(directory.Path, "p4-workspace");
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, user)],
            PerforceCredentials = new TeaBoxPerforceCredentials(
                server, user, client, "fixture-secret", workspaceRoot)
        };
        var catalog = new RecordingPerforceWorkspaceCatalog
        {
            WorkspaceSpec = new PerforceWorkspaceSpec(
                client, user, workspaceRoot, "//depot/imported/... //{Workspace}/...")
        };
        var workspaceProvisioner = new RecordingPerforceWorkspaceProvisioner();
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            workspaceProvisioner: workspaceProvisioner,
            workspaceCatalog: catalog,
            launcherRoot: Path.Combine(directory.Path, "Launcher"),
            testMode: false);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-import",
            "teabox-workspace-import",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user,
            PerforceWorkspace: client));

        Assert.True(response.Success, response.Error);
        Assert.Equal(1, catalog.ReadCalls);
        Assert.Equal(1, store.ImportCalls);
        Assert.Equal(1, workspaceProvisioner.RecordImportedCalls);
        Assert.Equal("//depot/imported/... //{Workspace}/...", store.ImportedWorkspaceSpec!.View);
        Assert.Equal(1, workspaceProvisioner.Calls);
        Assert.Equal("//depot/imported/... //{Workspace}/...", workspaceProvisioner.WorkspaceView);
        Assert.DoesNotContain("fixture-secret", GetPayload(response).GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Workspace_import_rejects_a_client_that_became_unusable_before_writing_native_settings()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example:1666";
        const string user = "fixture-user";
        const string workspace = "fixture-client";
        var workspaceRoot = Path.Combine(directory.Path, "workspace");
        Directory.CreateDirectory(workspaceRoot);
        var clientSpec = $"Client: {workspace}\nOwner: {user}\nHost: remote-{Environment.MachineName}\nRoot: \"{workspaceRoot}\"\nView:\n\t//depot/main/... //{workspace}/...\n";
        var catalog = new PerforceWorkspaceCatalog(new FixedPerforceCommandRunner(clientSpec));
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, user)]
        };
        var provisioner = new RecordingPerforceWorkspaceProvisioner();
        var launcherRoot = Path.Combine(directory.Path, "launcher-install");
        Directory.CreateDirectory(launcherRoot);
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            workspaceProvisioner: provisioner,
            workspaceCatalog: catalog,
            launcherRoot: launcherRoot,
            testMode: false);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-import-host-changed",
            "teabox-workspace-import",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user,
            PerforceWorkspace: workspace));

        Assert.False(response.Success);
        Assert.Equal(0, store.ImportCalls);
        Assert.Equal(0, store.SaveCalls);
        Assert.Equal(0, provisioner.RecordImportedCalls);
    }

    [Fact]
    public async Task TeaBox_settings_load_resolves_a_trusted_project_and_returns_only_its_snapshot()
    {
        using var directory = new TemporaryDirectory();
        var configuration = CreateConfiguration(directory.Path, includeTeaBox: true);
        var store = new RecordingTeaBoxProjectSettingsStore();
        var router = CreateRouter(configuration, new RecordingProcessLauncher(), settingsStore: store);

        var response = await router.HandleMessageAsync(
            "{\"requestId\":\"settings-1\",\"type\":\"teabox-settings-load\",\"projectId\":\"project-a\"}");

        Assert.True(response.Success, response.Error);
        Assert.Equal("settings-1", response.RequestId);
        Assert.Equal(1, store.LoadCalls);
        Assert.Same(configuration.Projects[0], store.LoadedProject);
        Assert.Equal("Project A", GetPayload(response).GetProperty("projectName").GetString());
        Assert.Equal("saved", GetPayload(response).GetProperty("passwordState").GetString());
        Assert.DoesNotContain("stored-password-bytes", GetPayload(response).GetRawText(), StringComparison.Ordinal);
        Assert.False(GetPayload(response).TryGetProperty("password", out _));
    }

    [Fact]
    public async Task TeaBox_settings_load_prefers_the_saved_client_view_over_the_project_default()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore();
        var workspaceProvisioner = new RecordingPerforceWorkspaceProvisioner
        {
            SavedView = "//custom/depot/... //{Workspace}/..."
        };
        var router = CreateRouter(
            CreateConfiguration(
                directory.Path,
                includeTeaBox: true,
                perforceView: "//rnd/proto/unreal/... //{Workspace}/..."),
            new RecordingProcessLauncher(),
            settingsStore: store,
            workspaceProvisioner: workspaceProvisioner);

        var response = await router.HandleMessageAsync(
            "{\"requestId\":\"settings-view\",\"type\":\"teabox-settings-load\",\"projectId\":\"project-a\"}");

        Assert.True(response.Success, response.Error);
        Assert.Equal("//custom/depot/... //{Workspace}/...", GetPayload(response).GetProperty("perforceView").GetString());
    }

    [Fact]
    public async Task TeaBox_settings_catalog_disables_invalid_missing_and_unresolved_projects()
    {
        using var directory = new TemporaryDirectory();
        var teaBoxExecutable = Path.Combine(directory.Path, "teabox.exe");
        var playlistDirectory = Path.Combine(directory.Path, "playlists");
        File.WriteAllBytes(teaBoxExecutable, []);
        Directory.CreateDirectory(playlistDirectory);
        var configuredProject = CreateProject(
            directory.Path,
            "configured",
            "Configured",
            executable: teaBoxExecutable);
        var configuration = new LauncherConfiguration
        {
            DefaultProjectId = "configured",
            Theme = "dark",
            Projects =
            [
                configuredProject,
                CreateProject(directory.Path, "invalid", "Invalid", error: "bad project config"),
                CreateProject(directory.Path, "missing", "Missing", includeTeaBox: false),
                CreateProject(directory.Path, "unresolved", "Unresolved", executable: "teabox.exe"),
                CreateProject(directory.Path, "first-run", "First Run", executable: "{WorkspaceRoot}/project/Game/Tools/TeaBox.com")
            ]
        };
        var router = CreateRouter(configuration, new RecordingProcessLauncher());

        var response = await router.HandleAsync(new LauncherRequest("catalog-settings", "catalog"));

        Assert.True(response.Success);
        var projects = GetPayload(response).GetProperty("projects").EnumerateArray().ToArray();
        Assert.True(projects[0].GetProperty("canConfigureTeaBox").GetBoolean());
        Assert.False(projects[1].GetProperty("canConfigureTeaBox").GetBoolean());
        Assert.False(projects[2].GetProperty("canConfigureTeaBox").GetBoolean());
        Assert.False(projects[3].GetProperty("canConfigureTeaBox").GetBoolean());
        Assert.True(projects[4].GetProperty("canConfigureTeaBox").GetBoolean());
    }

    [Fact]
    public async Task TeaBox_settings_save_maps_lower_camel_request_and_omits_secret_from_snapshot()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            SaveResult = CreateSettingsSnapshot("Refreshed Project")
        };
        var router = CreateRouter(CreateConfiguration(directory.Path, includeTeaBox: true), new RecordingProcessLauncher(), settingsStore: store);

        var response = await router.HandleMessageAsync(CreateSettingsSaveMessage(newPassword: "save-only-secret-731"));

        Assert.True(response.Success, response.Error);
        Assert.Equal(1, store.LoadCalls);
        Assert.Equal(1, store.SaveCalls);
        Assert.Same(store.LoadedProject, store.SavedProject);
        Assert.Equal("p4.example:1666", store.SavedRequest!.PerforceServer);
        Assert.Equal("dev-user", store.SavedRequest.PerforceUserName);
        Assert.Equal("dev_workspace", store.SavedRequest.PerforceWorkspace);
        Assert.Equal("D:\\p4", store.SavedRequest.WorkspaceRoot);
        Assert.Equal("project\\Game", store.SavedRequest.ProjectFolderName);
        Assert.Equal("Engine", store.SavedRequest.EngineFolder);
        Assert.Empty(store.SavedRequest.Resolutions);
        Assert.Equal(TeaBoxPasswordResolution.Replace, store.SavedRequest.PasswordResolution);
        Assert.Equal("save-only-secret-731", store.SavedRequest.NewPassword);
        var payload = GetPayload(response);
        Assert.Equal("Refreshed Project", payload.GetProperty("projectName").GetString());
        Assert.DoesNotContain("save-only-secret-731", payload.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("stored-password-bytes", payload.GetRawText(), StringComparison.Ordinal);
        Assert.False(payload.TryGetProperty("password", out _));
        Assert.False(payload.TryGetProperty("newPassword", out _));
    }

    [Fact]
    public async Task TeaBox_settings_save_provisions_a_classic_client_with_the_editable_view()
    {
        using var directory = new TemporaryDirectory();
        const string view = "//rnd/proto/unreal/... //{Workspace}/...";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            SaveResult = CreateSettingsSnapshot(),
            PerforceCredentials = new TeaBoxPerforceCredentials(
                "p4.example:1666",
                "dev-user",
                "dev_workspace",
                "native-secret",
                Path.Combine(directory.Path, "workspace"))
        };
        var workspaceProvisioner = new RecordingPerforceWorkspaceProvisioner();
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true, perforceView: view),
            new RecordingProcessLauncher(),
            settingsStore: store,
            workspaceProvisioner: workspaceProvisioner,
            launcherRoot: Path.Combine(directory.Path, "Launcher"),
            testMode: false);

        var response = await router.HandleMessageAsync(CreateSettingsSaveMessage(workspaceView: view));

        Assert.True(response.Success, response.Error);
        Assert.Equal(1, workspaceProvisioner.Calls);
        Assert.Equal(view, store.SavedRequest!.WorkspaceView);
        Assert.Equal(view, workspaceProvisioner.WorkspaceView);
        var payload = GetPayload(response);
        Assert.True(payload.GetProperty("workspaceProvisioningRequired").GetBoolean());
        Assert.True(payload.GetProperty("workspaceProvisioned").GetBoolean());
        Assert.DoesNotContain("native-secret", payload.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TeaBox_settings_save_provisions_a_configured_stream_using_native_credentials()
    {
        using var directory = new TemporaryDirectory();
        const string password = "native-workspace-secret";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            SaveResult = CreateSettingsSnapshot(),
            PerforceCredentials = new TeaBoxPerforceCredentials(
                "p4.example:1666",
                "dev-user",
                "dev_workspace",
                password,
                Path.Combine(directory.Path, "workspace"))
        };
        var workspaceProvisioner = new RecordingPerforceWorkspaceProvisioner();
        var launcherRoot = Path.Combine(directory.Path, "Launcher");
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true, perforceStream: "//depot/hurricane/main"),
            new RecordingProcessLauncher(),
            settingsStore: store,
            workspaceProvisioner: workspaceProvisioner,
            launcherRoot: launcherRoot,
            testMode: false);

        var response = await router.HandleMessageAsync(CreateSettingsSaveMessage());

        Assert.True(response.Success, response.Error);
        Assert.Equal(1, store.SaveCalls);
        Assert.Equal(1, store.PerforceCredentialsLoadCalls);
        Assert.Equal("project-a", workspaceProvisioner.Project!.Id);
        Assert.Equal("//depot/hurricane/main", workspaceProvisioner.Project.PerforceStream);
        Assert.Equal(password, workspaceProvisioner.Credentials!.Password);
        Assert.Equal(Path.Combine(directory.Path, "workspace"), workspaceProvisioner.Credentials.WorkspaceRoot);
        Assert.Equal(launcherRoot, workspaceProvisioner.LauncherRoot);
        var payload = GetPayload(response);
        Assert.True(payload.GetProperty("workspaceProvisioningRequired").GetBoolean());
        Assert.True(payload.GetProperty("workspaceProvisioned").GetBoolean());
        Assert.DoesNotContain(password, payload.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TeaBox_settings_save_keeps_the_dialog_retryable_when_initial_workspace_sync_fails()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            SaveResult = CreateSettingsSnapshot(),
            PerforceCredentials = new TeaBoxPerforceCredentials(
                "p4.example:1666",
                "dev-user",
                "dev_workspace",
                "native-secret",
                Path.Combine(directory.Path, "workspace"))
        };
        var workspaceProvisioner = new RecordingPerforceWorkspaceProvisioner
        {
            Result = new PerforceWorkspaceProvisionResult(
                PerforceWorkspaceProvisionStatus.SyncPending,
                "The initial Perforce sync did not complete. Save again to retry.")
        };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true, perforceStream: "//depot/hurricane/main"),
            new RecordingProcessLauncher(),
            settingsStore: store,
            workspaceProvisioner: workspaceProvisioner,
            launcherRoot: Path.Combine(directory.Path, "Launcher"),
            testMode: false);

        var response = await router.HandleMessageAsync(CreateSettingsSaveMessage());

        Assert.True(response.Success, response.Error);
        Assert.Equal(1, store.SaveCalls);
        var payload = GetPayload(response);
        Assert.False(payload.GetProperty("workspaceProvisioned").GetBoolean());
        Assert.Contains("Save again to retry", payload.GetProperty("statusMessage").GetString());
        Assert.DoesNotContain("native-secret", payload.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TeaBox_settings_save_accepts_a_matching_conflict_resolution()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateSettingsSnapshot() with
            {
                PerforceServer = new TeaBoxFieldValue(null, "branch-server:1666", "options-server:1666")
            }
        };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store);

        var response = await router.HandleMessageAsync(CreateSettingsSaveMessage(
            perforceServer: "branch-server:1666",
            resolutions: "[{\"field\":\"PerforceServer\",\"source\":\"branch\"}]"));

        Assert.True(response.Success, response.Error);
        Assert.Equal(1, store.SaveCalls);
        var resolution = Assert.Single(store.SavedRequest!.Resolutions);
        Assert.Equal("PerforceServer", resolution.Field);
        Assert.Equal(TeaBoxFieldSource.Branch, resolution.Source);
    }

    [Fact]
    public async Task TeaBox_settings_reject_missing_and_unknown_project_ids_before_store_access()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore();
        var router = CreateRouter(CreateConfiguration(directory.Path, includeTeaBox: true), new RecordingProcessLauncher(), settingsStore: store);

        var missing = await router.HandleMessageAsync(
            "{\"requestId\":\"missing-project\",\"type\":\"teabox-settings-load\"}");
        var unknown = await router.HandleMessageAsync(
            "{\"requestId\":\"unknown-project\",\"type\":\"teabox-settings-load\",\"projectId\":\"not-loaded\"}");

        Assert.False(missing.Success);
        Assert.False(unknown.Success);
        Assert.Equal(0, store.LoadCalls);
        Assert.Equal(0, store.SaveCalls);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("missing")]
    [InlineData("relative")]
    public async Task TeaBox_settings_reject_invalid_or_unconfigured_project_before_store_access(string problem)
    {
        using var directory = new TemporaryDirectory();
        var project = problem switch
        {
            "error" => CreateProject(directory.Path, "project-a", "Project A", error: "invalid"),
            "missing" => CreateProject(directory.Path, "project-a", "Project A", includeTeaBox: false),
            _ => CreateProject(directory.Path, "project-a", "Project A", executable: "teabox.exe")
        };
        var configuration = new LauncherConfiguration
        {
            DefaultProjectId = project.Id,
            Theme = "dark",
            Projects = [project]
        };
        var store = new RecordingTeaBoxProjectSettingsStore();
        var router = CreateRouter(configuration, new RecordingProcessLauncher(), settingsStore: store);

        var load = await router.HandleMessageAsync(
            "{\"requestId\":\"invalid-load\",\"type\":\"teabox-settings-load\",\"projectId\":\"project-a\"}");
        var save = await router.HandleMessageAsync(CreateSettingsSaveMessage());

        Assert.False(load.Success);
        Assert.False(save.Success);
        Assert.Equal(0, store.LoadCalls);
        Assert.Equal(0, store.SaveCalls);
    }

    [Fact]
    public async Task TeaBox_settings_load_rejects_settings_fields_and_unknown_nested_properties()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore();
        var router = CreateRouter(CreateConfiguration(directory.Path, includeTeaBox: true), new RecordingProcessLauncher(), settingsStore: store);

        var loadWithSettings = await router.HandleMessageAsync(
            "{\"requestId\":\"load-with-settings\",\"type\":\"teabox-settings-load\",\"projectId\":\"project-a\",\"settings\":{}}");
        var loadWithNullSettings = await router.HandleMessageAsync(
            "{\"requestId\":\"load-with-null-settings\",\"type\":\"teabox-settings-load\",\"projectId\":\"project-a\",\"settings\":null}");
        var saveWithUnknownNestedField = await router.HandleMessageAsync(
            "{\"requestId\":\"unknown-nested\",\"type\":\"teabox-settings-save\",\"projectId\":\"project-a\",\"settings\":{\"perforceServer\":\"p4.example:1666\",\"untrustedPath\":\"C:\\\\secret\"}}");

        Assert.False(loadWithSettings.Success);
        Assert.False(loadWithNullSettings.Success);
        Assert.False(saveWithUnknownNestedField.Success);
        Assert.Equal(0, store.LoadCalls);
        Assert.Equal(0, store.SaveCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task TeaBox_settings_save_rejects_blank_engine_folder_before_store_access(string? engineFolder)
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore();
        var router = CreateRouter(CreateConfiguration(directory.Path, includeTeaBox: true), new RecordingProcessLauncher(), settingsStore: store);

        var response = await router.HandleMessageAsync(CreateSettingsSaveMessage(engineFolder: engineFolder));

        Assert.False(response.Success);
        Assert.Equal(0, store.LoadCalls);
        Assert.Equal(0, store.SaveCalls);
    }

    [Fact]
    public async Task TeaBox_settings_save_rejects_malformed_nested_request_before_store_access()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore();
        var router = CreateRouter(CreateConfiguration(directory.Path, includeTeaBox: true), new RecordingProcessLauncher(), settingsStore: store);

        var missingSettings = await router.HandleMessageAsync(
            "{\"requestId\":\"missing-settings\",\"type\":\"teabox-settings-save\",\"projectId\":\"project-a\"}");
        var incompleteSettings = await router.HandleMessageAsync(
            "{\"requestId\":\"incomplete-settings\",\"type\":\"teabox-settings-save\",\"projectId\":\"project-a\",\"settings\":{\"perforceServer\":\"p4.example:1666\"}}");
        var invalidEnum = await router.HandleMessageAsync(CreateSettingsSaveMessage(passwordResolution: "storePassword"));
        var passwordWithoutReplace = await router.HandleMessageAsync(
            CreateSettingsSaveMessage(passwordResolution: "keepCurrent", newPassword: "unexpected-secret"));

        Assert.False(missingSettings.Success);
        Assert.False(incompleteSettings.Success);
        Assert.False(invalidEnum.Success);
        Assert.False(passwordWithoutReplace.Success);
        Assert.Equal(0, store.LoadCalls);
        Assert.Equal(0, store.SaveCalls);
    }

    [Fact]
    public async Task TeaBox_settings_save_rejects_unresolved_or_mismatched_conflicts_before_save()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateSettingsSnapshot() with
            {
                PerforceServer = new TeaBoxFieldValue(null, "branch-server:1666", "options-server:1666")
            }
        };
        var router = CreateRouter(CreateConfiguration(directory.Path, includeTeaBox: true), new RecordingProcessLauncher(), settingsStore: store);

        var unresolved = await router.HandleMessageAsync(CreateSettingsSaveMessage());
        var mismatched = await router.HandleMessageAsync(CreateSettingsSaveMessage(
            perforceServer: "not-the-selected-source:1666",
            resolutions: "[{\"field\":\"PerforceServer\",\"source\":\"branch\"}]"));

        Assert.False(unresolved.Success);
        Assert.False(mismatched.Success);
        Assert.Equal(2, store.LoadCalls);
        Assert.Equal(0, store.SaveCalls);
    }

    [Fact]
    public async Task TeaBox_settings_store_exceptions_return_secret_free_errors()
    {
        using var directory = new TemporaryDirectory();
        var configuration = CreateConfiguration(directory.Path, includeTeaBox: true);
        var loadStore = new RecordingTeaBoxProjectSettingsStore
        {
            LoadException = new InvalidOperationException("protected-password-bytes must not escape")
        };
        var saveStore = new RecordingTeaBoxProjectSettingsStore
        {
            SaveException = new InvalidOperationException("replacement-password-bytes must not escape")
        };
        var loadRouter = CreateRouter(configuration, new RecordingProcessLauncher(), settingsStore: loadStore);
        var saveRouter = CreateRouter(configuration, new RecordingProcessLauncher(), settingsStore: saveStore);

        var load = await loadRouter.HandleMessageAsync(
            "{\"requestId\":\"load-failure\",\"type\":\"teabox-settings-load\",\"projectId\":\"project-a\"}");
        var save = await saveRouter.HandleMessageAsync(CreateSettingsSaveMessage());

        Assert.False(load.Success);
        Assert.False(save.Success);
        Assert.DoesNotContain("password-bytes", load.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("password-bytes", save.Error, StringComparison.Ordinal);
        Assert.True(load.Error!.Length < 80);
        Assert.True(save.Error!.Length < 80);
    }

    [Fact]
    public async Task Perforce_login_with_real_store_and_no_saved_credentials_returns_safe_failure()
    {
        using var directory = new TemporaryDirectory();
        var projectRoot = directory.Path;
        var teaBoxExecutablePath = Path.Combine(projectRoot, "teabox.exe");
        File.WriteAllText(Path.Combine(projectRoot, "Game.uproject"), "{}");
        File.WriteAllBytes(teaBoxExecutablePath, []);
        var projectPropertiesDirectory = Path.Combine(projectRoot, ".teabox", "DeployConfig");
        Directory.CreateDirectory(projectPropertiesDirectory);
        File.WriteAllText(
            Path.Combine(projectPropertiesDirectory, "TeaBoxProperties.xml"),
            "<TeaBoxProperties><Properties /></TeaBoxProperties>");
        var appDataRoot = Path.Combine(directory.Path, "app-data");
        var branchesDirectory = Path.Combine(appDataRoot, "Ubisoft", "TeaBox");
        Directory.CreateDirectory(branchesDirectory);
        File.WriteAllText(
            Path.Combine(branchesDirectory, "Branches.xml"),
            "<TeaBox><BranchOptions /></TeaBox>");

        var project = CreateProject(
            projectRoot,
            "project-a",
            "Project A",
            executable: teaBoxExecutablePath);
        var configuration = new LauncherConfiguration
        {
            DefaultProjectId = project.Id,
            Theme = "dark",
            Projects = [project]
        };
        var loginService = new RecordingPerforceLoginService();
        var router = new LauncherMessageRouter(
            configuration,
            new RecordingProcessLauncher(),
            testMode: true,
            reloadConfiguration: _ => Task.FromResult(configuration),
            teaBoxSettingsStore: new TeaBoxProjectSettingsStore(appDataRoot, new IdentityTeaBoxPasswordProtector()),
            perforceLoginService: loginService);

        var response = await router.HandleMessageAsync(
            "{\"requestId\":\"perforce-login-no-credentials\",\"type\":\"perforce-login\",\"projectId\":\"project-a\"}");

        Assert.True(response.Success, response.Error);
        Assert.Equal("perforce-login-no-credentials", response.RequestId);
        var payload = GetPayload(response);
        Assert.False(payload.GetProperty("succeeded").GetBoolean());
        var statusMessage = payload.GetProperty("statusMessage").GetString();
        Assert.Equal("Saved Perforce credentials are unavailable.", statusMessage);
        Assert.DoesNotContain(projectRoot, statusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", statusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, loginService.LoginCalls);
    }

    [Fact]
    public async Task Perforce_login_uses_saved_credentials_and_returns_only_the_safe_result()
    {
        using var directory = new TemporaryDirectory();
        var configuration = CreateConfiguration(directory.Path, includeTeaBox: true);
        var credentials = new TeaBoxPerforceCredentials(
            "p4.example:1666",
            "dev-user",
            "dev_workspace",
            "perforce-password-secret");
        var store = new RecordingTeaBoxProjectSettingsStore { PerforceCredentials = credentials };
        var loginService = new RecordingPerforceLoginService
        {
            Result = new PerforceLoginResult(true, "Perforce login succeeded.")
        };
        var router = CreateRouter(
            configuration,
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService);
        using var cancellationSource = new CancellationTokenSource();

        var response = await router.HandleAsync(
            new LauncherRequest("perforce-login-1", "perforce-login", "project-a"),
            cancellationSource.Token);

        Assert.True(response.Success, response.Error);
        Assert.Equal("perforce-login-1", response.RequestId);
        Assert.Equal(1, store.PerforceCredentialsLoadCalls);
        Assert.Same(configuration.Projects[0], store.PerforceCredentialsProject);
        Assert.Same(credentials, loginService.LastCredentials);
        Assert.Equal(cancellationSource.Token, loginService.LastCancellationToken);
        var payload = GetPayload(response);
        Assert.True(payload.GetProperty("succeeded").GetBoolean());
        Assert.Equal("Perforce login succeeded.", payload.GetProperty("statusMessage").GetString());
        Assert.Equal(
            new[] { "succeeded", "statusMessage" },
            payload.EnumerateObject().Select(property => property.Name).ToArray());

        var serializedResponse = JsonSerializer.Serialize(response);
        Assert.DoesNotContain(credentials.Password, serializedResponse, StringComparison.Ordinal);
        Assert.DoesNotContain("password", serializedResponse, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("raw-cli-output", serializedResponse, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Perforce_login_rejects_bridge_data_other_than_the_project_id()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceCredentials = new TeaBoxPerforceCredentials("server", "user", "workspace", "saved-secret")
        };
        var loginService = new RecordingPerforceLoginService
        {
            Result = new PerforceLoginResult(true, "Perforce login succeeded.")
        };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService);

        var withActionId = await router.HandleMessageAsync(
            "{\"requestId\":\"perforce-extra-action\",\"type\":\"perforce-login\",\"projectId\":\"project-a\",\"actionId\":\"button:editor\"}");
        var withSettings = await router.HandleMessageAsync(
            "{\"requestId\":\"perforce-extra-settings\",\"type\":\"perforce-login\",\"projectId\":\"project-a\",\"settings\":{\"newPassword\":\"bridge-password-secret\"}}");

        Assert.False(withActionId.Success);
        Assert.False(withSettings.Success);
        Assert.DoesNotContain("bridge-password-secret", JsonSerializer.Serialize(withSettings), StringComparison.Ordinal);
        Assert.Equal(0, store.PerforceCredentialsLoadCalls);
        Assert.Equal(0, loginService.LoginCalls);
    }

    [Theory]
    [InlineData("missing-project-id")]
    [InlineData("unknown-project")]
    [InlineData("invalid-project")]
    [InlineData("unsupported-project")]
    public async Task Perforce_login_returns_a_safe_failure_for_unavailable_projects(string problem)
    {
        using var directory = new TemporaryDirectory();
        var project = problem switch
        {
            "invalid-project" => CreateProject(directory.Path, "project-a", "Project A", error: "invalid"),
            "unsupported-project" => CreateProject(directory.Path, "project-a", "Project A", includeTeaBox: false),
            _ => CreateProject(directory.Path, "project-a", "Project A")
        };
        var configuration = new LauncherConfiguration
        {
            DefaultProjectId = "project-a",
            Theme = "dark",
            Projects = [project]
        };
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceCredentials = new TeaBoxPerforceCredentials("server", "user", "workspace", "secret")
        };
        var loginService = new RecordingPerforceLoginService();
        var router = CreateRouter(
            configuration,
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService);
        var projectId = problem switch
        {
            "missing-project-id" => null,
            "unknown-project" => "not-loaded",
            _ => "project-a"
        };

        var response = await router.HandleAsync(
            new LauncherRequest("perforce-login-invalid", "perforce-login", projectId));

        Assert.True(response.Success, response.Error);
        var payload = GetPayload(response);
        Assert.False(payload.GetProperty("succeeded").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("statusMessage").GetString()));
        Assert.Equal(0, store.PerforceCredentialsLoadCalls);
        Assert.Equal(0, loginService.LoginCalls);
    }

    [Fact]
    public async Task Perforce_login_credential_errors_return_safe_unsuccessful_results()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceCredentialsLoadException = new InvalidOperationException(
                "saved-password-secret and raw-cli-output")
        };
        var loginService = new RecordingPerforceLoginService();
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService);

        var response = await router.HandleAsync(
            new LauncherRequest("perforce-login-credentials", "perforce-login", "project-a"));

        Assert.True(response.Success, response.Error);
        var payload = GetPayload(response);
        Assert.False(payload.GetProperty("succeeded").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("statusMessage").GetString()));
        Assert.DoesNotContain("saved-password-secret", payload.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("raw-cli-output", payload.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1, store.PerforceCredentialsLoadCalls);
        Assert.Equal(0, loginService.LoginCalls);
    }

    [Fact]
    public async Task Perforce_login_process_errors_return_safe_unsuccessful_results()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceCredentials = new TeaBoxPerforceCredentials("server", "user", "workspace", "secret")
        };
        var loginService = new RecordingPerforceLoginService
        {
            LoginException = new InvalidOperationException("raw-cli-output and password-secret")
        };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService);

        var response = await router.HandleAsync(
            new LauncherRequest("perforce-login-process", "perforce-login", "project-a"));

        Assert.True(response.Success, response.Error);
        var payload = GetPayload(response);
        Assert.False(payload.GetProperty("succeeded").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("statusMessage").GetString()));
        Assert.DoesNotContain("raw-cli-output", payload.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("password-secret", payload.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pending_Perforce_login_does_not_block_launch_requests()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllBytes(Path.Combine(directory.Path, "teabox.exe"), []);
        Directory.CreateDirectory(Path.Combine(directory.Path, "playlists"));
        var loginService = new RecordingPerforceLoginService { BlockLogin = true };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: new RecordingTeaBoxProjectSettingsStore
            {
                PerforceCredentials = new TeaBoxPerforceCredentials("server", "user", "workspace", "secret")
            },
            perforceLoginService: loginService);
        var loginTask = router.HandleAsync(
            new LauncherRequest("perforce-login-pending", "perforce-login", "project-a"));
        await loginService.LoginStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        try
        {
            var launchResponse = await router.HandleAsync(
                    new LauncherRequest("launch-during-login", "launch", "project-a", "button:editor"))
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(launchResponse.Success, launchResponse.Error);
            Assert.False(loginTask.IsCompleted);
        }
        finally
        {
            loginService.CompleteBlockedLogin();
        }

        Assert.True((await loginTask).Success);
    }

    [Fact]
    public async Task Launch_resolves_only_the_requested_project_and_action_ids()
    {
        using var directory = new TemporaryDirectory();
        var configuration = CreateConfiguration(directory.Path);
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(configuration, processLauncher);

        var response = await router.HandleAsync(
            new LauncherRequest("launch-1", "launch", "project-a", "button:editor"));

        Assert.True(response.Success);
        Assert.Equal("launch-1", response.RequestId);
        Assert.Equal(1, processLauncher.LaunchCalls);
        Assert.Equal("project-a", processLauncher.LastPlan!.ProjectId);
        Assert.Equal("button:editor", processLauncher.LastPlan.ActionId);
        Assert.Equal(Path.Combine(directory.Path, "tools", "editor.exe"), processLauncher.LastPlan.Executable);
        Assert.True(processLauncher.LastTestMode);
    }

    [Fact]
    public async Task Launch_expands_saved_perforce_context_for_p4v_without_exposing_passwords()
    {
        using var directory = new TemporaryDirectory();
        var project = new ProjectConfig
        {
            Id = "project-a",
            Name = "Project Alpha",
            ConfigPath = Path.Combine(directory.Path, "project-a.json"),
            ConfigDirectory = directory.Path,
            Root = directory.Path,
            Buttons =
            [
                new ProjectButtonConfig
                {
                    Id = "open-perforce",
                    Label = "Open P4V",
                    Executable = "C:\\Program Files\\Perforce\\p4v.exe",
                    Arguments = ["-p", "{PerforceServer}", "-u", "{PerforceUserName}", "-c", "{PerforceWorkspace}"],
                    WorkingDirectory = directory.Path
                }
            ]
        };
        var configuration = new LauncherConfiguration
        {
            DefaultProjectId = "project-a",
            Theme = "dark",
            Projects = [project]
        };
        var settingsStore = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = new TeaBoxProjectSettingsSnapshot(
                "Project Alpha",
                new TeaBoxFieldValue("p4.actual:1666", null, null),
                new TeaBoxFieldValue("fixture-user", null, null),
                new TeaBoxFieldValue("fixture-client", null, null),
                new TeaBoxFieldValue("D:\\workspace", null, null),
                "Hurricane",
                "Engine",
                TeaBoxEngineFolderRole.NonProgrammer,
                TeaBoxPasswordState.Saved)
        };
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(configuration, processLauncher, settingsStore: settingsStore);

        var response = await router.HandleAsync(
            new LauncherRequest("launch-p4v", "launch", "project-a", "button:open-perforce"));

        Assert.True(response.Success, response.Error);
        Assert.Equal(["-p", "p4.actual:1666", "-u", "fixture-user", "-c", "fixture-client"],
            processLauncher.LastPlan!.Arguments);
        Assert.Equal(1, settingsStore.LoadCalls);
        Assert.DoesNotContain("stored-password-bytes", string.Join(" ", processLauncher.LastPlan.Arguments));
    }

    [Fact]
    public async Task Refresh_reloads_configuration_and_returns_the_new_catalog()
    {
        using var directory = new TemporaryDirectory();
        var initial = CreateConfiguration(directory.Path, "Before refresh");
        var refreshed = CreateConfiguration(directory.Path, "After refresh");
        var processLauncher = new RecordingProcessLauncher();
        var reloadCalls = 0;
        var router = CreateRouter(initial, processLauncher, _ =>
        {
            reloadCalls++;
            return Task.FromResult(refreshed);
        });

        var response = await router.HandleAsync(new LauncherRequest("refresh-1", "refresh"));

        Assert.True(response.Success);
        Assert.Equal("refresh-1", response.RequestId);
        Assert.Equal(1, reloadCalls);
        var project = Assert.Single(GetPayload(response).GetProperty("projects").EnumerateArray());
        Assert.Equal("After refresh", project.GetProperty("name").GetString());
        Assert.Same(refreshed, router.Configuration);
        Assert.Equal(0, processLauncher.LaunchCalls);
    }

    [Theory]
    [InlineData("missing-project", "button:editor")]
    [InlineData("project-a", "button:missing")]
    public async Task Launch_returns_an_error_for_unknown_project_or_action_without_starting_process(
        string projectId,
        string actionId)
    {
        using var directory = new TemporaryDirectory();
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(CreateConfiguration(directory.Path), processLauncher);

        var response = await router.HandleAsync(
            new LauncherRequest("unknown-1", "launch", projectId, actionId));

        Assert.False(response.Success);
        Assert.Equal("unknown-1", response.RequestId);
        Assert.False(string.IsNullOrWhiteSpace(response.Error));
        Assert.Equal(0, processLauncher.LaunchCalls);
    }

    [Fact]
    public async Task Unknown_request_type_returns_an_error_without_starting_process()
    {
        using var directory = new TemporaryDirectory();
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(CreateConfiguration(directory.Path), processLauncher);

        var response = await router.HandleAsync(new LauncherRequest("unknown-type", "execute"));

        Assert.False(response.Success);
        Assert.Equal("unknown-type", response.RequestId);
        Assert.Equal(0, processLauncher.LaunchCalls);
    }

    [Fact]
    public async Task Malformed_json_returns_a_correlated_error_without_starting_process()
    {
        using var directory = new TemporaryDirectory();
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(CreateConfiguration(directory.Path), processLauncher);

        var response = await router.HandleMessageAsync("{\"requestId\":\"malformed-1\",\"type\":17}");

        Assert.False(response.Success);
        Assert.Equal("malformed-1", response.RequestId);
        Assert.False(string.IsNullOrWhiteSpace(response.Error));
        Assert.Equal(0, processLauncher.LaunchCalls);
    }

    [Theory]
    [InlineData("executable", "C:/unexpected/app.exe")]
    [InlineData("path", "C:/unexpected")]
    [InlineData("arguments", "--unsafe")]
    public async Task Messages_with_executable_path_or_argument_fields_are_rejected(
        string field,
        string value)
    {
        using var directory = new TemporaryDirectory();
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(CreateConfiguration(directory.Path), processLauncher);
        var message = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["requestId"] = "unsafe-1",
            ["type"] = "launch",
            ["projectId"] = "project-a",
            ["actionId"] = "button:editor",
            [field] = value
        });

        var response = await router.HandleMessageAsync(message);

        Assert.False(response.Success);
        Assert.Equal("unsafe-1", response.RequestId);
        Assert.False(string.IsNullOrWhiteSpace(response.Error));
        Assert.Equal(0, processLauncher.LaunchCalls);
    }

    [Fact]
    public async Task Message_size_limit_accepts_exactly_sixty_four_kib_and_rejects_larger_payloads()
    {
        using var directory = new TemporaryDirectory();
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(CreateConfiguration(directory.Path), processLauncher);
        const string message = "{\"requestId\":\"bounded-1\",\"type\":\"catalog\"}";
        var exactlySixtyFourKib = message + new string(' ', 65_536 - System.Text.Encoding.UTF8.GetByteCount(message));

        var accepted = await router.HandleMessageAsync(exactlySixtyFourKib);
        var rejected = await router.HandleMessageAsync(exactlySixtyFourKib + " ");

        Assert.True(accepted.Success);
        Assert.False(rejected.Success);
        Assert.Equal(string.Empty, rejected.RequestId);
        Assert.Equal(0, processLauncher.LaunchCalls);
    }

    [Fact]
    public void Launcher_install_root_uses_the_launcher_ancestor_for_nested_config_indexes()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "launcher.json"), "{}");
        File.WriteAllBytes(Path.Combine(directory.Path, "LAUNCHER.exe"), []);
        var configDirectory = Path.Combine(directory.Path, "config");
        Directory.CreateDirectory(configDirectory);
        var configIndexPath = Path.Combine(configDirectory, "projects.json");
        File.WriteAllText(configIndexPath, "{}");

        Assert.Equal(
            Path.GetFullPath(directory.Path),
            MainWindow.ResolveLauncherInstallRoot(configIndexPath));
    }

    [Fact]
    public void Host_origin_is_versioned_and_validated_against_the_same_version()
    {
        var firstVersionHost = LauncherHostOrigin.Create(new Version(1, 2, 3, 4));
        var nextVersionHost = LauncherHostOrigin.Create(new Version(1, 2, 3, 5));
        var firstVersionOrigin = $"https://{firstVersionHost}/index.html";

        Assert.Equal("launcher-v1-2-3-4.local", firstVersionHost);
        Assert.NotEqual(firstVersionHost, nextVersionHost);
        Assert.True(MainWindow.IsTrustedWebMessageSource(firstVersionOrigin, firstVersionHost));
        Assert.False(MainWindow.IsTrustedWebMessageSource(firstVersionOrigin, nextVersionHost));
    }

    [Fact]
    public void Artwork_host_is_versioned_and_separate_from_the_mapped_ui_host()
    {
        var version = new Version(1, 2, 3, 4);

        var uiHost = LauncherHostOrigin.Create(version);
        var artworkHost = LauncherHostOrigin.CreateArtworkHost(version);

        Assert.Equal("launcher-v1-2-3-4.local", uiHost);
        Assert.Equal("launcher-art-v1-2-3-4.test", artworkHost);
        Assert.NotEqual(uiHost, artworkHost);
        Assert.NotEqual(artworkHost, LauncherHostOrigin.CreateArtworkHost(new Version(1, 2, 3, 5)));
    }

    [Theory]
    [InlineData("1.0.6+abc123", "1.0.6")]
    [InlineData("1.0.6-rc.1+abc123", "1.0.6-rc.1")]
    [InlineData("1.0.6-rc.1", "1.0.6-rc.1")]
    public void Display_version_removes_only_semver_build_metadata(string informationalVersion, string expected)
    {
        Assert.Equal(expected, MainWindow.FormatLauncherVersion(informationalVersion));
    }

    [Theory]
    [InlineData("1.0.14+build.42", "Project Launcher - v1.0.14")]
    [InlineData("1.0.14-rc.1+build.42", "Project Launcher - v1.0.14-rc.1")]
    public void Main_window_title_includes_the_compact_launcher_version(
        string informationalVersion,
        string expectedTitle)
    {
        var formatter = typeof(MainWindow).GetMethod(
            "FormatWindowTitle",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(formatter);

        Assert.Equal(expectedTitle, formatter.Invoke(null, [informationalVersion]));
    }

    [Fact]
    public void Entry_point_includes_the_compact_launcher_version_for_the_dashboard()
    {
        var entryPoint = MainWindow.CreateEntryPoint("launcher-v1-0-6-0.local", "1.0.6-rc.1");

        Assert.Equal("https://launcher-v1-0-6-0.local/index.html?launcherVersion=1.0.6-rc.1", entryPoint);
    }

    [Theory]
    [InlineData("http://launcher-v1-2-3-4.local/")]
    [InlineData("https://launcher-v1-2-3-4.local.attacker.test/")]
    [InlineData("https://attacker.test/")]
    [InlineData("https://launcher-v1-2-3-4.local:8443/")]
    [InlineData("https://user@launcher-v1-2-3-4.local/")]
    public void Web_message_origin_rejects_non_local_or_non_https_sources(string source)
    {
        Assert.False(MainWindow.IsTrustedWebMessageSource(source, "launcher-v1-2-3-4.local"));
    }

    private static LauncherConfiguration CreatePerforceConfiguration(
        string directory,
        IReadOnlyList<string>? arguments = null,
        string projectName = "Project A",
        string? perforceServer = null,
        string? perforceWorkspaceRoot = null,
        string? perforceView = null)
    {
        var teaBoxExecutable = Path.Combine(directory, "teabox.exe");
        File.WriteAllBytes(teaBoxExecutable, []);
        return new LauncherConfiguration
        {
            DefaultProjectId = "project-a",
            Theme = "dark",
            Projects =
            [
                new ProjectConfig
                {
                    Id = "project-a",
                    Name = projectName,
                    ConfigPath = Path.Combine(directory, "project-a.json"),
                    ConfigDirectory = directory,
                    Root = directory,
                    PerforceServer = perforceServer,
                    PerforceWorkspaceRoot = perforceWorkspaceRoot,
                    PerforceView = perforceView,
                    TeaBox = new TeaBoxConfig
                    {
                        Executable = teaBoxExecutable,
                        PlaylistDirectory = Path.Combine(directory, "playlists"),
                        PlaylistPrefix = string.Empty
                    },
                    Buttons =
                    [
                        new ProjectButtonConfig
                        {
                            Id = "open-perforce",
                            Label = "Open P4V",
                            Executable = "C:\\Program Files\\Perforce\\p4v.exe",
                            Arguments = arguments ?? new[] { "-p", "{PerforceServer}", "-u", "{PerforceUserName}", "-c", "{PerforceWorkspace}" },
                            WorkingDirectory = directory
                        }
                    ]
                }
            ]
        };
    }

    private static LauncherMessageRouter CreateRouter(
        LauncherConfiguration configuration,
        RecordingProcessLauncher processLauncher,
        Func<CancellationToken, Task<LauncherConfiguration>>? reload = null,
        RecordingTeaBoxProjectSettingsStore? settingsStore = null,
        RecordingPerforceLoginService? perforceLoginService = null,
        RecordingPerforceWorkspaceProvisioner? workspaceProvisioner = null,
        IPerforceWorkspaceCatalog? workspaceCatalog = null,
        string? launcherRoot = null,
        bool testMode = true,
        IP4vWorkspaceFormAutomation? p4vWorkspaceFormAutomation = null) =>
        new(
            configuration,
            processLauncher,
            testMode,
            reload ?? (_ => Task.FromResult(configuration)),
            settingsStore ?? new RecordingTeaBoxProjectSettingsStore(),
            perforceLoginService ?? new RecordingPerforceLoginService(),
            perforceWorkspaceProvisioner: workspaceProvisioner,
            launcherRoot: launcherRoot,
            perforceWorkspaceCatalog: workspaceCatalog,
            p4vWorkspaceFormAutomation: p4vWorkspaceFormAutomation);

    private static LauncherConfiguration CreateConfiguration(
        string directory,
        string projectName = "Project A",
        bool includeTeaBox = false,
        string? perforceStream = null,
        string? perforceView = null,
        string? perforceServer = null,
        string? perforceWorkspaceRoot = null) =>
        new()
        {
            DefaultProjectId = "project-a",
            Theme = "dark",
            Projects = [CreateProject(
                directory,
                "project-a",
                projectName,
                includeTeaBox: includeTeaBox,
                perforceStream: perforceStream,
                perforceView: perforceView,
                perforceServer: perforceServer,
                perforceWorkspaceRoot: perforceWorkspaceRoot)]
        };

    private static ProjectConfig CreateProject(
        string directory,
        string id,
        string name,
        string? error = null,
        bool includeTeaBox = true,
        string? executable = null,
        string? perforceStream = null,
        string? perforceView = null,
        string? perforceServer = null,
        string? perforceWorkspaceRoot = null) =>
        new()
        {
            Id = id,
            Name = name,
            ConfigPath = Path.Combine(directory, $"{id}.json"),
            ConfigDirectory = directory,
            Root = directory,
            PerforceStream = perforceStream,
            PerforceServer = perforceServer,
            PerforceWorkspaceRoot = perforceWorkspaceRoot,
            PerforceView = perforceView,
            Error = error,
            TeaBox = includeTeaBox
                ? new TeaBoxConfig
                {
                    Executable = executable ?? Path.Combine(directory, "teabox.exe"),
                    PlaylistDirectory = Path.Combine(directory, "playlists"),
                    PlaylistPrefix = string.Empty
                }
                : null,
            Buttons =
            [
                new ProjectButtonConfig
                {
                    Id = "editor",
                    Label = "Open Editor",
                    Executable = Path.Combine("tools", "editor.exe"),
                    Arguments = ["--safe"],
                    WorkingDirectory = directory
                }
            ]
        };

    private static string CreateSettingsSaveMessage(
        string perforceServer = "p4.example:1666",
        string resolutions = "[]",
        string passwordResolution = "replace",
        string newPassword = "request-only-secret",
        string projectId = "project-a",
        string? engineFolder = "Engine",
        string? workspaceView = null)
    {
        var engineFolderJson = engineFolder is null ? "null" : JsonSerializer.Serialize(engineFolder);
        var workspaceViewJson = JsonSerializer.Serialize(workspaceView);
        return $$$"""
        {"requestId":"settings-2","type":"teabox-settings-save","projectId":"{{{projectId}}}","settings":{"perforceServer":"{{{perforceServer}}}","perforceUserName":"dev-user","perforceWorkspace":"dev_workspace","workspaceRoot":"D:\\p4","projectFolderName":"project\\Game","engineFolder":{{{engineFolderJson}}},"workspaceView":{{{workspaceViewJson}}},"resolutions":{{{resolutions}}},"passwordResolution":"{{{passwordResolution}}}","newPassword":"{{{newPassword}}}"}}
        """;
    }

    private static TeaBoxProjectSettingsSnapshot CreateSettingsSnapshot(string projectName = "Project A") =>
        new(
            projectName,
            new TeaBoxFieldValue("p4.example:1666", null, null),
            new TeaBoxFieldValue("dev-user", null, null),
            new TeaBoxFieldValue("dev_workspace", null, null),
            new TeaBoxFieldValue("D:\\p4", null, null),
            "project\\Game",
            "Engine",
            TeaBoxEngineFolderRole.NonProgrammer,
            TeaBoxPasswordState.Saved);

    private static JsonElement GetPayload(LauncherResponse response)
    {
        Assert.True(response.Payload.HasValue);
        return response.Payload!.Value;
    }

    private sealed class RecordingTeaBoxProjectSettingsStore : ITeaBoxProjectSettingsStore
    {
        public TeaBoxProjectSettingsSnapshot Snapshot { get; set; } = CreateSettingsSnapshot();

        public TeaBoxProjectSettingsSnapshot? SaveResult { get; set; }

        public Exception? LoadException { get; set; }

        public Exception? SaveException { get; set; }

        public int LoadCalls { get; private set; }

        public int SaveCalls { get; private set; }

        public ProjectConfig? LoadedProject { get; private set; }

        public ProjectConfig? SavedProject { get; private set; }

        public TeaBoxProjectSettingsSaveRequest? SavedRequest { get; private set; }

        public TeaBoxPerforceCredentials? PerforceCredentials { get; set; }

        public Exception? PerforceCredentialsLoadException { get; set; }

        public int PerforceCredentialsLoadCalls { get; private set; }

        public ProjectConfig? PerforceCredentialsProject { get; private set; }

        public IReadOnlyList<TeaBoxPerforceConnectionProfile> PerforceConnections { get; set; } =
            Array.Empty<TeaBoxPerforceConnectionProfile>();

        public IReadOnlyList<TeaBoxPerforceConnectionProfile> ListPerforceConnections() => PerforceConnections;

        public TeaBoxPerforceCredentials LoadPerforceCredentials(ProjectConfig project)
        {
            PerforceCredentialsLoadCalls++;
            PerforceCredentialsProject = project;
            if (PerforceCredentialsLoadException is not null)
                throw PerforceCredentialsLoadException;

            return PerforceCredentials
                ?? throw new InvalidOperationException("Saved Perforce credentials are unavailable.");
        }

        public TeaBoxProjectSettingsSnapshot Load(ProjectConfig project)
        {
            LoadCalls++;
            LoadedProject = project;
            if (LoadException is not null)
                throw LoadException;

            return Snapshot;
        }

        public TeaBoxProjectSettingsSnapshot ImportPerforceWorkspace(
            ProjectConfig project,
            string server,
            string userName,
            PerforceWorkspaceSpec workspaceSpec)
        {
            ImportedWorkspaceSpec = workspaceSpec;
            ImportedServer = server;
            ImportedUserName = userName;
            ImportedProject = project;
            ImportCalls++;
            return ImportResult ?? Snapshot with
            {
                PerforceServer = Snapshot.PerforceServer with { Value = server },
                PerforceUserName = Snapshot.PerforceUserName with { Value = userName },
                PerforceWorkspace = Snapshot.PerforceWorkspace with { Value = workspaceSpec.Client },
                WorkspaceRoot = Snapshot.WorkspaceRoot with { Value = workspaceSpec.Root },
                PerforceView = workspaceSpec.View
            };
        }

        public int ImportCalls { get; private set; }

        public ProjectConfig? ImportedProject { get; private set; }

        public string? ImportedServer { get; private set; }

        public string? ImportedUserName { get; private set; }

        public PerforceWorkspaceSpec? ImportedWorkspaceSpec { get; private set; }

        public TeaBoxProjectSettingsSnapshot? ImportResult { get; set; }

        public TeaBoxProjectSettingsSnapshot Save(
            ProjectConfig project,
            TeaBoxProjectSettingsSaveRequest request)
        {
            SaveCalls++;
            SavedProject = project;
            SavedRequest = request;
            if (SaveException is not null)
                throw SaveException;

            return SaveResult ?? Snapshot;
        }
    }

    private sealed class RecordingPerforceWorkspaceProvisioner : IPerforceWorkspaceProvisioner
    {
        public PerforceWorkspaceProvisionResult Result { get; set; } = new(
            PerforceWorkspaceProvisionStatus.CreatedAndSynced,
            "The project Perforce workspace is ready.");

        public int Calls { get; private set; }

        public ProjectConfig? Project { get; private set; }

        public TeaBoxPerforceCredentials? Credentials { get; private set; }

        public string? LauncherRoot { get; private set; }

        public string? WorkspaceView { get; private set; }

        public string? SavedView { get; set; }

        public PerforceWorkspaceProvisionResult RecordImportedResult { get; set; } = new(
            PerforceWorkspaceProvisionStatus.Existing,
            "The imported Perforce client spec was recorded.");

        public int RecordImportedCalls { get; private set; }

        public Task<PerforceWorkspaceProvisionResult> RecordImportedWorkspaceAsync(
            ProjectConfig project,
            string server,
            string user,
            string workspace,
            string workspaceRoot,
            string workspaceView,
            string launcherRoot,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RecordImportedCalls++;
            Project = project;
            LauncherRoot = launcherRoot;
            WorkspaceView = workspaceView;
            return Task.FromResult(RecordImportedResult);
        }

        public Task<PerforceWorkspaceProvisionResult> EnsureWorkspaceAsync(
            ProjectConfig project,
            TeaBoxPerforceCredentials credentials,
            string launcherRoot,
            CancellationToken cancellationToken = default) =>
            EnsureWorkspaceAsync(project, credentials, launcherRoot, cancellationToken, workspaceView: null);

        public Task<PerforceWorkspaceProvisionResult> EnsureWorkspaceAsync(
            ProjectConfig project,
            TeaBoxPerforceCredentials credentials,
            string launcherRoot,
            CancellationToken cancellationToken,
            string? workspaceView)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            Project = project;
            Credentials = credentials;
            LauncherRoot = launcherRoot;
            WorkspaceView = workspaceView;
            return Task.FromResult(Result);
        }

        public Task<string?> LoadSavedViewAsync(
            string projectId,
            string server,
            string user,
            string workspace,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(SavedView);
        }
    }

    private sealed class FixedPerforceCommandRunner(string standardOutput) : IPerforceCommandRunner
    {
        public Task<PerforceCommandResult> RunAsync(
            string server,
            string user,
            string? workspace,
            IReadOnlyList<string> commandArguments,
            string? standardInput,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new PerforceCommandResult(0, standardOutput, string.Empty));
        }
    }

    private sealed class RecordingPerforceWorkspaceCatalog : IPerforceWorkspaceCatalog
    {
        public IReadOnlyList<PerforceWorkspaceEntry> Workspaces { get; set; } =
            Array.Empty<PerforceWorkspaceEntry>();

        public PerforceWorkspaceSpec? WorkspaceSpec { get; set; }

        public long? LatestSyncedChange { get; set; }

        public int LatestSyncedChangeCalls { get; private set; }

        public int ListCalls { get; private set; }

        public int ReadCalls { get; private set; }

        public string? LastServer { get; private set; }

        public string? LastUser { get; private set; }

        public string? LastWorkspace { get; private set; }

        public Task<IReadOnlyList<PerforceWorkspaceEntry>> ListWorkspacesAsync(
            string server,
            string user,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ListCalls++;
            LastServer = server;
            LastUser = user;
            return Task.FromResult(Workspaces);
        }

        public Task<PerforceWorkspaceSpec> ReadWorkspaceAsync(
            string server,
            string user,
            string workspace,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCalls++;
            LastServer = server;
            LastUser = user;
            LastWorkspace = workspace;
            return Task.FromResult(WorkspaceSpec
                ?? throw new InvalidOperationException("No fixture workspace spec was configured."));
        }

        public Task<long?> GetLatestSyncedChangeAsync(
            string server,
            string user,
            string workspace,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LatestSyncedChangeCalls++;
            LastServer = server;
            LastUser = user;
            LastWorkspace = workspace;
            return Task.FromResult(LatestSyncedChange);
        }
    }

    private sealed class RecordingPerforceLoginService : IPerforceLoginService
    {
        private readonly TaskCompletionSource<PerforceLoginResult> _blockedResult =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PerforceLoginResult Result { get; set; } = new(false, "Perforce login failed.");

        public Exception? LoginException { get; set; }

        public bool BlockLogin { get; set; }

        public TaskCompletionSource<bool> LoginStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int LoginCalls { get; private set; }

        public TeaBoxPerforceCredentials? LastCredentials { get; private set; }

        public CancellationToken LastCancellationToken { get; private set; }

        public Task<PerforceLoginResult> LoginAsync(
            TeaBoxPerforceCredentials credentials,
            CancellationToken cancellationToken = default)
        {
            LoginCalls++;
            LastCredentials = credentials;
            LastCancellationToken = cancellationToken;
            LoginStarted.TrySetResult(true);
            if (LoginException is not null)
                throw LoginException;

            return BlockLogin
                ? _blockedResult.Task.WaitAsync(cancellationToken)
                : Task.FromResult(Result);
        }

        public Task<PerforceLoginResult> LoginAsync(
            TeaBoxPerforceCredentials credentials,
            bool includeWorkspaceContext,
            CancellationToken cancellationToken = default) =>
            LoginAsync(credentials, cancellationToken);

        public void CompleteBlockedLogin() => _blockedResult.TrySetResult(Result);
    }

    private sealed class IdentityTeaBoxPasswordProtector : ITeaBoxPasswordProtector
    {
        public string Protect(string plaintext) => plaintext;

        public string Unprotect(string protectedValue) => protectedValue;
    }

    private sealed class RecordingP4vWorkspaceFormAutomation : IP4vWorkspaceFormAutomation
    {
        public List<P4vWorkspaceFormRequest> Requests { get; } = [];

        public Exception? AutomationException { get; set; }

        public Task OpenWorkspaceFormAsync(
            P4vWorkspaceFormRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (AutomationException is not null)
                throw AutomationException;

            return Task.CompletedTask;
        }
    }

    private sealed class RecordingProcessLauncher : IProcessLauncher
    {
        public int LaunchCalls { get; private set; }

        public LaunchPlan? LastPlan { get; private set; }

        public bool LastTestMode { get; private set; }

        public Exception? LaunchException { get; set; }

        public Task<LaunchResult> LaunchAsync(
            LaunchPlan plan,
            bool testMode,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LaunchCalls++;
            LastPlan = plan;
            LastTestMode = testMode;
            if (LaunchException is not null)
                throw LaunchException;

            return Task.FromResult(new LaunchResult(
                plan.Executable,
                plan.Arguments,
                plan.WorkingDirectory,
                testMode,
                testMode ? null : 123,
                testMode ? null : 0));
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "Launcher.App.Tests", Guid.NewGuid().ToString("N"));

        public TemporaryDirectory() => Directory.CreateDirectory(Path);

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
