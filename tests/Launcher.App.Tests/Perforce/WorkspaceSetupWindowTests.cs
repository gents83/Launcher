using System.Xml.Linq;
using Launcher.App.Perforce;
using Launcher.App.Settings;
using Launcher.App.Views;

namespace Launcher.App.Tests.Perforce;

public sealed class WorkspaceSetupWindowTests
{
    [Fact]
    public void Connection_fields_and_password_controls_occupy_distinct_grid_rows()
    {
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = XDocument.Load(FindWorkspaceSetupXamlPath()).Root!;
        XElement Named(string name) => root.Descendants()
            .Single(element => (string?)element.Attribute(xaml + "Name") == name);
        XElement UserNamePanel() => Named("FirstUseUserNameTextBox").Ancestors(presentation + "StackPanel").First();
        string? Attribute(XElement element, string name) => (string?)element.Attribute(name);

        var connectionSelector = Named("ConnectionComboBox");
        var serverPanel = Named("FirstUseServerPanel");
        var userPanel = UserNamePanel();
        var passwordPanel = Named("FirstUseCredentialPanel");
        var passwordHint = Named("FirstUsePasswordHint");
        var connectButton = Named("FirstUseConnectButton");

        Assert.Equal("0", Attribute(connectionSelector, "Grid.Row") ?? "0");
        Assert.Null(Attribute(connectionSelector, "Grid.RowSpan"));
        Assert.Equal("0", Attribute(serverPanel, "Grid.Row"));
        Assert.Null(Attribute(serverPanel, "Grid.RowSpan"));
        Assert.Equal("0", Attribute(userPanel, "Grid.Row"));
        Assert.Null(Attribute(userPanel, "Grid.RowSpan"));
        Assert.Equal("0", Attribute(passwordPanel, "Grid.Row"));
        Assert.Equal("1", Attribute(passwordHint, "Grid.Row"));
        Assert.Equal("2", Attribute(passwordHint, "Grid.ColumnSpan"));
        Assert.Equal("1", Attribute(connectButton, "Grid.Row"));
        Assert.Equal("2", Attribute(connectButton, "Grid.Column"));
    }

    [Fact]
    public void Editable_workspace_root_precedes_available_workspaces_inside_scrollable_content()
    {
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = XDocument.Load(FindWorkspaceSetupXamlPath()).Root!;
        var elements = root.Descendants().ToArray();
        XElement Named(string name) => elements
            .Single(element => (string?)element.Attribute(xaml + "Name") == name);

        var connectionHeading = Named("ConnectionHeading");
        var rootLabel = Named("WorkspaceRootLabel");
        var rootInput = Named("WorkspaceRootTextBox");
        var workspacesHeading = Named("AvailableWorkspacesHeading");
        var workspaceSelector = Named("WorkspaceComboBox");
        var scrollViewer = connectionHeading.Ancestors(presentation + "ScrollViewer").Single();

        Assert.True(Array.IndexOf(elements, connectionHeading) < Array.IndexOf(elements, rootLabel));
        Assert.True(Array.IndexOf(elements, rootLabel) < Array.IndexOf(elements, workspacesHeading.Parent!));
        Assert.Equal("Perforce connection", (string?)connectionHeading.Attribute("Text"));
        Assert.Equal("Workspace root", (string?)rootLabel.Attribute("Text"));
        Assert.True(int.Parse((string)rootInput.Attribute("TabIndex")!)
            < int.Parse((string)workspaceSelector.Attribute("TabIndex")!));
        Assert.Same(scrollViewer, rootInput.Ancestors(presentation + "ScrollViewer").Single());
        Assert.NotEqual("True", (string?)rootInput.Attribute("IsReadOnly"));
        Assert.DoesNotContain(elements, element =>
            (string?)element.Attribute(xaml + "Name") == "NewWorkspaceRootTextBox");
        Assert.Empty(Named("StatusBorder").Ancestors(presentation + "ScrollViewer"));
        Assert.Empty(Named("ImportButton").Ancestors(presentation + "ScrollViewer"));
    }

    [Fact]
    public void Workspace_setup_progress_bar_has_a_generic_accessible_name_and_starts_hidden()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = XDocument.Load(FindWorkspaceSetupXamlPath()).Root!;
        var progressBar = root.Descendants().Single(element =>
            (string?)element.Attribute(xaml + "Name") == "PerforceInstallProgressBar");

        Assert.Equal("Workspace setup progress", (string?)progressBar.Attribute("AutomationProperties.Name"));
        Assert.Equal("Collapsed", (string?)progressBar.Attribute("Visibility"));
    }

    [Fact]
    public void Username_override_detection_treats_case_only_changes_as_overrides()
    {
        Assert.True(WorkspaceSetupWindow.IsUserNameOverride("gents", "Gents"));
        Assert.False(WorkspaceSetupWindow.IsUserNameOverride("gents", "gents"));
    }

    [Fact]
    public void Protected_password_reuse_requires_an_exact_edited_user_and_matching_server()
    {
        Assert.False(WorkspaceSetupWindow.RequiresNewPerforcePasswordForUserOverride(
            "gents",
            "Gents",
            "P4-RND-MIL:1936",
            "p4-rnd-mil:1936",
            "Gents",
            TeaBoxPasswordState.Saved));
        Assert.True(WorkspaceSetupWindow.RequiresNewPerforcePasswordForUserOverride(
            "gents",
            "Gents",
            "p4-rnd-mil:1936",
            "p4-rnd-mil:1936",
            "gents",
            TeaBoxPasswordState.Saved));
        Assert.True(WorkspaceSetupWindow.RequiresNewPerforcePasswordForUserOverride(
            "gents",
            "Gents",
            "p4-rnd-mil:1936",
            "p4-other:1666",
            "Gents",
            TeaBoxPasswordState.Saved));
        Assert.True(WorkspaceSetupWindow.RequiresNewPerforcePasswordForUserOverride(
            "gents",
            "Gents",
            "p4-rnd-mil:1936",
            "p4-rnd-mil:1936",
            "Gents",
            TeaBoxPasswordState.Missing));
    }

    [Fact]
    public void Saved_profile_username_prefills_and_profile_switch_resets_override()
    {
        var savedConnection = new TeaBoxPerforceConnectionProfile(
            "Hurricane",
            "p4-rnd-mil:1936",
            "gents");
        var switchedConnection = new TeaBoxPerforceConnectionProfile(
            "Another project",
            "p4-other:1666",
            "mgentile");

        Assert.Equal("gents", WorkspaceSetupWindow.ResolveUserNameDefault(savedConnection, "project-user"));
        Assert.Equal("mgentile", WorkspaceSetupWindow.ResolveUserNameDefault(switchedConnection, "project-user"));
        Assert.Equal("project-user", WorkspaceSetupWindow.ResolveUserNameDefault(null, "project-user"));
        Assert.Equal(string.Empty, WorkspaceSetupWindow.ResolveUserNameDefault(null, null));
    }

    [Fact]
    public void Saved_profile_user_override_preserves_server_and_uses_typed_username()
    {
        var selectedConnection = new TeaBoxPerforceConnectionProfile(
            "Hurricane",
            "p4-rnd-mil:1936",
            "gents");

        var overrideConnection = WorkspaceSetupWindow.CreateUserOverrideProfile(
            selectedConnection,
            "mgentile");

        Assert.Equal("Hurricane", overrideConnection.DisplayName);
        Assert.Equal("p4-rnd-mil:1936", overrideConnection.Server);
        Assert.Equal("mgentile", overrideConnection.UserName);
    }

    [Fact]
    public void User_field_is_editable_for_saved_profile_when_setup_is_ready()
    {
        Assert.True(WorkspaceSetupWindow.CanEditPerforceUser(
            isBusy: false,
            toolsAvailable: true,
            hasConnectionConflict: false,
            TeaBoxPasswordState.Saved));
        Assert.True(WorkspaceSetupWindow.CanEditPerforceUser(
            isBusy: false,
            toolsAvailable: true,
            hasConnectionConflict: false,
            TeaBoxPasswordState.Missing));
        Assert.False(WorkspaceSetupWindow.CanEditPerforceUser(
            isBusy: true,
            toolsAvailable: true,
            hasConnectionConflict: false,
            TeaBoxPasswordState.Saved));
        Assert.False(WorkspaceSetupWindow.CanEditPerforceUser(
            isBusy: false,
            toolsAvailable: false,
            hasConnectionConflict: false,
            TeaBoxPasswordState.Saved));
        Assert.False(WorkspaceSetupWindow.CanEditPerforceUser(
            isBusy: false,
            toolsAvailable: true,
            hasConnectionConflict: true,
            TeaBoxPasswordState.Saved));
        Assert.False(WorkspaceSetupWindow.CanEditPerforceUser(
            isBusy: false,
            toolsAvailable: true,
            hasConnectionConflict: false,
            TeaBoxPasswordState.Unreadable));
        Assert.False(WorkspaceSetupWindow.CanEditPerforceUser(
            isBusy: false,
            toolsAvailable: true,
            hasConnectionConflict: false,
            TeaBoxPasswordState.Conflict));
    }

    [Fact]
    public void Saved_credential_state_does_not_block_explicit_connect()
    {
        Assert.True(WorkspaceSetupWindow.CanConnectFirstUse(
            "p4.example:1666",
            "fixture-user",
            TeaBoxPasswordState.Saved,
            hasConnectionConflict: false));
    }

    [Fact]
    public void Missing_password_allows_connect_attempt_for_a_valid_cli_ticket()
    {
        Assert.True(WorkspaceSetupWindow.CanConnectFirstUse(
            "p4.example:1666",
            "fixture-user",
            TeaBoxPasswordState.Missing,
            hasConnectionConflict: false));
    }

    [Fact]
    public void Invalid_connection_and_unresolved_settings_do_not_enable_connect()
    {
        Assert.False(WorkspaceSetupWindow.CanConnectFirstUse(
            "p4 example:1666",
            "fixture-user",
            TeaBoxPasswordState.Missing,
            hasConnectionConflict: false));
        Assert.False(WorkspaceSetupWindow.CanConnectFirstUse(
            "p4.example:1666",
            "fixture-user",
            TeaBoxPasswordState.Conflict,
            hasConnectionConflict: false));
        Assert.False(WorkspaceSetupWindow.CanConnectFirstUse(
            "p4.example:1666",
            "fixture-user",
            TeaBoxPasswordState.Unreadable,
            hasConnectionConflict: false));
        Assert.False(WorkspaceSetupWindow.CanConnectFirstUse(
            "p4.example:1666",
            "fixture-user",
            TeaBoxPasswordState.Saved,
            hasConnectionConflict: true));
    }

    [Fact]
    public void First_use_workspace_defaults_are_valid_without_a_password()
    {
        Assert.True(WorkspaceSetupWindow.CanCreateFirstUseWorkspace(
            "p4-rnd-mil:1936",
            "mgentile",
            TeaBoxPasswordState.Missing,
            hasConnectionConflict: false));
    }

    [Fact]
    public void Project_defaults_allow_ticket_connect_without_a_password()
    {
        Assert.True(WorkspaceSetupWindow.CanConnectFirstUse(
            "p4-rnd-mil:1936",
            "mgentile",
            TeaBoxPasswordState.Missing,
            hasConnectionConflict: false));
    }

    [Fact]
    public void Saved_password_mismatch_allows_a_ticket_connect_attempt_for_the_selected_identity()
    {
        Assert.True(WorkspaceSetupWindow.CanConnectFirstUse(
            "p4.other:1666",
            "other-user",
            TeaBoxPasswordState.Saved,
            hasConnectionConflict: false));
    }

    [Fact]
    public void Saved_profile_username_override_can_attempt_connect_with_a_cli_ticket()
    {
        Assert.True(WorkspaceSetupWindow.CanCreateSavedProfileUserOverrideWorkspace(
            isUserNameOverride: true,
            "p4-rnd-mil:1936",
            "mgentile",
            TeaBoxPasswordState.Missing,
            hasConnectionConflict: false));
        Assert.False(WorkspaceSetupWindow.CanCreateSavedProfileUserOverrideWorkspace(
            isUserNameOverride: false,
            "p4-rnd-mil:1936",
            "gents",
            TeaBoxPasswordState.Missing,
            hasConnectionConflict: false));
        Assert.True(WorkspaceSetupWindow.CanConnectFirstUse(
            "p4-rnd-mil:1936",
            "mgentile",
            TeaBoxPasswordState.Missing,
            hasConnectionConflict: false));
    }

    [Fact]
    public void Username_override_remembers_the_selected_saved_profile_identity()
    {
        var savedProfile = new TeaBoxPerforceConnectionProfile("Hurricane", "p4.example:1666", "saved-user");
        var activeConnection = WorkspaceSetupWindow.CreateUserOverrideProfile(savedProfile, "session-user");

        var connectionToRemember = WorkspaceSetupWindow.ResolveConnectionToRemember(activeConnection, savedProfile);

        Assert.Equal(savedProfile, connectionToRemember);
    }

    [Fact]
    public void Entered_saved_profile_password_uses_password_bound_create_and_import()
    {
        const string replacementPassword = "replacement-secret";

        Assert.Equal(replacementPassword, WorkspaceSetupWindow.ReadEnteredPerforcePassword(replacementPassword));
        Assert.Null(WorkspaceSetupWindow.ReadEnteredPerforcePassword("  "));
        Assert.True(WorkspaceSetupWindow.ShouldUsePasswordBoundImport(
            isFirstUse: false,
            isUserNameOverride: false,
            TeaBoxPasswordState.Saved,
            replacementPassword));
        Assert.False(WorkspaceSetupWindow.ShouldUsePasswordBoundImport(
            isFirstUse: false,
            isUserNameOverride: false,
            TeaBoxPasswordState.Saved,
            enteredPassword: null));
    }

    [Fact]
    public void First_use_workspace_suggestion_uses_project_root_and_view_defaults()
    {
        var suggestion = WorkspaceSetupWindow.CreateFirstUseWorkspaceSuggestion(
            "mgentile",
            "Hurricane",
            @"D:\p4ws\{Workspace}",
            "//depot/... //{Workspace}/...",
            ["mgentile_Hurricane"]);

        Assert.Equal("mgentile_Hurricane", suggestion.WorkspaceName);
        Assert.Equal(@"D:\p4ws\mgentile_Hurricane", suggestion.WorkspaceRoot);
        Assert.Equal("//depot/... //mgentile_Hurricane/...", suggestion.View);
    }

    [Fact]
    public void Automatic_create_requires_successful_empty_discovery_and_runs_once()
    {
        Assert.True(WorkspaceSetupWindow.ShouldAutoCreateWorkspace(
            refreshSucceeded: true,
            workspaceCount: 0,
            alreadyAttempted: false));
        Assert.False(WorkspaceSetupWindow.ShouldAutoCreateWorkspace(
            refreshSucceeded: false,
            workspaceCount: 0,
            alreadyAttempted: false));
        Assert.False(WorkspaceSetupWindow.ShouldAutoCreateWorkspace(
            refreshSucceeded: true,
            workspaceCount: 1,
            alreadyAttempted: false));
        Assert.False(WorkspaceSetupWindow.ShouldAutoCreateWorkspace(
            refreshSucceeded: true,
            workspaceCount: 0,
            alreadyAttempted: true));
    }

    [Fact]
    public void Newly_created_workspace_is_preferred_for_the_empty_list_session()
    {
        var created = new PerforceWorkspaceEntry("created-client", "fixture-user", @"D:\p4ws\created-client");
        var configuredDefault = new PerforceWorkspaceEntry("configured-client", "fixture-user", @"D:\p4ws\configured-client");

        var selected = WorkspaceSetupWindow.SelectWorkspace(
            [configuredDefault, created],
            currentWorkspace: null,
            preferredWorkspace: "created-client",
            configuredDefaultWorkspace: "configured-client");

        Assert.Equal(created, selected);
    }

    private static string FindWorkspaceSetupXamlPath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            var candidate = Path.Combine(
                directory.FullName,
                "src",
                "Launcher.App",
                "Views",
                "WorkspaceSetupWindow.xaml");
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException("Workspace Setup XAML was not found from the test output directory.");
    }
}
