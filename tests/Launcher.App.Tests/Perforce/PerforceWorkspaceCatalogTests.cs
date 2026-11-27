using Launcher.App.Perforce;

namespace Launcher.App.Tests.Perforce;

public sealed class PerforceWorkspaceCatalogTests
{
    [Fact]
    public async Task ListWorkspacesAsync_uses_connection_context_without_client_and_filters_other_owners()
    {
        var workspaceRoot = Directory.CreateTempSubdirectory("p4-workspace-");
        try
        {
            var runner = new RecordingPerforceCommandRunner(
                $"... client fixture-client\n... Owner fixture-user\n... Root {workspaceRoot.FullName}\n\n" +
                "... client another-client\n... Owner other-user\n... Root C:\\other\n");
            var catalog = new PerforceWorkspaceCatalog(runner);

            var result = await catalog.ListWorkspacesAsync("p4.example:1666", "fixture-user");

            var workspace = Assert.Single(result);
            Assert.Equal("fixture-client", workspace.Client);
            Assert.Equal("fixture-user", workspace.Owner);
            Assert.Equal(workspaceRoot.FullName, workspace.Root);
            var call = Assert.Single(runner.Calls);
            Assert.Equal("p4.example:1666", call.Server);
            Assert.Equal("fixture-user", call.User);
            Assert.Null(call.Workspace);
            Assert.Equal(["-ztag", "clients", "-u", "fixture-user"], call.Arguments);
        }
        finally
        {
            workspaceRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ListWorkspacesAsync_returns_only_clients_usable_on_this_machine()
    {
        var root = Path.Combine(Path.GetTempPath(), $"workspace-root-{Guid.NewGuid():N}");
        var missingRoot = Path.Combine(root, "missing");
        Directory.CreateDirectory(root);
        try
        {
            var runner = new RecordingPerforceCommandRunner(
                $"... client local-client\n... Owner fixture-user\n... Host {Environment.MachineName}\n... Root {root}\n" +
                $"... client portable-client\n... Owner fixture-user\n... Root {root}\n" +
                $"... client remote-client\n... Owner fixture-user\n... Host another-machine\n... Root {root}\n" +
                $"... client missing-root-client\n... Owner fixture-user\n... Host {Environment.MachineName}\n... Root {missingRoot}\n");
            var catalog = new PerforceWorkspaceCatalog(runner);

            var workspaces = await catalog.ListWorkspacesAsync("p4.example:1666", "fixture-user");

            Assert.Equal(["local-client", "portable-client"], workspaces.Select(workspace => workspace.Client));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadWorkspaceAsync_returns_the_live_client_root_and_normalized_view()
    {
        var workspaceRoot = Directory.CreateTempSubdirectory("p4 client root-");
        try
        {
            var clientSpec = $"Client: fixture-client\nOwner: fixture-user\nHost: {Environment.MachineName}\nRoot: \"{workspaceRoot.FullName}\"\nView:\n\t//depot/main/... //fixture-client/...\n";
            var runner = new RecordingPerforceCommandRunner(clientSpec);
            var catalog = new PerforceWorkspaceCatalog(runner);

            var result = await catalog.ReadWorkspaceAsync(
                "p4.example:1666",
                "fixture-user",
                "fixture-client");

            Assert.Equal("fixture-client", result.Client);
            Assert.Equal("fixture-user", result.Owner);
            Assert.Equal(workspaceRoot.FullName, result.Root);
            Assert.Equal("//depot/main/... //{Workspace}/...", result.View);
            var call = Assert.Single(runner.Calls);
            Assert.Null(call.Workspace);
            Assert.Equal(["client", "-o", "fixture-client"], call.Arguments);
        }
        finally
        {
            workspaceRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ReadWorkspaceAsync_rejects_a_client_reassigned_to_another_host()
    {
        var workspaceRoot = Directory.CreateTempSubdirectory("p4 client root-");
        try
        {
            var clientSpec = $"Client: fixture-client\nOwner: fixture-user\nHost: remote-{Environment.MachineName}\nRoot: \"{workspaceRoot.FullName}\"\nView:\n\t//depot/main/... //fixture-client/...\n";
            var catalog = new PerforceWorkspaceCatalog(new RecordingPerforceCommandRunner(clientSpec));

            await Assert.ThrowsAsync<InvalidDataException>(() => catalog.ReadWorkspaceAsync(
                "p4.example:1666",
                "fixture-user",
                "fixture-client"));
        }
        finally
        {
            workspaceRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ReadWorkspaceAsync_rejects_a_client_root_that_disappeared()
    {
        var missingRoot = Path.Combine(Path.GetTempPath(), $"missing-p4-root-{Guid.NewGuid():N}");
        var clientSpec = $"Client: fixture-client\nOwner: fixture-user\nHost: {Environment.MachineName}\nRoot: \"{missingRoot}\"\nView:\n\t//depot/main/... //fixture-client/...\n";
        var catalog = new PerforceWorkspaceCatalog(new RecordingPerforceCommandRunner(clientSpec));

        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.ReadWorkspaceAsync(
            "p4.example:1666",
            "fixture-user",
            "fixture-client"));
    }

    [Fact]
    public async Task GetLatestSyncedChangeAsync_queries_the_client_have_list()
    {
        var runner = new RecordingPerforceCommandRunner("... change 432198\n... status submitted\n");
        var catalog = new PerforceWorkspaceCatalog(runner);
        var method = typeof(PerforceWorkspaceCatalog).GetMethod(
            "GetLatestSyncedChangeAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
        Assert.NotNull(method);

        var task = (Task<long?>)method.Invoke(
            catalog,
            ["p4.example:1666", "fixture-user", "fixture-client", CancellationToken.None])!;
        var changelist = await task;

        Assert.Equal(432198L, changelist);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("fixture-client", call.Workspace);
        Assert.Equal(["-ztag", "changes", "-m", "1", "-s", "submitted", "//...#have"], call.Arguments);
        Assert.Null(call.StandardInput);
    }

    [Fact]
    public async Task GetLatestSyncedChangeAsync_returns_null_when_the_client_has_no_submitted_changes()
    {
        var catalog = new PerforceWorkspaceCatalog(new RecordingPerforceCommandRunner(string.Empty));
        var method = typeof(PerforceWorkspaceCatalog).GetMethod(
            "GetLatestSyncedChangeAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
        Assert.NotNull(method);

        var task = (Task<long?>)method.Invoke(
            catalog,
            ["p4.example:1666", "fixture-user", "fixture-client", CancellationToken.None])!;

        Assert.Null(await task);
    }

    private sealed class RecordingPerforceCommandRunner(string output) : IPerforceCommandRunner
    {
        public List<CommandCall> Calls { get; } = [];

        public Task<PerforceCommandResult> RunAsync(
            string server,
            string user,
            string? workspace,
            IReadOnlyList<string> commandArguments,
            string? standardInput,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(new CommandCall(server, user, workspace, commandArguments.ToArray(), standardInput));
            return Task.FromResult(new PerforceCommandResult(0, output, string.Empty));
        }
    }

    private sealed record CommandCall(
        string Server,
        string User,
        string? Workspace,
        IReadOnlyList<string> Arguments,
        string? StandardInput);
}
