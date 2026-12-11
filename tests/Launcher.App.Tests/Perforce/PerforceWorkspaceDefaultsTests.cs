using Launcher.App.Perforce;

namespace Launcher.App.Tests.Perforce;

public sealed class PerforceWorkspaceDefaultsTests
{
    [Fact]
    public void CreateSuggestedWorkspaceNameForProjectUser_uses_windows_user_and_full_project_name()
    {
        Assert.Equal(
            "mgentile_Hurricane",
            PerforceWorkspaceDefaults.CreateSuggestedWorkspaceNameForProjectUser("mgentile", "Hurricane"));
    }

    [Fact]
    public void CreateSuggestedWorkspaceNameForProjectUser_keeps_the_exact_name_when_it_already_exists()
    {
        Assert.Equal(
            "mgentile_Hurricane",
            PerforceWorkspaceDefaults.CreateSuggestedWorkspaceNameForProjectUser(
                "mgentile", "Hurricane", ["mgentile_Hurricane"]));
    }

    [Fact]
    public void CreateSuggestedWorkspaceName_matches_the_existing_user_machine_project_pattern()
    {
        Assert.Equal(
            "mgentile_mil-lap-gentile_hur",
            PerforceWorkspaceDefaults.CreateSuggestedWorkspaceName(
                "mgentile", "mil-lap-gentile", "Hurricane"));
    }

    [Fact]
    public void CreateSuggestedWorkspaceName_adds_a_suffix_when_reference_name_already_exists()
    {
        Assert.Equal(
            "mgentile_mil-lap-gentile_hur_2",
            PerforceWorkspaceDefaults.CreateSuggestedWorkspaceName(
                "mgentile",
                "mil-lap-gentile",
                "Hurricane",
                ["mgentile_mil-lap-gentile_hur"]));
    }

    [Fact]
    public void CreateSuggestedWorkspaceName_normalizes_unsafe_characters()
    {
        Assert.Equal(
            "mgentile_user_mil-lap_gentile_hur",
            PerforceWorkspaceDefaults.CreateSuggestedWorkspaceName(
                "mgentile user", "mil-lap gentile", "Hurricane/Project"));
    }

    [Fact]
    public void ResolveSuggestedWorkspaceRoot_expands_workspace_token_under_the_configured_base()
    {
        Assert.Equal(
            @"D:\p4ws\mgentile_mil-lap-gentile_hur",
            PerforceWorkspaceDefaults.ResolveSuggestedWorkspaceRoot(
                @"D:\p4ws\{Workspace}",
                "mgentile_mil-lap-gentile_hur"));
    }

    [Fact]
    public void ResolveSuggestedWorkspaceRoot_appends_name_when_template_is_base_directory()
    {
        Assert.Equal(
            @"D:\p4ws\mgentile_mil-lap-gentile_hur",
            PerforceWorkspaceDefaults.ResolveSuggestedWorkspaceRoot(
                @"D:\p4ws",
                "mgentile_mil-lap-gentile_hur"));
    }

    [Fact]
    public void ResolveSuggestedWorkspaceRoot_uses_unique_default_when_template_is_outside_base()
    {
        Assert.Equal(
            @"D:\p4ws\mgentile_mil-lap-gentile_hur",
            PerforceWorkspaceDefaults.ResolveSuggestedWorkspaceRoot(
                @"Z:\other\workspace",
                "mgentile_mil-lap-gentile_hur"));
    }
}
