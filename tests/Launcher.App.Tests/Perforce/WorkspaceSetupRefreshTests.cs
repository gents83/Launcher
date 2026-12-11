using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Launcher.App.Perforce;
using Launcher.App.Settings;
using Launcher.App.Views;

namespace Launcher.App.Tests.Perforce;

public sealed class WorkspaceSetupRefreshTests
{
    [Fact]
    public void Saved_profile_requires_explicit_connect_before_create_is_enabled()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var window = (WorkspaceSetupWindow)RuntimeHelpers.GetUninitializedObject(typeof(WorkspaceSetupWindow));
                var connection = new TeaBoxPerforceConnectionProfile("Local", "p4.example:1666", "fixture-user");
                var connectionCombo = new ComboBox();
                connectionCombo.Items.Add(connection);
                connectionCombo.SelectedItem = connection;
                var connectButton = new Button();
                var createButton = new Button();

                SetField(window, "ConnectionComboBox", connectionCombo);
                SetField(window, "FirstUseServerTextBox", new TextBox());
                SetField(window, "FirstUseUserNameTextBox", new TextBox { Text = connection.UserName });
                SetField(window, "FirstUsePasswordBox", new PasswordBox());
                SetField(window, "FirstUseCredentialPanel", new StackPanel());
                SetField(window, "FirstUsePasswordHint", new TextBlock());
                SetField(window, "FirstUseConnectButton", connectButton);
                SetField(window, "FirstUseServerPanel", new StackPanel());
                SetField(window, "WorkspaceComboBox", new ComboBox());
                SetField(window, "WorkspaceRootTextBox", new TextBox());
                SetField(window, "CreateWorkspaceButton", createButton);
                SetField(window, "OpenP4VButton", new Button());
                SetField(window, "ImportButton", new Button());
                SetField(window, "_passwordState", TeaBoxPasswordState.Saved);
                SetField(window, "_perforceToolsAvailable", true);

                var setBusy = typeof(WorkspaceSetupWindow).GetMethod(
                    "SetBusy",
                    BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Workspace busy-state method was not found.");
                setBusy.Invoke(window, [false]);

                Assert.Equal(Visibility.Visible, connectButton.Visibility);
                Assert.True(connectButton.IsEnabled);
                Assert.False(createButton.IsEnabled);

                SetField(window, "_firstUseConnection", connection);
                setBusy.Invoke(window, [false]);
                Assert.True(createButton.IsEnabled);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void Suggestion_refresh_preserves_a_custom_workspace_root_base()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                const string projectName = "ProjectA";
                const string rootTemplate = @"D:\\p4ws\\{Workspace}";
                const string viewTemplate = "//depot/... //{Workspace}/...";
                var originalSuggestion = WorkspaceSetupWindow.CreateFirstUseWorkspaceSuggestion(
                    Environment.UserName,
                    projectName,
                    rootTemplate,
                    viewTemplate);
                var customRootBase = Path.Combine(Path.GetTempPath(), "workspace-root-base");
                var window = (WorkspaceSetupWindow)RuntimeHelpers.GetUninitializedObject(typeof(WorkspaceSetupWindow));
                SetField(window, "WorkspaceComboBox", new ComboBox());
                SetField(window, "WorkspaceRootTextBox", new TextBox { Text = customRootBase });
                SetField(window, "WorkspaceViewTextBox", new TextBox());
                SetField(window, "WorkspaceViewLabel", new TextBlock());
                SetField(window, "_projectName", projectName);
                SetField(window, "_defaultWorkspaceRoot", rootTemplate);
                SetField(window, "_defaultView", viewTemplate);
                SetField(window, "_suggestedWorkspaceRootBase", originalSuggestion.WorkspaceRoot);

                var update = typeof(WorkspaceSetupWindow).GetMethod(
                    "UpdateFirstUseWorkspaceSuggestion",
                    BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Workspace suggestion method was not found.");
                update.Invoke(window, null);

                var rootBaseInput = (TextBox)GetField(window, "WorkspaceRootTextBox")!;
                Assert.Equal(customRootBase, rootBaseInput.Text);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void Refresh_requested_while_busy_preserves_the_current_workspace()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var window = (WorkspaceSetupWindow)RuntimeHelpers.GetUninitializedObject(typeof(WorkspaceSetupWindow));
                var connection = new TeaBoxPerforceConnectionProfile("Local", "p4.example:1666", "fixture-user");
                var connectionCombo = new ComboBox();
                connectionCombo.Items.Add(connection);
                connectionCombo.SelectedItem = connection;

                var workspace = new PerforceWorkspaceEntry(
                    "local-client", "fixture-user", Path.GetTempPath(), Environment.MachineName);
                var workspaces = new[] { workspace };
                var workspaceCombo = new ComboBox { ItemsSource = workspaces, SelectedItem = workspace };
                SetField(window, "ConnectionComboBox", connectionCombo);
                SetField(window, "WorkspaceComboBox", workspaceCombo);
                SetField(window, "_isBusy", true);

                var refresh = typeof(WorkspaceSetupWindow).GetMethod(
                    "RefreshWorkspacesAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Workspace refresh method was not found.");
                var task = (Task)refresh.Invoke(window, [true, false, null])!;
                task.GetAwaiter().GetResult();

                Assert.Same(workspaces, workspaceCombo.ItemsSource);
                Assert.Same(workspace, workspaceCombo.SelectedItem);
                Assert.True((bool)GetField(window, "_refreshPending")!);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static object? GetField(object instance, string name) =>
        instance.GetType().GetField(
            name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(instance)
        ?? throw new InvalidOperationException($"Workspace state field '{name}' was not found.");

    private static void SetField(object instance, string name, object value)
    {
        var field = instance.GetType().GetField(
            name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Workspace control field '{name}' was not found.");
        field.SetValue(instance, value);
    }
}
