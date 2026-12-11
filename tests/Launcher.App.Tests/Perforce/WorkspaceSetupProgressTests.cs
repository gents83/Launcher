using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Launcher.App.Perforce;
using Launcher.App.Views;

namespace Launcher.App.Tests.Perforce;

public sealed class WorkspaceSetupProgressTests
{
    [Fact]
    public void Download_progress_uses_a_percentage_when_total_size_is_known()
    {
        var presentation = WorkspaceSetupWindow.GetInstallProgressPresentation(
            new PerforceInstallProgress(PerforceInstallPhase.Downloading, 25, 100));

        Assert.False(presentation.IsIndeterminate);
        Assert.Equal(25, presentation.Value);
        Assert.Contains("25%", presentation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_download_size_keeps_progress_indeterminate_and_reports_received_bytes()
    {
        var presentation = WorkspaceSetupWindow.GetInstallProgressPresentation(
            new PerforceInstallProgress(PerforceInstallPhase.Downloading, 4096, null));

        Assert.True(presentation.IsIndeterminate);
        Assert.Contains("4,096 bytes", presentation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Installing_message_explains_the_windows_approval_prompt()
    {
        var presentation = WorkspaceSetupWindow.GetInstallProgressPresentation(
            new PerforceInstallProgress(PerforceInstallPhase.Installing));

        Assert.True(presentation.IsIndeterminate);
        Assert.Contains("administrator prompt", presentation.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Initial_sync_progress_is_indeterminate_and_explains_the_wait()
    {
        var presentation = WorkspaceSetupWindow.GetWorkspaceSyncProgressPresentation(
            PerforceWorkspaceProvisionPhase.InitialSyncStarted);

        Assert.True(presentation.IsIndeterminate);
        Assert.Equal(0, presentation.Value);
        Assert.Equal("The first sync may take a while...", presentation.Message);
    }

    [Fact]
    public void Clearing_sync_progress_hides_and_resets_the_progress_bar()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var window = (WorkspaceSetupWindow)RuntimeHelpers.GetUninitializedObject(typeof(WorkspaceSetupWindow));
                var progressBar = new ProgressBar
                {
                    Visibility = Visibility.Visible,
                    IsIndeterminate = true,
                    Value = 50
                };
                var progressBarField = typeof(WorkspaceSetupWindow).GetField(
                    "PerforceInstallProgressBar",
                    BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Workspace Setup progress bar was not found.");
                progressBarField.SetValue(window, progressBar);
                var activeField = typeof(WorkspaceSetupWindow).GetField(
                    "_isWorkspaceSyncProgressActive",
                    BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Workspace sync progress state was not found.");
                activeField.SetValue(window, true);

                var clearProgress = typeof(WorkspaceSetupWindow).GetMethod(
                    "ClearWorkspaceSyncProgress",
                    BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Workspace sync progress cleanup was not found.");
                clearProgress.Invoke(window, null);

                Assert.Equal(Visibility.Collapsed, progressBar.Visibility);
                Assert.False(progressBar.IsIndeterminate);
                Assert.Equal(0, progressBar.Value);
                Assert.False((bool)activeField.GetValue(window)!);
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
}
