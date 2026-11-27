using Launcher.App.Perforce;
using Launcher.App.Settings;
using Launcher.Core.Configuration;

namespace Launcher.App.Tests.Perforce;

public sealed class PerforceWorkspaceProvisionerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"launcher-p4-workspace-{Guid.NewGuid():N}");

    [Fact]
    public async Task EnsureWorkspaceAsync_creates_and_full_syncs_a_missing_stream_client_once()
    {
        Directory.CreateDirectory(_root);
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: false);
        var login = new FakePerforceLoginService();
        var provisioner = CreateProvisioner(runner, login);

        var result = await provisioner.EnsureWorkspaceAsync(
            CreateProject(),
            CreateCredentials(),
            Path.Combine(_root, "Launcher"),
            CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.CreatedAndSynced, result.Status);
        Assert.True(login.LastCredentials is not null);
        Assert.Equal("fixture-secret", login.LastCredentials.Password);
        Assert.Equal(
            ["clients", "client-template", "client-create", "client-existing", "sync"],
            runner.Calls.Select(static call => call.Kind).ToArray());
        var createdSpec = Assert.Single(runner.Calls, static call => call.Kind == "client-create").StandardInput;
        Assert.Contains($"Root: {Path.Combine(_root, "workspace")}", createdSpec, StringComparison.Ordinal);
        Assert.Contains("Stream: //depot/hurricane/main", createdSpec, StringComparison.Ordinal);
        var sync = Assert.Single(runner.Calls, static call => call.Kind == "sync");
        Assert.Equal("fixture-workspace", sync.Workspace);
        Assert.DoesNotContain("-f", sync.Arguments);
        Assert.DoesNotContain("fixture-secret", string.Join(" ", runner.Calls.SelectMany(static call => call.Arguments)));
        Assert.DoesNotContain("fixture-secret", string.Join("\n", runner.Calls.Select(static call => call.StandardInput ?? string.Empty)));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "state"), "*.json"));
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_performs_initial_sync_for_an_existing_stream_client_without_a_completed_marker()
    {
        Directory.CreateDirectory(_root);
        var credentials = CreateCredentials();
        var project = CreateProject();
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: true)
        {
            ExistingClientSpec = CreateClientSpec(credentials.WorkspaceRoot!, project.PerforceStream!),
            SyncAction = () => WriteUproject(project.Root!)
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var result = await provisioner.EnsureWorkspaceAsync(
            project,
            credentials,
            Path.Combine(_root, "Launcher"),
            cancellationToken: CancellationToken.None);
        var repeatResult = await provisioner.EnsureWorkspaceAsync(
            project,
            credentials,
            Path.Combine(_root, "Launcher"),
            cancellationToken: CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.ExistingAndSynced, result.Status);
        Assert.Equal(PerforceWorkspaceProvisionStatus.Existing, repeatResult.Status);
        Assert.Equal(1, runner.Calls.Count(static call => call.Kind == "sync"));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "state"), "*.json"));
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_creates_a_classic_client_with_the_editable_view_and_syncs_once()
    {
        Directory.CreateDirectory(_root);
        const string view = "//rnd/proto/unreal/... //{Workspace}/...";
        var credentials = CreateCredentials();
        var project = CreateProject(perforceStream: null, perforceView: view);
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: false)
        {
            ExistingClientSpec = CreateViewClientSpec(credentials.WorkspaceRoot!, "//old/... //fixture-workspace/old/..."),
            SyncAction = () => WriteUproject(project.Root!)
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var result = await provisioner.EnsureWorkspaceAsync(
            project,
            credentials,
            Path.Combine(_root, "Launcher"),
            workspaceView: view,
            cancellationToken: CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.CreatedAndSynced, result.Status);
        Assert.Equal(
            ["clients", "client-existing", "client-create", "client-existing", "sync"],
            runner.Calls.Select(static call => call.Kind).ToArray());
        var createdSpec = Assert.Single(runner.Calls, static call => call.Kind == "client-create").StandardInput;
        Assert.Contains("Client: fixture-workspace", createdSpec, StringComparison.Ordinal);
        Assert.Contains($"Root: {credentials.WorkspaceRoot}", createdSpec, StringComparison.Ordinal);
        Assert.Contains("//rnd/proto/unreal/... //fixture-workspace/...", createdSpec, StringComparison.Ordinal);
        Assert.DoesNotContain("Stream:", createdSpec, StringComparison.Ordinal);
        Assert.DoesNotContain("-f", Assert.Single(runner.Calls, static call => call.Kind == "sync").Arguments);
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_keeps_setup_pending_when_sync_does_not_create_the_project_file()
    {
        Directory.CreateDirectory(_root);
        const string view = "//rnd/proto/unreal/... //{Workspace}/...";
        var credentials = CreateCredentials();
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: false)
        {
            ExistingClientSpec = CreateViewClientSpec(credentials.WorkspaceRoot!, "//old/... //fixture-workspace/old/...")
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var result = await provisioner.EnsureWorkspaceAsync(
            CreateProject(perforceStream: null, perforceView: view),
            credentials,
            Path.Combine(_root, "Launcher"),
            workspaceView: view,
            cancellationToken: CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.SyncPending, result.Status);
        Assert.Contains("project", result.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "state"), "*.json"));
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_performs_the_first_sync_for_an_existing_client_with_missing_project_files()
    {
        Directory.CreateDirectory(_root);
        const string view = "//rnd/proto/unreal/... //{Workspace}/...";
        var credentials = CreateCredentials();
        var project = CreateProject(perforceStream: null, perforceView: view);
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: true)
        {
            ExistingClientSpec = CreateViewClientSpec(
                credentials.WorkspaceRoot!,
                "//rnd/proto/unreal/... //fixture-workspace/..."),
            SyncAction = () => WriteUproject(project.Root!)
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var result = await provisioner.EnsureWorkspaceAsync(
            project,
            credentials,
            Path.Combine(_root, "Launcher"),
            workspaceView: view,
            cancellationToken: CancellationToken.None);
        var repeatResult = await provisioner.EnsureWorkspaceAsync(
            project,
            credentials,
            Path.Combine(_root, "Launcher"),
            workspaceView: view,
            cancellationToken: CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.ExistingAndSynced, result.Status);
        Assert.Equal(PerforceWorkspaceProvisionStatus.Existing, repeatResult.Status);
        Assert.Equal(1, runner.Calls.Count(static call => call.Kind == "sync"));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "state"), "*.json"));
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_syncs_when_tea_box_save_created_only_the_project_directory()
    {
        Directory.CreateDirectory(_root);
        const string view = "//rnd/proto/unreal/... //{Workspace}/...";
        var credentials = CreateCredentials();
        var project = CreateProject(perforceStream: null, perforceView: view);
        Directory.CreateDirectory(project.Root!); // TeaBox settings save may create this before the first sync.
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: true)
        {
            ExistingClientSpec = CreateViewClientSpec(
                credentials.WorkspaceRoot!,
                "//rnd/proto/unreal/... //fixture-workspace/..."),
            SyncAction = () => WriteUproject(project.Root!)
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var result = await provisioner.EnsureWorkspaceAsync(
            project,
            credentials,
            Path.Combine(_root, "Launcher"),
            workspaceView: view,
            cancellationToken: CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.ExistingAndSynced, result.Status);
        Assert.Equal(["clients", "client-existing", "sync"], runner.Calls.Select(static call => call.Kind).ToArray());
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_resolves_an_unresolved_project_root_before_syncing_an_existing_client()
    {
        Directory.CreateDirectory(_root);
        const string view = "//rnd/proto/unreal/... //{Workspace}/...";
        var credentials = CreateCredentials();
        var project = new ProjectConfig
        {
            Id = "hurricane",
            Name = "Hurricane",
            RootTemplate = "{WorkspaceRoot}/project/Hurricane",
            PerforceStream = null,
            PerforceView = view
        };
        var projectRoot = Path.Combine(credentials.WorkspaceRoot!, "project", "Hurricane");
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: true)
        {
            ExistingClientSpec = CreateViewClientSpec(
                credentials.WorkspaceRoot!,
                "//rnd/proto/unreal/... //fixture-workspace/..."),
            SyncAction = () => WriteUproject(projectRoot)
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var result = await provisioner.EnsureWorkspaceAsync(
            project,
            credentials,
            Path.Combine(_root, "Launcher"),
            workspaceView: view,
            cancellationToken: CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.ExistingAndSynced, result.Status);
        Assert.Equal(["clients", "client-existing", "sync"], runner.Calls.Select(static call => call.Kind).ToArray());
    }

    [Fact]
    public async Task LoadSavedViewAsync_returns_the_saved_classic_view_without_perforce_commands()
    {
        Directory.CreateDirectory(_root);
        const string view = "//rnd/proto/unreal/... //{Workspace}/...";
        var credentials = CreateCredentials();
        var project = CreateProject(perforceStream: null, perforceView: view);
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: true)
        {
            ExistingClientSpec = CreateViewClientSpec(
                credentials.WorkspaceRoot!,
                "//rnd/proto/unreal/... //fixture-workspace/..."),
            SyncAction = () => WriteUproject(project.Root!)
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        await provisioner.EnsureWorkspaceAsync(
            project,
            credentials,
            Path.Combine(_root, "Launcher"),
            workspaceView: view,
            cancellationToken: CancellationToken.None);
        var callCount = runner.Calls.Count;

        var savedView = await provisioner.LoadSavedViewAsync(
            project.Id,
            credentials.PerforceServer,
            credentials.PerforceUserName,
            credentials.PerforceWorkspace);

        Assert.Equal("//rnd/proto/unreal/... //{Workspace}/...", savedView);
        Assert.Equal(callCount, runner.Calls.Count);
    }

    [Fact]
    public async Task LoadSavedViewAsync_returns_null_for_missing_or_stream_markers()
    {
        Directory.CreateDirectory(_root);
        var credentials = CreateCredentials();
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: false);
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        Assert.Null(await provisioner.LoadSavedViewAsync(
            "hurricane",
            credentials.PerforceServer,
            credentials.PerforceUserName,
            credentials.PerforceWorkspace));

        await provisioner.EnsureWorkspaceAsync(
            CreateProject(),
            credentials,
            Path.Combine(_root, "Launcher"),
            CancellationToken.None);

        Assert.Null(await provisioner.LoadSavedViewAsync(
            "hurricane",
            credentials.PerforceServer,
            credentials.PerforceUserName,
            credentials.PerforceWorkspace));
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_persists_a_custom_view_for_an_existing_populated_client()
    {
        Directory.CreateDirectory(_root);
        const string defaultView = "//rnd/proto/unreal/... //{Workspace}/...";
        const string customView = "//custom/depot/... //{Workspace}/...";
        var credentials = CreateCredentials();
        var projectRoot = Path.Combine(_root, "workspace", "Hurricane");
        Directory.CreateDirectory(projectRoot);
        File.WriteAllText(Path.Combine(projectRoot, "Hurricane.uproject"), "{}");
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: true)
        {
            ExistingClientSpec = CreateViewClientSpec(
                credentials.WorkspaceRoot!,
                "//custom/depot/... //fixture-workspace/...")
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var result = await provisioner.EnsureWorkspaceAsync(
            CreateProject(perforceStream: null, perforceView: defaultView),
            credentials,
            Path.Combine(_root, "Launcher"),
            workspaceView: customView,
            cancellationToken: CancellationToken.None);
        var savedView = await provisioner.LoadSavedViewAsync(
            "hurricane",
            credentials.PerforceServer,
            credentials.PerforceUserName,
            credentials.PerforceWorkspace);

        Assert.Equal(PerforceWorkspaceProvisionStatus.Existing, result.Status);
        Assert.Equal(customView, savedView);
        Assert.Equal(["clients", "client-existing"], runner.Calls.Select(static call => call.Kind).ToArray());
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "state"), "*.json"));
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_does_not_sync_an_existing_classic_client_when_project_files_are_present()
    {
        Directory.CreateDirectory(_root);
        const string view = "//rnd/proto/unreal/... //{Workspace}/...";
        var credentials = CreateCredentials();
        var projectRoot = Path.Combine(_root, "workspace", "Hurricane");
        Directory.CreateDirectory(projectRoot);
        File.WriteAllText(Path.Combine(projectRoot, "Hurricane.uproject"), "{}");
        File.WriteAllText(Path.Combine(projectRoot, "existing-project-file.txt"), "present");
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: true)
        {
            ExistingClientSpec = CreateViewClientSpec(
                credentials.WorkspaceRoot!,
                "//rnd/proto/unreal/... //fixture-workspace/...")
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var result = await provisioner.EnsureWorkspaceAsync(
            CreateProject(perforceStream: null, perforceView: view),
            credentials,
            Path.Combine(_root, "Launcher"),
            workspaceView: view,
            cancellationToken: CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.Existing, result.Status);
        Assert.Equal(["clients", "client-existing"], runner.Calls.Select(static call => call.Kind).ToArray());
    }

    [Theory]
    [InlineData("//rnd/proto/unreal/... //other-client/...")]
    [InlineData("//rnd/proto/unreal/... //fixture-workspace/../other/...")]
    [InlineData("//rnd/proto/unreal/... //fixture-workspace/...\nOwner: attacker")]
    public async Task EnsureWorkspaceAsync_rejects_unsafe_classic_views_before_login(string view)
    {
        Directory.CreateDirectory(_root);
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: false);
        var login = new FakePerforceLoginService();
        var provisioner = CreateProvisioner(runner, login);

        var result = await provisioner.EnsureWorkspaceAsync(
            CreateProject(perforceStream: null),
            CreateCredentials(),
            Path.Combine(_root, "Launcher"),
            workspaceView: view,
            cancellationToken: CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.Failed, result.Status);
        Assert.Empty(runner.Calls);
        Assert.Equal(0, login.LoginCalls);
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_does_not_modify_an_existing_classic_client_with_a_different_view()
    {
        Directory.CreateDirectory(_root);
        const string view = "//rnd/proto/unreal/... //{Workspace}/...";
        var credentials = CreateCredentials();
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: true)
        {
            ExistingClientSpec = CreateViewClientSpec(
                credentials.WorkspaceRoot!,
                "//rnd/proto/unreal/... //fixture-workspace/old/...")
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var result = await provisioner.EnsureWorkspaceAsync(
            CreateProject(perforceStream: null, perforceView: view),
            credentials,
            Path.Combine(_root, "Launcher"),
            workspaceView: view,
            cancellationToken: CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.Failed, result.Status);
        Assert.Equal(["clients", "client-existing"], runner.Calls.Select(static call => call.Kind).ToArray());
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_retries_a_failed_initial_sync_for_an_existing_classic_client()
    {
        Directory.CreateDirectory(_root);
        const string view = "//rnd/proto/unreal/... //{Workspace}/...";
        var credentials = CreateCredentials();
        var project = CreateProject(perforceStream: null, perforceView: view);
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: true)
        {
            ExistingClientSpec = CreateViewClientSpec(
                credentials.WorkspaceRoot!,
                "//rnd/proto/unreal/... //fixture-workspace/..."),
            SyncExitCodes = new Queue<int>([17, 0]),
            SyncAction = () => WriteUproject(project.Root!)
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var firstResult = await provisioner.EnsureWorkspaceAsync(
            project,
            credentials,
            Path.Combine(_root, "Launcher"),
            workspaceView: view,
            cancellationToken: CancellationToken.None);
        Directory.CreateDirectory(project.Root!);
        File.WriteAllText(Path.Combine(project.Root!, "Hurricane.uproject"), "{}");
        var secondResult = await provisioner.EnsureWorkspaceAsync(
            project,
            credentials,
            Path.Combine(_root, "Launcher"),
            workspaceView: view,
            cancellationToken: CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.SyncPending, firstResult.Status);
        Assert.Equal(PerforceWorkspaceProvisionStatus.ExistingAndSynced, secondResult.Status);
        Assert.Equal(2, runner.Calls.Count(static call => call.Kind == "sync"));
        Assert.DoesNotContain(runner.Calls, static call => call.Kind == "client-create");
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_leaves_an_existing_client_unchanged_and_does_not_sync()
    {
        Directory.CreateDirectory(_root);
        var credentials = CreateCredentials();
        var project = CreateProject();
        WriteUproject(project.Root!);
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: true)
        {
            ExistingClientSpec = CreateClientSpec(credentials.WorkspaceRoot!, "//depot/hurricane/main")
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var result = await provisioner.EnsureWorkspaceAsync(
            project,
            credentials,
            Path.Combine(_root, "Launcher"),
            CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.Existing, result.Status);
        Assert.Equal(["clients", "client-existing"], runner.Calls.Select(static call => call.Kind).ToArray());
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "state"), "*.json"));
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_retries_a_failed_first_sync_without_recreating_the_client()
    {
        Directory.CreateDirectory(_root);
        var credentials = CreateCredentials();
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: false)
        {
            SyncExitCodes = new Queue<int>([17, 0])
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var firstResult = await provisioner.EnsureWorkspaceAsync(
            CreateProject(),
            credentials,
            Path.Combine(_root, "Launcher"),
            CancellationToken.None);
        var secondResult = await provisioner.EnsureWorkspaceAsync(
            CreateProject(),
            credentials,
            Path.Combine(_root, "Launcher"),
            CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.SyncPending, firstResult.Status);
        Assert.Equal(PerforceWorkspaceProvisionStatus.ExistingAndSynced, secondResult.Status);
        Assert.Equal(1, runner.Calls.Count(static call => call.Kind == "client-create"));
        Assert.Equal(2, runner.Calls.Count(static call => call.Kind == "sync"));
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_rejects_a_workspace_root_that_contains_the_launcher_install()
    {
        Directory.CreateDirectory(_root);
        var credentials = CreateCredentials(workspaceRoot: _root);
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: false);
        var login = new FakePerforceLoginService();
        var provisioner = CreateProvisioner(runner, login);

        var result = await provisioner.EnsureWorkspaceAsync(
            CreateProject(),
            credentials,
            Path.Combine(_root, "Launcher"),
            CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.Failed, result.Status);
        Assert.Empty(runner.Calls);
        Assert.Equal(0, login.LoginCalls);
    }

    [Fact]
    public async Task RecordImportedWorkspaceAsync_persists_the_view_without_logging_in_or_syncing()
    {
        Directory.CreateDirectory(_root);
        const string importedView = "//depot/imported/... //{Workspace}/...";
        var credentials = CreateCredentials();
        var project = CreateProject(perforceStream: null, perforceView: importedView);
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: true)
        {
            ExistingClientSpec = CreateViewClientSpec(
                credentials.WorkspaceRoot!,
                "//depot/imported/... //fixture-workspace/...")
        };
        var login = new FakePerforceLoginService();
        var provisioner = CreateProvisioner(runner, login);

        var result = await provisioner.RecordImportedWorkspaceAsync(
            project,
            credentials.PerforceServer,
            credentials.PerforceUserName,
            credentials.PerforceWorkspace,
            credentials.WorkspaceRoot!,
            importedView,
            Path.Combine(_root, "Launcher"));
        var savedView = await provisioner.LoadSavedViewAsync(
            project.Id,
            credentials.PerforceServer,
            credentials.PerforceUserName,
            credentials.PerforceWorkspace);

        Assert.Equal(PerforceWorkspaceProvisionStatus.Existing, result.Status);
        Assert.Equal(importedView, savedView);
        Assert.Equal(0, login.LoginCalls);
        Assert.Equal(["client-existing"], runner.Calls.Select(static call => call.Kind).ToArray());
    }

    [Fact]
    public async Task EnsureImportedWorkspaceAsync_adopts_a_P4V_changed_view_without_resyncing_existing_files()
    {
        Directory.CreateDirectory(_root);
        const string originalView = "//depot/old/... //{Workspace}/...";
        const string importedView = "//depot/new/... //{Workspace}/...";
        var credentials = CreateCredentials();
        var project = CreateProject(perforceStream: null, perforceView: originalView);
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: true)
        {
            ExistingClientSpec = CreateViewClientSpec(credentials.WorkspaceRoot!, "//depot/old/... //fixture-workspace/..."),
            SyncAction = () => WriteUproject(project.Root!)
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());
        var initialResult = await provisioner.EnsureWorkspaceAsync(
            project,
            credentials,
            Path.Combine(_root, "Launcher"),
            workspaceView: originalView,
            cancellationToken: CancellationToken.None);
        runner.ExistingClientSpec = CreateViewClientSpec(credentials.WorkspaceRoot!, "//depot/new/... //fixture-workspace/...");

        var importedResult = await provisioner.EnsureImportedWorkspaceAsync(
            project,
            credentials,
            Path.Combine(_root, "Launcher"),
            importedView,
            CancellationToken.None);
        var savedView = await provisioner.LoadSavedViewAsync(
            project.Id,
            credentials.PerforceServer,
            credentials.PerforceUserName,
            credentials.PerforceWorkspace);

        Assert.Equal(PerforceWorkspaceProvisionStatus.ExistingAndSynced, initialResult.Status);
        Assert.Equal(PerforceWorkspaceProvisionStatus.Existing, importedResult.Status);
        Assert.Equal(1, runner.Calls.Count(static call => call.Kind == "sync"));
        Assert.DoesNotContain(runner.Calls, static call => call.Kind == "client-create");
        Assert.Equal(importedView, savedView);
    }

    [Fact]
    public async Task EnsureImportedWorkspaceAsync_does_not_create_a_missing_client()
    {
        Directory.CreateDirectory(_root);
        const string view = "//depot/main/... //{Workspace}/...";
        var credentials = CreateCredentials();
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: false);
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var result = await provisioner.EnsureImportedWorkspaceAsync(
            CreateProject(perforceStream: null, perforceView: view),
            credentials,
            Path.Combine(_root, "Launcher"),
            view,
            CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.Failed, result.Status);
        Assert.DoesNotContain(runner.Calls, static call => call.Kind is "client-create" or "client-template");
        Assert.DoesNotContain(runner.Calls, static call => call.Kind == "sync");
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_rejects_wildcard_workspace_names_before_login()
    {
        Directory.CreateDirectory(_root);
        var credentials = CreateCredentials(workspaceName: "fixture*");
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: false);
        var login = new FakePerforceLoginService();
        var provisioner = CreateProvisioner(runner, login);

        var result = await provisioner.EnsureWorkspaceAsync(
            CreateProject(),
            credentials,
            Path.Combine(_root, "Launcher"),
            CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.Failed, result.Status);
        Assert.Empty(runner.Calls);
        Assert.Equal(0, login.LoginCalls);
    }

    [Fact]
    public async Task EnsureWorkspaceAsync_does_not_modify_a_client_with_a_different_stream()
    {
        Directory.CreateDirectory(_root);
        var credentials = CreateCredentials();
        var runner = new FakePerforceCommandRunner("fixture-workspace", clientExists: true)
        {
            ExistingClientSpec = CreateClientSpec(credentials.WorkspaceRoot!, "//depot/other/main")
        };
        var provisioner = CreateProvisioner(runner, new FakePerforceLoginService());

        var result = await provisioner.EnsureWorkspaceAsync(
            CreateProject(),
            credentials,
            Path.Combine(_root, "Launcher"),
            CancellationToken.None);

        Assert.Equal(PerforceWorkspaceProvisionStatus.Failed, result.Status);
        Assert.Equal(["clients", "client-existing"], runner.Calls.Select(static call => call.Kind).ToArray());
    }

    private PerforceWorkspaceProvisioner CreateProvisioner(
        FakePerforceCommandRunner runner,
        FakePerforceLoginService login) =>
        new(login, runner, Path.Combine(_root, "state"));

    private ProjectConfig CreateProject(
        string? perforceStream = "//depot/hurricane/main",
        string? perforceView = null) => new()
    {
        Id = "hurricane",
        Name = "Hurricane",
        Root = Path.Combine(_root, "workspace", "Hurricane"),
        PerforceStream = perforceStream,
        PerforceView = perforceView
    };

    private TeaBoxPerforceCredentials CreateCredentials(
        string? workspaceRoot = null,
        string workspaceName = "fixture-workspace") => new(
        "p4.example.test:1666",
        "fixture-user",
        workspaceName,
        "fixture-secret",
        workspaceRoot ?? Path.Combine(_root, "workspace"));

    private static string CreateClientSpec(string root, string stream) =>
        $"Client: fixture-workspace\nOwner: fixture-user\nRoot: {root}\nStream: {stream}\n";

    private static string CreateViewClientSpec(string root, string view) =>
        $"Client: fixture-workspace\nOwner: fixture-user\nRoot: {root}\nView:\n\t{view}\n";

    private static void WriteUproject(string projectRoot)
    {
        Directory.CreateDirectory(projectRoot);
        File.WriteAllText(Path.Combine(projectRoot, "Hurricane.uproject"), "{}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FakePerforceLoginService : IPerforceLoginService
    {
        public int LoginCalls { get; private set; }

        public TeaBoxPerforceCredentials? LastCredentials { get; private set; }

        public Task<PerforceLoginResult> LoginAsync(
            TeaBoxPerforceCredentials credentials,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LoginCalls++;
            LastCredentials = credentials;
            return Task.FromResult(new PerforceLoginResult(true, "Perforce login succeeded."));
        }

        public Task<PerforceLoginResult> LoginAsync(
            TeaBoxPerforceCredentials credentials,
            bool includeWorkspaceContext,
            CancellationToken cancellationToken = default) =>
            LoginAsync(credentials, cancellationToken);
    }

    private sealed class FakePerforceCommandRunner(
        string workspace,
        bool clientExists) : IPerforceCommandRunner
    {
        private bool _clientExists = clientExists;

        public string? ExistingClientSpec { get; set; }

        public Queue<int> SyncExitCodes { get; init; } = new([0]);

        public Action? SyncAction { get; set; }

        public List<CommandCall> Calls { get; } = [];

        public Task<PerforceCommandResult> RunAsync(
            string server,
            string user,
            string? client,
            IReadOnlyList<string> arguments,
            string? standardInput,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var args = arguments.ToArray();
            if (args.Contains("clients", StringComparer.Ordinal))
            {
                Calls.Add(new CommandCall("clients", client, args, standardInput));
                return Task.FromResult(new PerforceCommandResult(0,
                    _clientExists ? $"... client {workspace}\n" : string.Empty,
                    string.Empty));
            }

            if (args.Length > 0 && args[0] == "client" && args.Contains("-S", StringComparer.Ordinal))
            {
                Calls.Add(new CommandCall("client-template", client, args, standardInput));
                return Task.FromResult(new PerforceCommandResult(
                    0,
                    $"Client: {workspace}\nOwner: fixture-user\nRoot: C:\\old-root\nStream: {args[2]}\n",
                    string.Empty));
            }

            if (args.Length > 0 && args[0] == "client" && args.Contains("-o", StringComparer.Ordinal))
            {
                Calls.Add(new CommandCall("client-existing", client, args, standardInput));
                return Task.FromResult(new PerforceCommandResult(0, ExistingClientSpec ?? string.Empty, string.Empty));
            }

            if (args.Length > 0 && args[0] == "client" && args.Contains("-i", StringComparer.Ordinal))
            {
                Calls.Add(new CommandCall("client-create", client, args, standardInput));
                ExistingClientSpec = standardInput;
                _clientExists = true;
                return Task.FromResult(new PerforceCommandResult(0, string.Empty, string.Empty));
            }

            if (args.Length > 0 && args[0] == "sync")
            {
                Calls.Add(new CommandCall("sync", client, args, standardInput));
                SyncAction?.Invoke();
                var exitCode = SyncExitCodes.Count == 0 ? 0 : SyncExitCodes.Dequeue();
                return Task.FromResult(new PerforceCommandResult(exitCode, string.Empty, string.Empty));
            }

            throw new InvalidOperationException($"Unexpected Perforce command: {string.Join(' ', args)}");
        }
    }

    private sealed record CommandCall(
        string Kind,
        string? Workspace,
        IReadOnlyList<string> Arguments,
        string? StandardInput);
}
