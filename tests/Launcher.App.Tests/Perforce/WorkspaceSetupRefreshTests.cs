using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Controls;
using Launcher.App.Perforce;
using Launcher.App.Settings;
using Launcher.App.Views;

namespace Launcher.App.Tests.Perforce;

public sealed class WorkspaceSetupRefreshTests
{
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
                var task = (Task)refresh.Invoke(window, [true, false])!;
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
