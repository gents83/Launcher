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
        Assert.False(payload.TryGetProperty("password", out _));
        Assert.Equal("saved", payload.GetProperty("passwordState").GetString());
        Assert.Equal(1, store.LoadCalls);
    }

    [Fact]
    public async Task Workspace_connections_uses_project_user_default_when_native_user_is_missing()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateUnconfiguredSettingsSnapshot()
        };
        var router = CreateRouter(
            CreateConfiguration(
                directory.Path,
                includeTeaBox: true,
                perforceServer: "p4.example:1666",
                perforceUserName: "project-user",
                perforceWorkspaceRoot: @"D:\p4ws\{Workspace}",
                perforceView: "//depot/... //{Workspace}/..."),
            new RecordingProcessLauncher(),
            settingsStore: store);

        var response = await router.HandleMessageAsync(
            "{\"requestId\":\"workspace-connections-project-user\",\"type\":\"teabox-workspace-connections\",\"projectId\":\"project-a\"}");

        Assert.True(response.Success, response.Error);
        var payload = GetPayload(response);
        Assert.Equal("p4.example:1666", payload.GetProperty("defaultServer").GetString());
        Assert.Equal("project-user", payload.GetProperty("defaultUserName").GetString());
        Assert.Null(payload.GetProperty("defaultWorkspace").GetString());
        Assert.Equal(@"D:\p4ws\{Workspace}", payload.GetProperty("defaultWorkspaceRoot").GetString());
        Assert.Equal("//depot/... //{Workspace}/...", payload.GetProperty("defaultView").GetString());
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
    public async Task Workspace_list_requires_connect_even_for_a_saved_connection()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example:1666";
        const string user = "fixture-user";
        const string password = "fixture-secret";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, user)],
            PerforceCredentials = new TeaBoxPerforceCredentials(server, user, string.Empty, password)
        };
        var catalog = new RecordingPerforceWorkspaceCatalog
        {
            Workspaces = [new PerforceWorkspaceEntry("fixture-client", user, @"D:\\workspace")]
        };
        var loginService = new RecordingPerforceLoginService
        {
            Result = new PerforceLoginResult(true, "Perforce login succeeded.")
        };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService,
            workspaceCatalog: catalog);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");
        var request = new LauncherRequest(
            "workspace-list",
            "teabox-workspace-list",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user)
        {
            NativeWorkspaceSetupSessionId = sessionId
        };

        var responseBeforeConnect = await router.HandleAsync(request);
        Assert.False(responseBeforeConnect.Success);
        Assert.Contains("Connect", responseBeforeConnect.Error ?? string.Empty);
        Assert.Equal(0, catalog.ListCalls);

        var connectResponse = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, user, password: null);
        Assert.True(connectResponse.Succeeded, connectResponse.StatusMessage);
        var response = await router.HandleAsync(request);

        Assert.True(response.Success, response.Error);
        var workspace = Assert.Single(GetPayload(response).GetProperty("workspaces").EnumerateArray());
        Assert.Equal("fixture-client", workspace.GetProperty("client").GetString());
        Assert.Equal(user, catalog.LastUser);
        Assert.Equal(server, catalog.LastServer);
        Assert.Equal(1, catalog.ListCalls);
        Assert.DoesNotContain(password, JsonSerializer.Serialize(response), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connect_uses_a_valid_cli_ticket_when_no_matching_password_exists()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example:1666";
        const string user = "ticket-user";
        var catalog = new RecordingPerforceWorkspaceCatalog();
        var loginService = new RecordingPerforceLoginService();
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: new RecordingTeaBoxProjectSettingsStore(),
            perforceLoginService: loginService,
            workspaceCatalog: catalog);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");

        var connectResponse = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, user, password: null);

        Assert.True(connectResponse.Succeeded, connectResponse.StatusMessage);
        Assert.Equal(0, loginService.LoginCalls);
        Assert.Equal(1, catalog.ListCalls);
        Assert.Equal(server, catalog.LastServer);
        Assert.Equal(user, catalog.LastUser);
    }

    [Fact]
    public async Task Connect_falls_back_to_the_cli_ticket_when_a_saved_password_is_stale_and_create_does_not_reuse_it()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example:1666";
        const string user = "ticket-user";
        const string workspace = "ticket-user_ProjectA";
        const string view = "//depot/... //{Workspace}/...";
        const string stalePassword = "stale-protected-secret";
        var launcherRoot = Path.Combine(directory.Path, "Launcher");
        Directory.CreateDirectory(launcherRoot);
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, user)],
            PerforceCredentials = new TeaBoxPerforceCredentials(server, user, string.Empty, stalePassword)
        };
        var catalog = new RecordingPerforceWorkspaceCatalog();
        var loginService = new RecordingPerforceLoginService
        {
            Result = new PerforceLoginResult(false, "Saved password is stale.")
        };
        var provisioner = new RecordingPerforceWorkspaceProvisioner
        {
            CreateOnlyResult = new PerforceWorkspaceProvisionResult(
                PerforceWorkspaceProvisionStatus.Created,
                "Workspace created.",
                workspace,
                Path.Combine(directory.Path, "workspace"))
        };
        var router = CreateRouter(
            CreatePerforceConfiguration(
                directory.Path,
                perforceWorkspaceRoot: @"D:\p4ws\{Workspace}",
                perforceView: view),
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService,
            workspaceProvisioner: provisioner,
            workspaceCatalog: catalog,
            launcherRoot: launcherRoot,
            testMode: false);
        var selection = await router.HandleAsync(new LauncherRequest(
            "select-ticket-profile",
            "teabox-workspace-connection-select",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user));
        Assert.True(selection.Success, selection.Error);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");

        var connect = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, user, password: null);

        Assert.True(connect.Succeeded, connect.StatusMessage);
        Assert.Equal(1, loginService.LoginCalls);
        Assert.Equal(1, catalog.ListCalls);

        var request = new LauncherRequest(
            "create-with-ticket",
            "teabox-workspace-create",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user,
            PerforceWorkspaceNameSuggestion: workspace)
        {
            NativeWorkspaceSetupSessionId = sessionId
        };
        var create = await router.CreatePerforceWorkspaceFromSetupAsync(request, sessionId);

        Assert.True(create.Success, create.Error);
        Assert.Equal(string.Empty, provisioner.Credentials?.Password);
        Assert.DoesNotContain(stalePassword, JsonSerializer.Serialize(create), StringComparison.Ordinal);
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
    public async Task Workspace_list_rejects_case_changed_saved_profile_username()
    {
        using var directory = new TemporaryDirectory();
        var catalog = new RecordingPerforceWorkspaceCatalog();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections =
            [new TeaBoxPerforceConnectionProfile("Project A", "p4.example:1666", "gents")]
        };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            workspaceCatalog: catalog);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-list-case-mismatch",
            "teabox-workspace-list",
            "project-a",
            PerforceServer: "p4.example:1666",
            PerforceUserName: "Gents"));

        Assert.False(response.Success);
        Assert.Equal(0, catalog.ListCalls);
    }

    [Fact]
    public async Task Native_workspace_session_rejects_case_changed_username_for_discovery()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example:1666";
        const string user = "mgentile";
        var catalog = new RecordingPerforceWorkspaceCatalog();
        var loginService = new RecordingPerforceLoginService
        {
            Result = new PerforceLoginResult(true, "Perforce login succeeded.")
        };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: new RecordingTeaBoxProjectSettingsStore(),
            perforceLoginService: loginService,
            workspaceCatalog: catalog);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");
        var login = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, user, "synthetic-password");
        Assert.True(login.Succeeded, login.StatusMessage);

        var response = await router.HandleAsync(new LauncherRequest(
            "native-workspace-list-case-mismatch",
            "teabox-workspace-list",
            "project-a",
            PerforceServer: server,
            PerforceUserName: "MGENTILE")
        {
            NativeWorkspaceSetupSessionId = sessionId
        });

        Assert.False(response.Success);
        Assert.Equal(0, catalog.ListCalls);
    }

    [Fact]
    public async Task Native_workspace_session_authorizes_temporary_connections_and_revokes_them_on_close()
    {
        using var directory = new TemporaryDirectory();
        var configuration = CreateConfiguration(directory.Path, includeTeaBox: true);
        var store = new RecordingTeaBoxProjectSettingsStore();
        var loginService = new RecordingPerforceLoginService
        {
            Result = new PerforceLoginResult(true, "Perforce login succeeded.")
        };
        var catalog = new RecordingPerforceWorkspaceCatalog();
        var router = CreateRouter(
            configuration,
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService,
            workspaceCatalog: catalog);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");

        var login = await router.ConnectFirstUsePerforceAsync(
            sessionId,
            "project-a",
            "p4.example:1666",
            "fixture-user",
            "synthetic-password");

        Assert.True(login.Succeeded);
        Assert.Equal("synthetic-password", loginService.LastCredentials?.Password);
        Assert.Equal(string.Empty, loginService.LastCredentials?.PerforceWorkspace);
        Assert.False(loginService.LastIncludeWorkspaceContext);
        Assert.Equal(0, store.ImportCalls);

        var nativeRequest = new LauncherRequest(
            "native-workspace-list",
            "teabox-workspace-list",
            "project-a",
            PerforceServer: "p4.example:1666",
            PerforceUserName: "fixture-user")
        {
            NativeWorkspaceSetupSessionId = sessionId
        };
        var nativeResponse = await router.HandleAsync(nativeRequest);
        Assert.True(nativeResponse.Success, nativeResponse.Error);
        Assert.Equal(1, catalog.ListCalls);

        var bridgeResponse = await router.HandleMessageAsync(JsonSerializer.Serialize(new
        {
            requestId = "bridge-workspace-list",
            type = "teabox-workspace-list",
            projectId = "project-a",
            perforceServer = "p4.example:1666",
            perforceUserName = "fixture-user",
            nativeWorkspaceSetupSessionId = sessionId
        }));
        Assert.False(bridgeResponse.Success);
        Assert.Equal(1, catalog.ListCalls);

        router.EndWorkspaceSetupSession(sessionId);
        var closedResponse = await router.HandleAsync(nativeRequest);
        Assert.False(closedResponse.Success);
        Assert.Equal(1, catalog.ListCalls);
    }

    [Fact]
    public async Task Native_workspace_import_passes_the_first_use_password_after_live_validation()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example:1666";
        const string user = "fixture-user";
        const string password = "synthetic-password";
        const string view = "//depot/main/... //{Workspace}/...";
        var launcherRoot = Path.Combine(directory.Path, "launcher");
        var workspaceRoot = Path.Combine(directory.Path, "workspace");
        Directory.CreateDirectory(launcherRoot);
        Directory.CreateDirectory(workspaceRoot);
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceCredentials = new TeaBoxPerforceCredentials(
                server,
                user,
                "fixture-client",
                password,
                workspaceRoot)
        };
        var loginService = new RecordingPerforceLoginService
        {
            Result = new PerforceLoginResult(true, "Perforce login succeeded.")
        };
        var catalog = new RecordingPerforceWorkspaceCatalog
        {
            WorkspaceSpec = new PerforceWorkspaceSpec("fixture-client", user, workspaceRoot, view)
        };
        var workspaceProvisioner = new RecordingPerforceWorkspaceProvisioner();
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService,
            workspaceProvisioner: workspaceProvisioner,
            workspaceCatalog: catalog,
            launcherRoot: launcherRoot,
            testMode: false);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");
        var login = await router.ConnectFirstUsePerforceAsync(sessionId, "project-a", server, user, password);
        Assert.True(login.Succeeded);

        var request = new LauncherRequest(
            "first-use-import",
            "teabox-workspace-import",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user,
            PerforceWorkspace: "fixture-client")
        {
            NativeWorkspaceSetupSessionId = sessionId
        };
        var progress = new RecordingWorkspaceSetupProgress();
        var response = await router.ImportFirstUsePerforceWorkspaceAsync(
            request,
            sessionId,
            password,
            workspaceProgress: progress);

        Assert.True(response.Success, response.Error);
        Assert.Equal(1, catalog.ReadCalls);
        Assert.Equal(1, store.ImportCalls);
        Assert.Equal(password, store.ImportedFirstUsePassword);
        Assert.Equal(view, store.ImportedWorkspaceSpec?.View);
        Assert.Equal([PerforceWorkspaceProvisionPhase.InitialSyncStarted], progress.Values);
        Assert.DoesNotContain(password, JsonSerializer.Serialize(response), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Native_saved_profile_username_override_reuses_only_matching_credentials()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4-rnd-mil:1936";
        const string savedUser = "gents";
        const string savedPassword = "saved-password-secret";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, savedUser)],
            PerforceCredentials = new TeaBoxPerforceCredentials(server, savedUser, string.Empty, savedPassword)
        };
        var loginService = new RecordingPerforceLoginService
        {
            Result = new PerforceLoginResult(true, "Perforce login succeeded.")
        };
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path, perforceServer: server),
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");

        var matchingLogin = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, savedUser, password: null);
        var differentUserLogin = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, "mgentile", password: null);
        var caseOnlyUserLogin = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, "Gents", password: null);

        Assert.True(matchingLogin.Succeeded, matchingLogin.StatusMessage);
        Assert.False(differentUserLogin.Succeeded);
        Assert.False(caseOnlyUserLogin.Succeeded);
        Assert.Equal(1, loginService.LoginCalls);
        Assert.Equal(savedUser, loginService.LastCredentials?.PerforceUserName);
        Assert.Equal(savedPassword, loginService.LastCredentials?.Password);
    }

    [Fact]
    public async Task Native_saved_profile_username_override_requires_matching_password_for_connect()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4-rnd-mil:1936";
        const string savedUser = "gents";
        const string overrideUser = "mgentile";
        const string savedPassword = "saved-password-secret";
        const string enteredPassword = "entered-password-secret";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, savedUser)],
            PerforceCredentials = new TeaBoxPerforceCredentials(server, savedUser, string.Empty, savedPassword)
        };
        var loginService = new RecordingPerforceLoginService
        {
            Result = new PerforceLoginResult(true, "Perforce login succeeded.")
        };
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path, perforceServer: server),
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");

        var missingPassword = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, overrideUser, password: null);
        Assert.False(missingPassword.Succeeded);
        Assert.Equal(0, loginService.LoginCalls);

        var enteredPasswordLogin = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, overrideUser, enteredPassword);

        Assert.True(enteredPasswordLogin.Succeeded, enteredPasswordLogin.StatusMessage);
        Assert.Equal(1, loginService.LoginCalls);
        Assert.Equal(server, loginService.LastCredentials?.PerforceServer);
        Assert.Equal(overrideUser, loginService.LastCredentials?.PerforceUserName);
        Assert.Equal(enteredPassword, loginService.LastCredentials?.Password);
        Assert.NotEqual(savedPassword, loginService.LastCredentials?.Password);
    }

    [Fact]
    public async Task Native_saved_profile_username_override_rejects_import_password_different_from_connect()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4-rnd-mil:1936";
        const string savedUser = "gents";
        const string overrideUser = "mgentile";
        const string passwordA = "connected-password-secret";
        const string passwordB = "replacement-password-secret";
        const string workspace = "mgentile_ProjectA";
        const string view = "//depot/main/... //{Workspace}/...";
        var launcherRoot = Path.Combine(directory.Path, "launcher");
        var workspaceRoot = Path.Combine(directory.Path, "workspace");
        Directory.CreateDirectory(launcherRoot);
        Directory.CreateDirectory(workspaceRoot);
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, savedUser)],
            PerforceCredentials = new TeaBoxPerforceCredentials(
                server, savedUser, string.Empty, "saved-password-secret")
        };
        var loginService = new RecordingPerforceLoginService
        {
            Result = new PerforceLoginResult(true, "Perforce login succeeded.")
        };
        var catalog = new RecordingPerforceWorkspaceCatalog
        {
            WorkspaceSpec = new PerforceWorkspaceSpec(workspace, overrideUser, workspaceRoot, view)
        };
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path, perforceServer: server),
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService,
            workspaceProvisioner: new RecordingPerforceWorkspaceProvisioner(),
            workspaceCatalog: catalog,
            launcherRoot: launcherRoot);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");
        var connected = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, overrideUser, passwordA);
        Assert.True(connected.Succeeded, connected.StatusMessage);

        LauncherRequest CreateImportRequest(string requestId) => new(
            requestId,
            "teabox-workspace-import",
            "project-a",
            PerforceServer: server,
            PerforceUserName: overrideUser,
            PerforceWorkspace: workspace)
        {
            NativeWorkspaceSetupSessionId = sessionId
        };

        var mismatchedImport = await router.ImportFirstUsePerforceWorkspaceAsync(
            CreateImportRequest("override-import-password-mismatch"),
            sessionId,
            passwordB);

        Assert.False(mismatchedImport.Success);
        Assert.Equal(0, store.ImportCalls);
        Assert.Equal(0, catalog.ReadCalls);

        router.InvalidateWorkspaceSetupAuthentication(sessionId);
        var discovery = await router.HandleAsync(new LauncherRequest(
            "override-discovery-after-password-edit",
            "teabox-workspace-list",
            "project-a",
            PerforceServer: server,
            PerforceUserName: overrideUser)
        {
            NativeWorkspaceSetupSessionId = sessionId
        });
        var invalidatedImport = await router.ImportFirstUsePerforceWorkspaceAsync(
            CreateImportRequest("override-import-after-password-edit"),
            sessionId,
            passwordB);

        Assert.False(discovery.Success);
        Assert.False(invalidatedImport.Success);
        Assert.Equal(0, catalog.ListCalls);
        Assert.Equal(0, store.ImportCalls);

        var reconnected = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, overrideUser, passwordB);
        Assert.True(reconnected.Succeeded, reconnected.StatusMessage);
        var import = await router.ImportFirstUsePerforceWorkspaceAsync(
            CreateImportRequest("override-import-current-password"),
            sessionId,
            passwordB);

        Assert.True(import.Success, import.Error);
        Assert.Equal(1, store.ImportCalls);
        Assert.Equal(passwordB, store.ImportedFirstUsePassword);
        Assert.DoesNotContain(passwordB, JsonSerializer.Serialize(import), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Native_saved_profile_username_override_persists_only_after_import()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4-rnd-mil:1936";
        const string savedUser = "gents";
        const string overrideUser = "mgentile";
        const string enteredPassword = "entered-password-secret";
        const string workspace = "mgentile_ProjectA";
        const string view = "//depot/main/... //{Workspace}/...";
        var launcherRoot = Path.Combine(directory.Path, "launcher");
        var workspaceRoot = Path.Combine(directory.Path, "workspace");
        Directory.CreateDirectory(launcherRoot);
        Directory.CreateDirectory(workspaceRoot);
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, savedUser)],
            PerforceCredentials = new TeaBoxPerforceCredentials(
                server, savedUser, string.Empty, "saved-password-secret")
        };
        var processLauncher = new RecordingProcessLauncher();
        var loginService = new RecordingPerforceLoginService
        {
            Result = new PerforceLoginResult(true, "Perforce login succeeded.")
        };
        var catalog = new RecordingPerforceWorkspaceCatalog
        {
            WorkspaceSpec = new PerforceWorkspaceSpec(workspace, overrideUser, workspaceRoot, view)
        };
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path, perforceServer: server),
            processLauncher,
            settingsStore: store,
            perforceLoginService: loginService,
            workspaceProvisioner: new RecordingPerforceWorkspaceProvisioner(),
            workspaceCatalog: catalog,
            launcherRoot: launcherRoot);
        var selection = await router.HandleAsync(new LauncherRequest(
            "select-profile-before-override-import",
            "teabox-workspace-connection-select",
            "project-a",
            PerforceServer: server,
            PerforceUserName: savedUser));
        Assert.True(selection.Success, selection.Error);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");
        var createRequest = new LauncherRequest(
            "create-before-override-import",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: overrideUser,
            PerforceWorkspaceNameSuggestion: workspace)
        {
            NativeWorkspaceSetupSessionId = sessionId
        };

        var createBeforeConnect = await router.OpenFirstUsePerforceWorkspaceAsync(createRequest, sessionId);
        Assert.False(createBeforeConnect.Success);
        Assert.Contains("Connect", createBeforeConnect.Error ?? string.Empty);
        Assert.Equal(0, processLauncher.LaunchCalls);
        Assert.Equal(0, store.ImportCalls);

        var login = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, overrideUser, enteredPassword);
        Assert.True(login.Succeeded, login.StatusMessage);
        Assert.Equal(0, store.ImportCalls);
        var create = await router.OpenFirstUsePerforceWorkspaceAsync(createRequest, sessionId);
        Assert.True(create.Success, create.Error);
        Assert.Equal(1, processLauncher.LaunchCalls);
        Assert.Equal(0, store.ImportCalls);

        LauncherRequest CreateImportRequest(string requestId, string userName) => new(
            requestId,
            "teabox-workspace-import",
            "project-a",
            PerforceServer: server,
            PerforceUserName: userName,
            PerforceWorkspace: workspace)
        {
            NativeWorkspaceSetupSessionId = sessionId
        };

        var changedCaseImport = await router.ImportFirstUsePerforceWorkspaceAsync(
            CreateImportRequest("override-import-case-mismatch", "MGENTILE"),
            sessionId,
            enteredPassword);
        Assert.False(changedCaseImport.Success);
        Assert.Equal(0, store.ImportCalls);

        var import = await router.ImportFirstUsePerforceWorkspaceAsync(
            CreateImportRequest("override-import-validated", overrideUser),
            sessionId,
            enteredPassword);

        Assert.True(import.Success, import.Error);
        Assert.Equal(1, catalog.ReadCalls);
        Assert.Equal(1, store.ImportCalls);
        Assert.Equal(server, store.ImportedServer);
        Assert.Equal(overrideUser, store.ImportedUserName);
        Assert.Equal(enteredPassword, store.ImportedFirstUsePassword);
        Assert.Equal(view, store.ImportedWorkspaceSpec?.View);
        Assert.DoesNotContain(enteredPassword, JsonSerializer.Serialize(import), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Workspace_create_from_native_setup_creates_client_without_launch_or_import()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example.test:1666";
        const string user = "fixture-user";
        const string workspace = "fixture-user_ProjectA";
        const string view = "//rnd/proto/unreal/... //{Workspace}/...";
        var launcherRoot = Path.Combine(directory.Path, "Launcher");
        Directory.CreateDirectory(launcherRoot);
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, user)],
            PerforceCredentials = new TeaBoxPerforceCredentials(server, user, string.Empty, "stale-saved-secret")
        };
        var processLauncher = new RecordingProcessLauncher();
        var provisioner = new RecordingPerforceWorkspaceProvisioner
        {
            CreateOnlyResult = new PerforceWorkspaceProvisionResult(
                PerforceWorkspaceProvisionStatus.Created,
                "The Perforce workspace was created and is ready to select.",
                workspace,
                Path.Combine(directory.Path, "workspace"))
        };
        var loginService = new RecordingPerforceLoginService
        {
            Result = new PerforceLoginResult(true, "Perforce login succeeded.")
        };
        var router = CreateRouter(
            CreatePerforceConfiguration(
                directory.Path,
                perforceWorkspaceRoot: @"D:\p4ws\{Workspace}",
                perforceView: view),
            processLauncher,
            settingsStore: store,
            perforceLoginService: loginService,
            workspaceProvisioner: provisioner,
            launcherRoot: launcherRoot,
            testMode: false);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");
        var connectionResponse = await router.HandleAsync(new LauncherRequest(
            "select-create-connection",
            "teabox-workspace-connection-select",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user));
        var customRootBase = Path.Combine(directory.Path, "custom-root");
        var requestJson = JsonSerializer.Serialize(new
        {
            requestId = "create-native-workspace",
            type = "teabox-workspace-create",
            projectId = "project-a",
            perforceServer = server,
            perforceUserName = user,
            perforceWorkspaceNameSuggestion = workspace,
            perforceWorkspaceRootOverride = customRootBase
        });
        var request = JsonSerializer.Deserialize<LauncherRequest>(requestJson)!
            with { NativeWorkspaceSetupSessionId = sessionId };

        var responseBeforeConnect = await router.CreatePerforceWorkspaceFromSetupAsync(request, sessionId);
        Assert.False(responseBeforeConnect.Success);
        Assert.Contains("Connect", responseBeforeConnect.Error ?? string.Empty);
        Assert.Equal(0, provisioner.CreateOnlyCalls);

        var connectResponse = await router.ConnectFirstUsePerforceAsync(
            sessionId,
            "project-a",
            server,
            user,
            "fixture-secret");
        Assert.True(connectResponse.Succeeded, connectResponse.StatusMessage);
        var response = await router.CreatePerforceWorkspaceFromSetupAsync(request, sessionId, "fixture-secret");

        Assert.True(connectionResponse.Success, connectionResponse.Error);
        Assert.True(response.Success, response.Error);
        Assert.Equal(1, provisioner.CreateOnlyCalls);
        Assert.Equal(server, provisioner.Credentials?.PerforceServer);
        Assert.Equal(user, provisioner.Credentials?.PerforceUserName);
        Assert.Equal(workspace, provisioner.Credentials?.PerforceWorkspace);
        Assert.Equal(customRootBase, provisioner.Credentials?.WorkspaceRoot);
        Assert.Equal("fixture-secret", provisioner.Credentials?.Password);
        Assert.Equal(view, provisioner.Project?.PerforceView);
        Assert.Null(processLauncher.LastPlan);
        Assert.Equal(0, store.ImportCalls);
        Assert.Equal(0, store.SaveCalls);
        Assert.Equal(workspace, GetPayload(response).GetProperty("workspaceName").GetString());
        Assert.DoesNotContain("fixture-secret", JsonSerializer.Serialize(response), StringComparison.Ordinal);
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
        var loginService = CreateSuccessfulPerforceLoginService();
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService,
            workspaceCatalog: catalog);
        var sessionId = await ConnectWorkspaceSetupAsync(router, "p4.example:1666", "fixture-user");

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-spec",
            "teabox-workspace-read",
            "project-a",
            PerforceServer: "p4.example:1666",
            PerforceUserName: "fixture-user",
            PerforceWorkspace: "fixture-client")
        {
            NativeWorkspaceSetupSessionId = sessionId
        });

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
    public void Initial_workspace_setup_project_is_returned_when_connection_and_client_are_missing()
    {
        using var directory = new TemporaryDirectory();
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateUnconfiguredSettingsSnapshot()
        };
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true, perforceServer: "p4.example:1666"),
            new RecordingProcessLauncher(),
            settingsStore: store);

        Assert.Equal("project-a", router.GetInitialWorkspaceSetupProjectId());
    }

    [Fact]
    public void Initial_workspace_setup_is_not_returned_when_a_client_or_project_connection_exists()
    {
        using var directory = new TemporaryDirectory();
        var configuration = CreateConfiguration(directory.Path, includeTeaBox: true);
        var storeWithWorkspace = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateUnconfiguredSettingsSnapshot() with
            {
                PerforceWorkspace = new TeaBoxFieldValue("existing-client", null, null)
            }
        };
        var workspaceRouter = CreateRouter(
            configuration,
            new RecordingProcessLauncher(),
            settingsStore: storeWithWorkspace);
        Assert.Null(workspaceRouter.GetInitialWorkspaceSetupProjectId());

        var storeWithConnection = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateUnconfiguredSettingsSnapshot(),
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", "p4.example:1666", "dev-user")]
        };
        var connectionRouter = CreateRouter(configuration, new RecordingProcessLauncher(), settingsStore: storeWithConnection);
        Assert.Null(connectionRouter.GetInitialWorkspaceSetupProjectId());
    }

    [Fact]
    public void Initial_workspace_setup_ignores_other_projects_and_stream_projects()
    {
        using var directory = new TemporaryDirectory();
        var unrelatedStore = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateUnconfiguredSettingsSnapshot(),
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Other Project", "p4.example:1666", "dev-user")]
        };
        var unrelatedRouter = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: unrelatedStore);
        Assert.Equal("project-a", unrelatedRouter.GetInitialWorkspaceSetupProjectId());

        var streamRouter = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true, perforceStream: "//depot/main"),
            new RecordingProcessLauncher(),
            settingsStore: new RecordingTeaBoxProjectSettingsStore
            {
                Snapshot = CreateUnconfiguredSettingsSnapshot()
            });
        Assert.Null(streamRouter.GetInitialWorkspaceSetupProjectId());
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
        var loginService = CreateSuccessfulPerforceLoginService();
        var router = CreateRouter(
            configuration,
            processLauncher,
            settingsStore: store,
            perforceLoginService: loginService);
        var sessionId = await ConnectWorkspaceSetupAsync(router, server, user);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-open-new",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user)
        {
            NativeWorkspaceSetupSessionId = sessionId
        });

        Assert.True(response.Success, response.Error);
        Assert.Equal(["-p", server, "-u", user], processLauncher.LastPlan!.Arguments);
        Assert.DoesNotContain("-c", processLauncher.LastPlan.Arguments);
    }

    [Fact]
    public async Task Workspace_open_p4v_allows_a_temporary_connection_from_its_native_setup_session()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example:1666";
        const string user = "fixture-user";
        var store = new RecordingTeaBoxProjectSettingsStore();
        var loginService = new RecordingPerforceLoginService
        {
            Result = new PerforceLoginResult(true, "Perforce login succeeded.")
        };
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path),
            processLauncher,
            settingsStore: store,
            perforceLoginService: loginService);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");
        var login = await router.ConnectFirstUsePerforceAsync(
            sessionId,
            "project-a",
            server,
            user,
            "synthetic-password");
        Assert.True(login.Succeeded);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-open-first-use",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user,
            PerforceWorkspaceNameSuggestion: "fixture_new")
        {
            NativeWorkspaceSetupSessionId = sessionId
        });

        Assert.True(response.Success, response.Error);
        Assert.Equal(["-p", server, "-u", user], processLauncher.LastPlan!.Arguments);
        Assert.Equal(0, store.ImportCalls);
    }

    [Fact]
    public async Task Native_first_use_create_requires_connect_before_opening_p4v()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4-rnd-mil:1936";
        var user = Environment.UserName;
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateUnconfiguredSettingsSnapshot()
        };
        var loginService = CreateSuccessfulPerforceLoginService();
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path, perforceServer: server),
            processLauncher,
            settingsStore: store,
            perforceLoginService: loginService);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");
        LauncherRequest CreateRequest() => new(
            "native-first-use-create",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user,
            PerforceWorkspaceNameSuggestion: "mgentile_ProjectA")
        {
            NativeWorkspaceSetupSessionId = sessionId
        };

        var responseBeforeConnect = await router.OpenFirstUsePerforceWorkspaceAsync(CreateRequest(), sessionId);
        Assert.False(responseBeforeConnect.Success);
        Assert.Contains("Connect", responseBeforeConnect.Error ?? string.Empty);
        Assert.Equal(0, processLauncher.LaunchCalls);

        var connectResponse = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, user, "synthetic-password");
        Assert.True(connectResponse.Succeeded, connectResponse.StatusMessage);
        var response = await router.OpenFirstUsePerforceWorkspaceAsync(CreateRequest(), sessionId);

        Assert.True(response.Success, response.Error);
        Assert.Equal(1, loginService.LoginCalls);
        Assert.Equal(["-p", server, "-u", user], processLauncher.LastPlan!.Arguments);
        Assert.Equal(0, store.ImportCalls);

        var bridgeResponse = await router.HandleMessageAsync(JsonSerializer.Serialize(new
        {
            requestId = "bridge-first-use-create",
            type = "teabox-workspace-open",
            projectId = "project-a",
            perforceServer = server,
            perforceUserName = user,
            perforceWorkspaceNameSuggestion = "mgentile_ProjectA"
        }));
        Assert.False(bridgeResponse.Success);
        Assert.Equal(1, processLauncher.LaunchCalls);
    }

    [Fact]
    public async Task Native_saved_profile_username_override_requires_connect_before_p4v_create()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4-rnd-mil:1936";
        const string savedUser = "gents";
        const string overrideUser = "mgentile";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, savedUser)]
        };
        var loginService = CreateSuccessfulPerforceLoginService();
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path, perforceServer: server),
            processLauncher,
            settingsStore: store,
            perforceLoginService: loginService);
        var selection = await router.HandleAsync(new LauncherRequest(
            "select-saved-profile-for-override",
            "teabox-workspace-connection-select",
            "project-a",
            PerforceServer: server,
            PerforceUserName: savedUser));
        Assert.True(selection.Success, selection.Error);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");
        LauncherRequest CreateRequest() => new(
            "native-saved-profile-override-create",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: overrideUser,
            PerforceWorkspaceNameSuggestion: "mgentile_ProjectA")
        {
            NativeWorkspaceSetupSessionId = sessionId
        };

        var responseBeforeConnect = await router.OpenFirstUsePerforceWorkspaceAsync(CreateRequest(), sessionId);
        Assert.False(responseBeforeConnect.Success);
        Assert.Contains("Connect", responseBeforeConnect.Error ?? string.Empty);
        Assert.Equal(0, processLauncher.LaunchCalls);

        var connectResponse = await router.ConnectFirstUsePerforceAsync(
            sessionId, "project-a", server, overrideUser, "override-password");
        Assert.True(connectResponse.Succeeded, connectResponse.StatusMessage);
        var response = await router.OpenFirstUsePerforceWorkspaceAsync(CreateRequest(), sessionId);

        Assert.True(response.Success, response.Error);
        Assert.Equal(1, loginService.LoginCalls);
        Assert.Equal(overrideUser, loginService.LastCredentials?.PerforceUserName);
        Assert.Equal(["-p", server, "-u", overrideUser], processLauncher.LastPlan!.Arguments);
        Assert.Equal(0, store.ImportCalls);
    }

    [Fact]
    public async Task Native_saved_profile_username_override_rejects_invalid_context()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4-rnd-mil:1936";
        const string savedUser = "gents";
        const string overrideUser = "mgentile";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, savedUser)]
        };
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path, perforceServer: server),
            processLauncher,
            settingsStore: store);
        var selection = await router.HandleAsync(new LauncherRequest(
            "select-saved-profile-for-invalid-context",
            "teabox-workspace-connection-select",
            "project-a",
            PerforceServer: server,
            PerforceUserName: savedUser));
        Assert.True(selection.Success, selection.Error);
        var sessionId = router.BeginWorkspaceSetupSession("project-a");
        LauncherRequest CreateRequest(string requestId, string requestServer, string requestSession) => new(
            requestId,
            "teabox-workspace-open",
            "project-a",
            PerforceServer: requestServer,
            PerforceUserName: overrideUser,
            PerforceWorkspaceNameSuggestion: "mgentile_ProjectA")
        {
            NativeWorkspaceSetupSessionId = requestSession
        };

        var unrelatedServer = await router.OpenFirstUsePerforceWorkspaceAsync(
            CreateRequest("override-unrelated-server", "p4-other:1666", sessionId),
            sessionId);
        var invalidSession = await router.OpenFirstUsePerforceWorkspaceAsync(
            CreateRequest("override-invalid-session", server, "forged-session"),
            "forged-session");
        var bridgeRequest = await router.HandleMessageAsync(JsonSerializer.Serialize(new
        {
            requestId = "bridge-saved-profile-override",
            type = "teabox-workspace-open",
            projectId = "project-a",
            perforceServer = server,
            perforceUserName = overrideUser,
            perforceWorkspaceNameSuggestion = "mgentile_ProjectA"
        }));

        Assert.False(unrelatedServer.Success);
        Assert.False(invalidSession.Success);
        Assert.False(bridgeRequest.Success);
        Assert.Equal(0, processLauncher.LaunchCalls);
    }

    [Fact]
    public async Task Workspace_open_p4v_uses_detected_path_when_project_path_is_stale()
    {
        using var directory = new TemporaryDirectory();
        const string server = "p4.example:1666";
        const string user = "fixture-user";
        var detectedDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "installed"));
        var detectedP4v = Path.Combine(detectedDirectory.FullName, "p4v.exe");
        File.WriteAllBytes(detectedP4v, []);
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Project A", server, user)]
        };
        var processLauncher = new RecordingProcessLauncher();
        var formAutomation = new RecordingP4vWorkspaceFormAutomation();
        var loginService = CreateSuccessfulPerforceLoginService();
        var router = CreateRouter(
            CreatePerforceConfiguration(
                directory.Path,
                p4vExecutable: Path.Combine(directory.Path, "stale", "p4v.exe")),
            processLauncher,
            settingsStore: store,
            perforceLoginService: loginService,
            testMode: false,
            p4vWorkspaceFormAutomation: formAutomation,
            perforceToolLocator: new FixedPerforceToolLocator(
                new PerforceToolAvailability(null, detectedP4v)));
        var sessionId = await ConnectWorkspaceSetupAsync(router, server, user);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-open-detected-p4v",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user)
        {
            NativeWorkspaceSetupSessionId = sessionId
        });

        Assert.True(response.Success, response.Error);
        Assert.Equal(detectedP4v, processLauncher.LastPlan!.Executable);
        Assert.Equal(detectedDirectory.FullName, processLauncher.LastPlan.WorkingDirectory);
    }

    [Fact]
    public void ResolveConfiguredPerforceExecutable_uses_an_existing_project_configured_path()
    {
        using var directory = new TemporaryDirectory();
        var configuredDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "custom-perforce"));
        var configuredP4v = Path.Combine(configuredDirectory.FullName, "p4v.exe");
        File.WriteAllBytes(configuredP4v, []);
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path, p4vExecutable: configuredP4v),
            new RecordingProcessLauncher());

        Assert.Equal(configuredP4v, router.ResolveConfiguredPerforceExecutable("project-a"));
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
        var loginService = CreateSuccessfulPerforceLoginService();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path, Array.Empty<string>()),
            processLauncher,
            settingsStore: store,
            perforceLoginService: loginService);
        var sessionId = await ConnectWorkspaceSetupAsync(router, server, user);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-open-empty-arguments",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user)
        {
            NativeWorkspaceSetupSessionId = sessionId
        });

        Assert.True(response.Success, response.Error);
        Assert.Equal(["-p", server, "-u", user], processLauncher.LastPlan!.Arguments);
    }

    [Fact]
    public async Task Launch_p4v_uses_password_free_connection_settings_instead_of_general_settings_load()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "playlists"));
        const string server = "p4.password-free:1666";
        const string user = "password-free-user";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            LoadException = new InvalidOperationException("General settings Load must not be used."),
            ConnectionSettings = new TeaBoxPerforceConnectionSettings(
                new TeaBoxFieldValue(server, null, null),
                new TeaBoxFieldValue(user, null, null),
                new TeaBoxFieldValue(null, null, null))
        };
        var processLauncher = new RecordingProcessLauncher();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path, ["-p", "{PerforceServer}", "-u", "{PerforceUserName}"]),
            processLauncher,
            settingsStore: store);

        var response = await router.HandleAsync(
            new LauncherRequest("dashboard-password-free-load", "launch", "project-a", "button:open-perforce"));

        Assert.True(response.Success, response.Error);
        Assert.Equal(["-p", server, "-u", user], processLauncher.LastPlan!.Arguments);
        Assert.Equal(0, store.LoadCalls);
        Assert.Equal(1, store.LoadPerforceConnectionSettingsCalls);
        Assert.Equal(0, store.PerforceCredentialsLoadCalls);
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
        Assert.Equal(["-p", server, "-u", user, "-c", "dev_workspace"], processLauncher.LastPlan!.Arguments);
    }

    [Fact]
    public async Task Launch_p4v_switches_to_the_saved_workspace_using_the_selected_connection()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "playlists"));
        const string savedServer = "p4.saved:1666";
        const string savedUser = "saved-user";
        const string selectedServer = "p4.selected:1936";
        const string selectedUser = "selected-user";
        const string workspace = "project-client";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateSettingsSnapshot() with
            {
                PerforceServer = new TeaBoxFieldValue(savedServer, null, null),
                PerforceUserName = new TeaBoxFieldValue(savedUser, null, null),
                PerforceWorkspace = new TeaBoxFieldValue(workspace, null, null)
            },
            PerforceConnections =
            [
                new TeaBoxPerforceConnectionProfile("Saved", savedServer, savedUser),
                new TeaBoxPerforceConnectionProfile("Selected", selectedServer, selectedUser)
            ]
        };
        var processLauncher = new RecordingProcessLauncher();
        var formAutomation = new RecordingP4vWorkspaceFormAutomation();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path),
            processLauncher,
            settingsStore: store,
            testMode: false,
            p4vWorkspaceFormAutomation: formAutomation);

        var selectionResponse = await router.HandleAsync(new LauncherRequest(
            "select-connection-for-dashboard-switch",
            "teabox-workspace-connection-select",
            "project-a",
            PerforceServer: selectedServer,
            PerforceUserName: selectedUser));
        var launchResponse = await router.HandleAsync(
            new LauncherRequest("dashboard-switch-saved-workspace", "launch", "project-a", "button:open-perforce"));

        Assert.True(selectionResponse.Success, selectionResponse.Error);
        Assert.True(launchResponse.Success, launchResponse.Error);
        Assert.Equal(["-p", selectedServer, "-u", selectedUser, "-c", workspace], processLauncher.LastPlan!.Arguments);
        Assert.Empty(processLauncher.LastPlan.EnvironmentVariables);
        var switchRequest = Assert.Single(formAutomation.Requests);
        Assert.Equal(123, switchRequest.ProcessId);
        Assert.Equal(selectedServer, switchRequest.PerforceServer);
        Assert.Equal(selectedUser, switchRequest.PerforceUserName);
        Assert.Equal(P4vWorkspaceFormAction.Switch, switchRequest.Action);
        Assert.Equal(workspace, switchRequest.WorkspaceName);
        Assert.Null(switchRequest.WorkspaceRoot);
        Assert.Equal(0, store.SaveCalls);
        Assert.Equal(0, store.ImportCalls);
    }

    [Fact]
    public async Task Launch_p4v_without_a_saved_workspace_uses_connection_only_and_skips_automation()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "playlists"));
        const string server = "p4.selected:1936";
        const string user = "selected-user";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateSettingsSnapshot() with
            {
                PerforceServer = new TeaBoxFieldValue("p4.saved:1666", null, null),
                PerforceUserName = new TeaBoxFieldValue("saved-user", null, null),
                PerforceWorkspace = new TeaBoxFieldValue(null, null, null)
            },
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Selected", server, user)]
        };
        var processLauncher = new RecordingProcessLauncher();
        var formAutomation = new RecordingP4vWorkspaceFormAutomation();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path),
            processLauncher,
            settingsStore: store,
            testMode: false,
            p4vWorkspaceFormAutomation: formAutomation);

        var selectionResponse = await router.HandleAsync(new LauncherRequest(
            "select-connection-without-workspace",
            "teabox-workspace-connection-select",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user));
        var launchResponse = await router.HandleAsync(
            new LauncherRequest("dashboard-p4v-without-workspace", "launch", "project-a", "button:open-perforce"));

        Assert.True(selectionResponse.Success, selectionResponse.Error);
        Assert.True(launchResponse.Success, launchResponse.Error);
        Assert.Equal(["-p", server, "-u", user], processLauncher.LastPlan!.Arguments);
        Assert.Empty(formAutomation.Requests);
        Assert.Equal(0, store.SaveCalls);
        Assert.Equal(0, store.ImportCalls);
    }

    [Fact]
    public async Task Launch_p4v_uses_switch_automation_only_when_a_saved_workspace_exists()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "playlists"));
        const string server = "p4.selected:1936";
        const string user = "selected-user";
        const string workspace = "project-client";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateSettingsSnapshot() with
            {
                PerforceServer = new TeaBoxFieldValue(server, null, null),
                PerforceUserName = new TeaBoxFieldValue(user, null, null),
                PerforceWorkspace = new TeaBoxFieldValue(workspace, null, null)
            },
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Selected", server, user)]
        };
        var processLauncher = new RecordingProcessLauncher();
        var formAutomation = new RecordingP4vWorkspaceFormAutomation();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path),
            processLauncher,
            settingsStore: store,
            testMode: false,
            p4vWorkspaceFormAutomation: formAutomation);

        var firstLaunch = await router.HandleAsync(
            new LauncherRequest("dashboard-direct-client-first", "launch", "project-a", "button:open-perforce"));
        Assert.True(firstLaunch.Success, firstLaunch.Error);
        Assert.Equal(["-p", server, "-u", user, "-c", workspace], processLauncher.LastPlan!.Arguments);

        store.Snapshot = store.Snapshot with
        {
            PerforceWorkspace = new TeaBoxFieldValue(null, null, null)
        };
        var connectionOnlyLaunch = await router.HandleAsync(
            new LauncherRequest("dashboard-connection-only-second", "launch", "project-a", "button:open-perforce"));

        Assert.True(connectionOnlyLaunch.Success, connectionOnlyLaunch.Error);
        Assert.Equal(2, processLauncher.LaunchCalls);
        Assert.Equal(["-p", server, "-u", user], processLauncher.LastPlan!.Arguments);
        Assert.Empty(processLauncher.LastPlan.EnvironmentVariables);
        var switchRequest = Assert.Single(formAutomation.Requests);
        Assert.Equal(P4vWorkspaceFormAction.Switch, switchRequest.Action);
        Assert.Equal(workspace, switchRequest.WorkspaceName);
    }

    [Fact]
    public async Task Dashboard_p4v_launch_waits_for_workspace_selection_without_blocking_other_launches()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "playlists"));
        const string server = "p4.selected:1936";
        const string user = "selected-user";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateSettingsSnapshot() with
            {
                PerforceServer = new TeaBoxFieldValue(server, null, null),
                PerforceUserName = new TeaBoxFieldValue(user, null, null),
                PerforceWorkspace = new TeaBoxFieldValue("project-client", null, null)
            },
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Selected", server, user)]
        };
        var processLauncher = new RecordingProcessLauncher();
        var formAutomation = new GatedP4vWorkspaceFormAutomation();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path, includeEditorButton: true),
            processLauncher,
            settingsStore: store,
            testMode: false,
            p4vWorkspaceFormAutomation: formAutomation);

        var p4vResponseTask = router.HandleAsync(
            new LauncherRequest("dashboard-direct-launch", "launch", "project-a", "button:open-perforce"));
        await formAutomation.AutomationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var editorLaunch = await router.HandleAsync(
                new LauncherRequest("editor-after-dashboard-launch", "launch", "project-a", "button:editor"))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(editorLaunch.Success, editorLaunch.Error);
        Assert.False(p4vResponseTask.IsCompleted);
        Assert.Equal(2, processLauncher.LaunchCalls);
        formAutomation.ReleaseAutomation.SetResult(true);
        var p4vResponse = await p4vResponseTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(p4vResponse.Success, p4vResponse.Error);
        var switchRequest = Assert.Single(formAutomation.Requests);
        Assert.Equal(P4vWorkspaceFormAction.Switch, switchRequest.Action);
        Assert.Equal("project-client", switchRequest.WorkspaceName);
    }

    [Fact]
    public async Task Launch_p4v_rejects_conflicting_saved_workspace_before_launch_or_settings_writes()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "playlists"));
        const string server = "p4.selected:1936";
        const string user = "selected-user";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateSettingsSnapshot() with
            {
                PerforceServer = new TeaBoxFieldValue(server, null, null),
                PerforceUserName = new TeaBoxFieldValue(user, null, null),
                PerforceWorkspace = new TeaBoxFieldValue(null, "branch-client", "project-options-client")
            },
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Selected", server, user)]
        };
        var processLauncher = new RecordingProcessLauncher();
        var formAutomation = new RecordingP4vWorkspaceFormAutomation();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path),
            processLauncher,
            settingsStore: store,
            testMode: false,
            p4vWorkspaceFormAutomation: formAutomation);

        var launchResponse = await router.HandleAsync(
            new LauncherRequest("dashboard-conflicting-workspace", "launch", "project-a", "button:open-perforce"));

        Assert.False(launchResponse.Success);
        Assert.Contains("conflict", launchResponse.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, processLauncher.LaunchCalls);
        Assert.Empty(formAutomation.Requests);
        Assert.Equal(0, store.SaveCalls);
        Assert.Equal(0, store.ImportCalls);
    }

    [Fact]
    public async Task Launch_p4v_reports_switch_automation_failure_without_writing_teabox_settings()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "playlists"));
        const string server = "p4.selected:1936";
        const string user = "selected-user";
        const string workspace = "project-client";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateSettingsSnapshot() with
            {
                PerforceServer = new TeaBoxFieldValue(server, null, null),
                PerforceUserName = new TeaBoxFieldValue(user, null, null),
                PerforceWorkspace = new TeaBoxFieldValue(workspace, null, null)
            },
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Selected", server, user)]
        };
        var formAutomation = new RecordingP4vWorkspaceFormAutomation
        {
            AutomationException = new P4vWorkspaceFormAutomationException(
                "P4V could not switch to the selected workspace.")
        };
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path),
            new RecordingProcessLauncher(),
            settingsStore: store,
            testMode: false,
            p4vWorkspaceFormAutomation: formAutomation);

        var launchResponse = await router.HandleAsync(
            new LauncherRequest("dashboard-switch-failure", "launch", "project-a", "button:open-perforce"));

        Assert.False(launchResponse.Success);
        Assert.Equal("P4V could not switch to the selected workspace.", launchResponse.Error);
        var switchRequest = Assert.Single(formAutomation.Requests);
        Assert.Equal(P4vWorkspaceFormAction.Switch, switchRequest.Action);
        Assert.Equal(workspace, switchRequest.WorkspaceName);
        Assert.Equal(0, store.SaveCalls);
        Assert.Equal(0, store.ImportCalls);
    }

    [Fact]
    public async Task Launch_p4v_test_mode_does_not_run_workspace_switch_automation()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "playlists"));
        const string server = "p4.selected:1936";
        const string user = "selected-user";
        var store = new RecordingTeaBoxProjectSettingsStore
        {
            Snapshot = CreateSettingsSnapshot() with
            {
                PerforceServer = new TeaBoxFieldValue(server, null, null),
                PerforceUserName = new TeaBoxFieldValue(user, null, null),
                PerforceWorkspace = new TeaBoxFieldValue("project-client", null, null)
            },
            PerforceConnections = [new TeaBoxPerforceConnectionProfile("Selected", server, user)]
        };
        var processLauncher = new RecordingProcessLauncher();
        var formAutomation = new RecordingP4vWorkspaceFormAutomation();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path),
            processLauncher,
            settingsStore: store,
            p4vWorkspaceFormAutomation: formAutomation);

        var launchResponse = await router.HandleAsync(
            new LauncherRequest("dashboard-switch-test-mode", "launch", "project-a", "button:open-perforce"));

        Assert.True(launchResponse.Success, launchResponse.Error);
        Assert.True(processLauncher.LastTestMode);
        Assert.Equal(["-p", server, "-u", user, "-c", "project-client"], processLauncher.LastPlan!.Arguments);
        Assert.Empty(formAutomation.Requests);
        Assert.Equal(0, store.SaveCalls);
        Assert.Equal(0, store.ImportCalls);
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
        var loginService = CreateSuccessfulPerforceLoginService();
        var router = CreateRouter(
            CreatePerforceConfiguration(
                directory.Path,
                perforceWorkspaceRoot: rootTemplate,
                perforceView: "//depot/... //{Workspace}/..."),
            processLauncher,
            settingsStore: store,
            perforceLoginService: loginService,
            p4vWorkspaceFormAutomation: formAutomation,
            testMode: false);
        var sessionId = await ConnectWorkspaceSetupAsync(router, server, user);

        var expectedName = PerforceWorkspaceDefaults.CreateSuggestedWorkspaceNameForProjectUser(
            user, "Project A");
        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-open-create-form",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user,
            PerforceWorkspaceNameSuggestion: expectedName)
        {
            NativeWorkspaceSetupSessionId = sessionId
        });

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
        var loginService = CreateSuccessfulPerforceLoginService();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path),
            processLauncher,
            settingsStore: store,
            perforceLoginService: loginService,
            workspaceCatalog: catalog,
            testMode: false,
            p4vWorkspaceFormAutomation: formAutomation);
        var sessionId = await ConnectWorkspaceSetupAsync(router, server, user);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-open-existing",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user,
            PerforceWorkspace: workspace)
        {
            NativeWorkspaceSetupSessionId = sessionId
        });

        Assert.True(response.Success, response.Error);
        Assert.Equal(1, catalog.ReadCalls);
        Assert.Equal(workspace, catalog.LastWorkspace);
        Assert.Equal(["-p", server, "-u", user, "-c", workspace], processLauncher.LastPlan!.Arguments);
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
        var loginService = CreateSuccessfulPerforceLoginService();
        var router = CreateRouter(
            CreatePerforceConfiguration(directory.Path),
            processLauncher,
            settingsStore: store,
            perforceLoginService: loginService);
        var sessionId = await ConnectWorkspaceSetupAsync(router, server, user);

        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-open-process-failure",
            "teabox-workspace-open",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user)
        {
            NativeWorkspaceSetupSessionId = sessionId
        });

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
        var loginService = CreateSuccessfulPerforceLoginService();
        var router = CreateRouter(
            CreateConfiguration(directory.Path, includeTeaBox: true),
            new RecordingProcessLauncher(),
            settingsStore: store,
            perforceLoginService: loginService,
            workspaceProvisioner: workspaceProvisioner,
            workspaceCatalog: catalog,
            launcherRoot: Path.Combine(directory.Path, "Launcher"),
            testMode: false);
        var sessionId = await ConnectWorkspaceSetupAsync(router, server, user);

        var progress = new RecordingWorkspaceSetupProgress();
        var response = await router.HandleAsync(new LauncherRequest(
            "workspace-import",
            "teabox-workspace-import",
            "project-a",
            PerforceServer: server,
            PerforceUserName: user,
            PerforceWorkspace: client)
        {
            NativeWorkspaceSetupSessionId = sessionId
        }, workspaceProgress: progress);

        Assert.True(response.Success, response.Error);
        Assert.Equal(1, catalog.ReadCalls);
        Assert.Equal(1, store.ImportCalls);
        Assert.Equal(1, workspaceProvisioner.RecordImportedCalls);
        Assert.Equal("//depot/imported/... //{Workspace}/...", store.ImportedWorkspaceSpec!.View);
        Assert.Equal(1, workspaceProvisioner.Calls);
        Assert.Equal("//depot/imported/... //{Workspace}/...", workspaceProvisioner.WorkspaceView);
        Assert.Equal([PerforceWorkspaceProvisionPhase.InitialSyncStarted], progress.Values);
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
    public async Task LaunchReportsOutputForOperationId()
    {
        using var directory = new TemporaryDirectory();
        var configuration = CreateConfiguration(directory.Path);
        var processLauncher = new RecordingProcessLauncher
        {
            OutputUpdates =
            [
                new ProcessOutputUpdate(ProcessOutputStream.StandardOutput, "safe output"),
                new ProcessOutputUpdate(null, string.Empty, IsComplete: true)
            ]
        };
        var router = CreateRouter(configuration, processLauncher, testMode: false);
        var outputProgress = new RecordingOperationOutputProgress();

        var response = await router.HandleAsync(
            new LauncherRequest("launch-1", "launch", "project-a", "button:editor", OperationId: "operation-1"),
            operationOutput: outputProgress);

        Assert.True(response.Success, response.Error);
        Assert.Collection(
            outputProgress.Events,
            outputEvent =>
            {
                Assert.Equal("operation-output", outputEvent.EventType);
                Assert.Equal("operation-1", outputEvent.OperationId);
                Assert.Equal("standardOutput", outputEvent.Stream);
                Assert.Equal("safe output", outputEvent.Text);
                Assert.False(outputEvent.IsComplete);
            },
            outputEvent =>
            {
                Assert.Equal("operation-1", outputEvent.OperationId);
                Assert.Null(outputEvent.Stream);
                Assert.Equal(string.Empty, outputEvent.Text);
                Assert.True(outputEvent.IsComplete);
            });
        Assert.DoesNotContain("arguments", JsonSerializer.Serialize(outputProgress.Events), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", JsonSerializer.Serialize(outputProgress.Events), StringComparison.OrdinalIgnoreCase);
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
    public async Task Launch_p4v_passes_saved_workspace_without_exposing_passwords()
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
        Assert.Equal(0, settingsStore.LoadCalls);
        Assert.Equal(1, settingsStore.LoadPerforceConnectionSettingsCalls);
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
        string? perforceView = null,
        string? p4vExecutable = null,
        bool includeEditorButton = false)
    {
        var teaBoxExecutable = Path.Combine(directory, "teabox.exe");
        File.WriteAllBytes(teaBoxExecutable, []);
        var buttons = new List<ProjectButtonConfig>
        {
            new()
            {
                Id = "open-perforce",
                Label = "Open P4V",
                Executable = p4vExecutable ?? "C:\\Program Files\\Perforce\\p4v.exe",
                Arguments = arguments ?? new[] { "-p", "{PerforceServer}", "-u", "{PerforceUserName}", "-c", "{PerforceWorkspace}" },
                WorkingDirectory = directory
            }
        };
        if (includeEditorButton)
        {
            buttons.Add(new ProjectButtonConfig
            {
                Id = "editor",
                Label = "Open Editor",
                Executable = Path.Combine(directory, "editor.exe"),
                Arguments = ["--safe"],
                WorkingDirectory = directory
            });
        }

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
                    Buttons = buttons
                }
            ]
        };
    }

    private static RecordingPerforceLoginService CreateSuccessfulPerforceLoginService() => new()
    {
        Result = new PerforceLoginResult(true, "Perforce login succeeded.")
    };

    private static async Task<string> ConnectWorkspaceSetupAsync(
        LauncherMessageRouter router,
        string server,
        string user)
    {
        var sessionId = router.BeginWorkspaceSetupSession("project-a");
        var result = await router.ConnectFirstUsePerforceAsync(
            sessionId,
            "project-a",
            server,
            user,
            "synthetic-password");
        Assert.True(result.Succeeded, result.StatusMessage);
        return sessionId;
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
        IP4vWorkspaceFormAutomation? p4vWorkspaceFormAutomation = null,
        IPerforceToolLocator? perforceToolLocator = null) =>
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
            p4vWorkspaceFormAutomation: p4vWorkspaceFormAutomation,
            perforceToolLocator: perforceToolLocator);

    private static LauncherConfiguration CreateConfiguration(
        string directory,
        string projectName = "Project A",
        bool includeTeaBox = false,
        string? perforceStream = null,
        string? perforceView = null,
        string? perforceServer = null,
        string? perforceUserName = null,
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
                perforceUserName: perforceUserName,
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
        string? perforceUserName = null,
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
            PerforceUserName = perforceUserName,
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

    private static TeaBoxProjectSettingsSnapshot CreateUnconfiguredSettingsSnapshot(string projectName = "Project A") =>
        new(
            projectName,
            new TeaBoxFieldValue(null, null, null),
            new TeaBoxFieldValue(null, null, null),
            new TeaBoxFieldValue(null, null, null),
            new TeaBoxFieldValue(null, null, null),
            projectName,
            "Engine",
            TeaBoxEngineFolderRole.NonProgrammer,
            TeaBoxPasswordState.Missing);

    private static JsonElement GetPayload(LauncherResponse response)
    {
        Assert.True(response.Payload.HasValue);
        return response.Payload!.Value;
    }

    private sealed class RecordingTeaBoxProjectSettingsStore : ITeaBoxProjectSettingsStore
    {
        public TeaBoxProjectSettingsSnapshot Snapshot { get; set; } = CreateSettingsSnapshot();

        public TeaBoxProjectSettingsSnapshot? SaveResult { get; set; }

        public TeaBoxPerforceConnectionSettings? ConnectionSettings { get; set; }

        public Exception? LoadException { get; set; }

        public Exception? SaveException { get; set; }

        public int LoadCalls { get; private set; }

        public int LoadPerforceConnectionSettingsCalls { get; private set; }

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

        public TeaBoxPerforceCredentials LoadPerforceConnectionCredentials(ProjectConfig project) =>
            LoadPerforceCredentials(project);

        public TeaBoxProjectSettingsSnapshot Load(ProjectConfig project)
        {
            LoadCalls++;
            LoadedProject = project;
            if (LoadException is not null)
                throw LoadException;

            return Snapshot;
        }

        public TeaBoxPerforceConnectionSettings LoadPerforceConnectionSettings(ProjectConfig project)
        {
            LoadPerforceConnectionSettingsCalls++;
            return ConnectionSettings ?? new TeaBoxPerforceConnectionSettings(
                Snapshot.PerforceServer,
                Snapshot.PerforceUserName,
                Snapshot.PerforceWorkspace);
        }

        public TeaBoxProjectSettingsSnapshot ImportPerforceWorkspace(
            ProjectConfig project,
            string server,
            string userName,
            PerforceWorkspaceSpec workspaceSpec,
            string? firstUsePassword = null)
        {
            ImportedWorkspaceSpec = workspaceSpec;
            ImportedServer = server;
            ImportedUserName = userName;
            ImportedFirstUsePassword = firstUsePassword;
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

        public string? ImportedFirstUsePassword { get; private set; }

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

    private sealed class RecordingWorkspaceSetupProgress : IProgress<PerforceWorkspaceProvisionPhase>
    {
        public List<PerforceWorkspaceProvisionPhase> Values { get; } = [];

        public void Report(PerforceWorkspaceProvisionPhase value) => Values.Add(value);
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

        public int CreateOnlyCalls { get; private set; }

        public PerforceWorkspaceProvisionResult CreateOnlyResult { get; set; } = new(
            PerforceWorkspaceProvisionStatus.Failed,
            "Automatic workspace creation was not expected.");

        public string? SavedView { get; set; }

        public Task<PerforceWorkspaceProvisionResult> CreateWorkspaceOnlyAsync(
            ProjectConfig project,
            TeaBoxPerforceCredentials credentials,
            string launcherRoot,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CreateOnlyCalls++;
            Project = project;
            Credentials = credentials;
            LauncherRoot = launcherRoot;
            return Task.FromResult(CreateOnlyResult);
        }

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

        public Task<PerforceWorkspaceProvisionResult> EnsureImportedWorkspaceAsync(
            ProjectConfig project,
            TeaBoxPerforceCredentials credentials,
            string launcherRoot,
            string? workspaceView,
            CancellationToken cancellationToken = default,
            IProgress<PerforceWorkspaceProvisionPhase>? workspaceProgress = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            workspaceProgress?.Report(PerforceWorkspaceProvisionPhase.InitialSyncStarted);
            return EnsureWorkspaceAsync(project, credentials, launcherRoot, cancellationToken, workspaceView);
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

        public bool? LastIncludeWorkspaceContext { get; private set; }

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
            CancellationToken cancellationToken = default)
        {
            LastIncludeWorkspaceContext = includeWorkspaceContext;
            return LoginAsync(credentials, cancellationToken);
        }

        public void CompleteBlockedLogin() => _blockedResult.TrySetResult(Result);
    }

    private sealed class IdentityTeaBoxPasswordProtector : ITeaBoxPasswordProtector
    {
        public string Protect(string plaintext) => plaintext;

        public string Unprotect(string protectedValue) => protectedValue;
    }

    private sealed class GatedP4vWorkspaceFormAutomation : IP4vWorkspaceFormAutomation
    {
        private int _calls;

        public List<P4vWorkspaceFormRequest> Requests { get; } = [];

        public TaskCompletionSource<bool> AutomationStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> ReleaseAutomation { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task OpenWorkspaceFormAsync(
            P4vWorkspaceFormRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (Interlocked.Increment(ref _calls) == 1)
            {
                AutomationStarted.TrySetResult(true);
                await ReleaseAutomation.Task.WaitAsync(cancellationToken);
            }
        }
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

    private sealed class FixedPerforceToolLocator(PerforceToolAvailability availability) : IPerforceToolLocator
    {
        public PerforceToolAvailability Locate() => availability;

        public string? ResolveP4Executable() => availability.P4Executable;

        public string? ResolveP4vExecutable(string configuredPath) =>
            File.Exists(configuredPath) ? configuredPath : availability.P4vExecutable;
    }

    private sealed class RecordingProcessLauncher : IProcessLauncher
    {
        public int LaunchCalls { get; private set; }

        public LaunchPlan? LastPlan { get; private set; }

        public bool LastTestMode { get; private set; }

        public Exception? LaunchException { get; set; }

        public IReadOnlyList<ProcessOutputUpdate> OutputUpdates { get; set; } = [];

        public Task<LaunchResult> LaunchAsync(
            LaunchPlan plan,
            bool testMode,
            CancellationToken cancellationToken = default,
            IProgress<ProcessOutputUpdate>? outputProgress = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LaunchCalls++;
            LastPlan = plan;
            LastTestMode = testMode;
            if (LaunchException is not null)
                throw LaunchException;
            foreach (var update in OutputUpdates)
                outputProgress?.Report(update);

            return Task.FromResult(new LaunchResult(
                plan.Executable,
                plan.Arguments,
                plan.WorkingDirectory,
                testMode,
                testMode ? null : 123,
                testMode ? null : 0));
        }
    }

    private sealed class RecordingOperationOutputProgress : IProgress<LauncherOperationOutputEvent>
    {
        private readonly List<LauncherOperationOutputEvent> _events = [];

        public IReadOnlyList<LauncherOperationOutputEvent> Events => _events;

        public void Report(LauncherOperationOutputEvent value) => _events.Add(value);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "Launcher.App.Tests", Guid.NewGuid().ToString("N"));

        public TemporaryDirectory() => Directory.CreateDirectory(Path);

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
