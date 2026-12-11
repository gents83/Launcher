using Launcher.App.Perforce;

namespace Launcher.App.Tests.Perforce;

public sealed class P4vWorkspaceFormAutomationTests
{
    [Fact]
    public void Switch_action_skips_workspace_editor_while_Edit_action_opens_it()
    {
        var switchEditCalled = false;
        var shouldOpenEdit = P4vWorkspaceFormAutomation.OpenEditWorkspaceIfRequested(
            P4vWorkspaceFormAction.Switch,
            () => switchEditCalled = true);

        Assert.False(shouldOpenEdit);
        Assert.False(switchEditCalled);

        var editEditCalled = false;
        var shouldOpenEditAfterEdit = P4vWorkspaceFormAutomation.OpenEditWorkspaceIfRequested(
            P4vWorkspaceFormAction.Edit,
            () => editEditCalled = true);

        Assert.True(shouldOpenEditAfterEdit);
        Assert.True(editEditCalled);
    }

    [Theory]
    [InlineData("Workspace: Hurricane-client", "Hurricane-client", true)]
    [InlineData("Workspace: Hurricane-client - Perforce P4V", "Hurricane-client", true)]
    [InlineData("Hurricane-client, p4.example:1666", "Hurricane-client", true)]
    [InlineData("Workspace: Hurricane-client_dev - Perforce P4V", "Hurricane-client", false)]
    [InlineData("Hurricane-client_dev, p4.example:1666", "Hurricane-client", false)]
    public void Active_workspace_title_requires_an_exact_client_name(
        string title,
        string workspaceName,
        bool expected)
    {
        Assert.Equal(expected, P4vWorkspaceFormAutomation.IsWorkspaceActiveTitle(title, workspaceName));
    }

    [Theory]
    [InlineData(P4vWorkspaceFormAction.Switch, true, false)]
    [InlineData(P4vWorkspaceFormAction.Switch, false, true)]
    [InlineData(P4vWorkspaceFormAction.Edit, true, false)]
    [InlineData(P4vWorkspaceFormAction.Edit, false, true)]
    public void Switch_only_selects_when_the_target_is_not_already_active(
        P4vWorkspaceFormAction action,
        bool titleMatches,
        bool expected)
    {
        Assert.Equal(expected, P4vWorkspaceFormAutomation.ShouldSelectWorkspace(action, titleMatches));
    }

    [Theory]
    [InlineData("Switch to Workspace...", true)]
    [InlineData("Edit Current Workspace...", false)]
    [InlineData("New Workspace...", false)]
    public void Allows_a_disabled_state_only_for_the_switch_workspace_command(
        string commandName,
        bool expected)
    {
        Assert.Equal(
            expected,
            P4vWorkspaceFormAutomation.ShouldAllowDisabledConnectionCommand(commandName));
    }

    [Theory]
    [InlineData(true, "P4V cannot use this workspace on this computer because its Host or Root is incompatible. The client spec was not changed.")]
    [InlineData(false, "P4V could not switch to the selected workspace. The client spec was not changed.")]
    public void Reports_safe_workspace_switch_error_categories(bool hostOrRootIncompatible, string expected)
    {
        Assert.Equal(
            expected,
            P4vWorkspaceFormAutomation.ResolveWorkspaceSwitchErrorMessage(hostOrRootIncompatible));
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    public void Workspace_switch_requires_selector_closed_and_target_active(
        bool selectorOpen,
        bool targetActive,
        bool expected)
    {
        Assert.Equal(
            expected,
            P4vWorkspaceFormAutomation.IsWorkspaceSwitchComplete(selectorOpen, targetActive));
    }

    [Fact]
    public void Resolves_existing_processes_without_including_a_missing_launch_process()
    {
        var processIds = P4vWorkspaceFormAutomation.ResolveP4vProcessIds(
            launchedProcessId: 0,
            server: "p4.example:1666",
            userName: "alice",
            [
                (202, "p4.example:1666, alice - Perforce P4V"),
                (303, "other.example:1666, alice - Perforce P4V")
            ]);

        Assert.Equal(new[] { 202 }, processIds);
    }

    [Fact]
    public void Does_not_target_same_named_workspace_without_server_user_context()
    {
        var processIds = P4vWorkspaceFormAutomation.ResolveP4vProcessIds(
            launchedProcessId: 101,
            server: "p4.example:1666",
            userName: "alice",
            [
                (101, string.Empty),
                (202, "Hurricane-client - Perforce P4V")
            ]);

        Assert.Equal(new[] { 101 }, processIds);
    }

    [Fact]
    public void Does_not_guess_between_multiple_unmatched_p4v_windows()
    {
        var processIds = P4vWorkspaceFormAutomation.ResolveP4vProcessIds(
            launchedProcessId: 101,
            server: "p4.example:1666",
            userName: "alice",
            [
                (101, string.Empty),
                (202, "Workspace A - Perforce P4V"),
                (303, "Workspace B - Perforce P4V")
            ]);

        Assert.Equal(new[] { 101 }, processIds);
    }

    [Fact]
    public void Prefers_windows_with_exact_server_and_user_context_over_unmatched_windows()
    {
        var processIds = P4vWorkspaceFormAutomation.ResolveP4vProcessIds(
            launchedProcessId: 101,
            server: "p4.example:1666",
            userName: "alice",
            [
                (101, string.Empty),
                (202, "p4.example:1666 - alice - Perforce P4V"),
                (303, "Workspace B - Perforce P4V")
            ]);

        Assert.Equal(2, processIds.Length);
        Assert.Contains(101, processIds);
        Assert.Contains(202, processIds);
        Assert.DoesNotContain(303, processIds);
    }
}
