using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Launcher.App.Perforce;
using Launcher.App.Settings;
using Launcher.App.Web;

namespace Launcher.App.Views;

public partial class WorkspaceSetupWindow : Window
{
    private static readonly JsonSerializerOptions PayloadJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _projectId;
    private readonly LauncherMessageRouter _messageRouter;
    private string? _defaultServer;
    private string? _defaultUserName;
    private string? _defaultWorkspace;
    private bool _hasConnectionConflict;
    private string? _defaultWorkspaceRoot;
    private string? _defaultView;
    private string? _projectName;
    private string? _suggestedWorkspaceName;
    private string? _suggestedWorkspaceRoot;
    private readonly CancellationTokenSource _windowLifetime = new();
    private bool _isBusy;
    private bool _isLoadingSelections;
    private bool _hasActivated;
    private bool _refreshPending;

    public WorkspaceSetupWindow(string projectId, LauncherMessageRouter messageRouter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        _projectId = projectId;
        _messageRouter = messageRouter ?? throw new ArgumentNullException(nameof(messageRouter));
        InitializeComponent();
    }

    private async void WorkspaceSetupWindow_Loaded(object sender, RoutedEventArgs e) =>
        await LoadConnectionsAsync();

    private async void WorkspaceSetupWindow_Activated(object? sender, EventArgs e)
    {
        if (!_hasActivated)
        {
            _hasActivated = true;
            return;
        }

        await RefreshWorkspacesAsync(preserveCurrentSelection: true);
    }

    private async void ConnectionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isLoadingSelections && !_isBusy)
            await RefreshWorkspacesAsync(preserveCurrentSelection: false, rememberConnection: true);
    }

    private async void WorkspaceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isLoadingSelections && !_isBusy)
            await ReadSelectedWorkspaceAsync();
    }

    private async void OpenP4VButton_Click(object sender, RoutedEventArgs e)
    {
        if (ConnectionComboBox.SelectedItem is not TeaBoxPerforceConnectionProfile connection
            || WorkspaceComboBox.SelectedItem is not PerforceWorkspaceEntry workspace)
        {
            SetStatus("Select a workspace to edit, or create a new client in P4V.", isError: true);
            return;
        }

        await OpenP4VAsync(connection, workspace.Client);
    }

    private async void CreateWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        if (ConnectionComboBox.SelectedItem is not TeaBoxPerforceConnectionProfile connection)
        {
            SetStatus("Select a saved connection first.", isError: true);
            return;
        }

        var existingWorkspaceNames = WorkspaceComboBox.Items
            .OfType<PerforceWorkspaceEntry>()
            .Select(workspace => workspace.Client);
        _suggestedWorkspaceName = PerforceWorkspaceDefaults.CreateSuggestedWorkspaceName(
            connection.UserName,
            Environment.MachineName,
            _projectName ?? _projectId,
            existingWorkspaceNames);
        _suggestedWorkspaceRoot = PerforceWorkspaceDefaults.ResolveSuggestedWorkspaceRoot(
            _defaultWorkspaceRoot,
            _suggestedWorkspaceName);
        ShowProjectDefaults();
        await OpenP4VAsync(connection, workspace: null, _suggestedWorkspaceName);
    }

    private async Task OpenP4VAsync(
        TeaBoxPerforceConnectionProfile connection,
        string? workspace,
        string? suggestedWorkspaceName = null)
    {
        await RunBusyAsync(async () =>
        {
            var response = await _messageRouter.HandleAsync(
                CreateRequest("teabox-workspace-open", connection, workspace, suggestedWorkspaceName),
                _windowLifetime.Token);
            if (!response.Success)
                throw new InvalidOperationException(response.Error ?? "P4V could not be opened.");

            SetStatus(
                workspace is null
                    ? $"P4V's New Workspace form opened with suggested name '{_suggestedWorkspaceName}' and root '{_suggestedWorkspaceRoot}'. Review the View suggestion here, save in P4V, then return to this window; the list refreshes automatically."
                    : $"P4V's Edit form opened for '{workspace}'. Save the mapping in P4V, then return to this window; the list refreshes automatically.");
        });
    }

    private async void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        if (ConnectionComboBox.SelectedItem is not TeaBoxPerforceConnectionProfile connection
            || WorkspaceComboBox.SelectedItem is not PerforceWorkspaceEntry workspace)
        {
            SetStatus("Select a saved connection and workspace first.", isError: true);
            return;
        }

        await RunBusyAsync(async () =>
        {
            var response = await _messageRouter.HandleAsync(
                CreateRequest("teabox-workspace-import", connection, workspace.Client),
                _windowLifetime.Token);
            if (!response.Success || response.Payload is not { } payload)
                throw new InvalidOperationException(response.Error ?? "The Perforce workspace could not be imported.");

            var provisioned = payload.GetProperty("workspaceProvisioned").GetBoolean();
            SetStatus(
                payload.GetProperty("statusMessage").GetString() ?? "Perforce settings were imported.",
                isError: !provisioned);
        });
    }

    private async Task LoadConnectionsAsync()
    {
        await RunBusyAsync(async () =>
        {
            var response = await _messageRouter.HandleAsync(
                new LauncherRequest(Guid.NewGuid().ToString("N"), "teabox-workspace-connections", _projectId),
                _windowLifetime.Token);
            if (!response.Success || response.Payload is not { } payload)
                throw new InvalidOperationException(response.Error ?? "Saved Perforce connections could not be loaded.");

            var connections = payload.GetProperty("connections")
                .Deserialize<TeaBoxPerforceConnectionProfile[]>(PayloadJsonOptions)
                ?? Array.Empty<TeaBoxPerforceConnectionProfile>();
            _projectName = payload.GetProperty("projectName").GetString();
            _defaultServer = payload.GetProperty("defaultServer").GetString();
            _defaultUserName = payload.GetProperty("defaultUserName").GetString();
            _defaultWorkspace = payload.GetProperty("defaultWorkspace").GetString();
            _hasConnectionConflict = payload.GetProperty("connectionConflict").GetBoolean();
            _defaultWorkspaceRoot = payload.GetProperty("defaultWorkspaceRoot").GetString();
            _defaultView = payload.GetProperty("defaultView").GetString();
            var hasSavedConnection = _defaultServer is not null || _defaultUserName is not null;
            var preferredIndex = _hasConnectionConflict
                ? -1
                : Array.FindIndex(connections, connection =>
                    (_defaultServer is null
                        || string.Equals(connection.Server, _defaultServer, StringComparison.OrdinalIgnoreCase))
                    && (_defaultUserName is null
                        || string.Equals(connection.UserName, _defaultUserName, StringComparison.OrdinalIgnoreCase)));
            _isLoadingSelections = true;
            ConnectionComboBox.ItemsSource = connections;
            ConnectionComboBox.SelectedIndex = preferredIndex >= 0
                ? preferredIndex
                : !_hasConnectionConflict && !hasSavedConnection && connections.Length > 0 ? 0 : -1;
            _isLoadingSelections = false;

            if (connections.Length == 0)
            {
                WorkspaceComboBox.ItemsSource = null;
                SetStatus("No saved TeaBox connection is available. Add a connection in TeaBox settings first.", isError: true);
                return;
            }

            if (_hasConnectionConflict)
            {
                SetStatus("Perforce server or user values conflict between TeaBox stores. Select a saved connection explicitly or resolve the conflict in settings.", isError: true);
                return;
            }

            if (hasSavedConnection && preferredIndex < 0)
            {
                SetStatus("The saved project connection is unavailable. Select another saved connection.", isError: true);
                return;
            }
        });

        if (ConnectionComboBox.SelectedItem is TeaBoxPerforceConnectionProfile)
            await RefreshWorkspacesAsync(preserveCurrentSelection: false, rememberConnection: true);
    }

    private async Task RefreshWorkspacesAsync(
        bool preserveCurrentSelection = true,
        bool rememberConnection = false)
    {
        if (_isBusy)
        {
            _refreshPending = true;
            return;
        }

        if (ConnectionComboBox.SelectedItem is not TeaBoxPerforceConnectionProfile connection)
            return;

        var currentWorkspace = preserveCurrentSelection
            ? (WorkspaceComboBox.SelectedItem as PerforceWorkspaceEntry)?.Client
            : null;
        var refreshed = false;
        _isLoadingSelections = true;
        WorkspaceComboBox.ItemsSource = null;
        WorkspaceComboBox.SelectedIndex = -1;
        _isLoadingSelections = false;

        await RunBusyAsync(async () =>
        {
            ClearWorkspaceSpec();
            if (rememberConnection)
            {
                var selectionResponse = await _messageRouter.HandleAsync(
                    new LauncherRequest(
                        Guid.NewGuid().ToString("N"),
                        "teabox-workspace-connection-select",
                        _projectId,
                        PerforceServer: connection.Server,
                        PerforceUserName: connection.UserName),
                    _windowLifetime.Token);
                if (!selectionResponse.Success)
                    throw new InvalidOperationException(selectionResponse.Error ?? "The saved Perforce connection could not be selected.");
            }

            var response = await _messageRouter.HandleAsync(
                new LauncherRequest(
                    Guid.NewGuid().ToString("N"),
                    "teabox-workspace-list",
                    _projectId,
                    PerforceServer: connection.Server,
                    PerforceUserName: connection.UserName),
                _windowLifetime.Token);
            if (!response.Success || response.Payload is not { } payload)
                throw new InvalidOperationException(response.Error ?? "Perforce workspaces could not be loaded.");

            var workspaces = payload.GetProperty("workspaces")
                .Deserialize<PerforceWorkspaceEntry[]>(PayloadJsonOptions)
                ?? Array.Empty<PerforceWorkspaceEntry>();
            var savedConnectionMatches =
                (_defaultServer is null
                    || string.Equals(connection.Server, _defaultServer, StringComparison.OrdinalIgnoreCase))
                && (_defaultUserName is null
                    || string.Equals(connection.UserName, _defaultUserName, StringComparison.OrdinalIgnoreCase));
            var selectedWorkspace = currentWorkspace is null
                ? null
                : workspaces.FirstOrDefault(workspace =>
                    string.Equals(workspace.Client, currentWorkspace, StringComparison.OrdinalIgnoreCase));
            if (selectedWorkspace is null && savedConnectionMatches && _defaultWorkspace is not null)
            {
                selectedWorkspace = workspaces.FirstOrDefault(workspace =>
                    string.Equals(workspace.Client, _defaultWorkspace, StringComparison.OrdinalIgnoreCase));
            }
            if (selectedWorkspace is null && workspaces.Length == 1)
                selectedWorkspace = workspaces[0];

            _isLoadingSelections = true;
            WorkspaceComboBox.ItemsSource = workspaces;
            WorkspaceComboBox.SelectedItem = selectedWorkspace;
            _isLoadingSelections = false;

            SetStatus(workspaces.Length == 0
                ? "No locally usable workspaces were found. Use Create in P4V to make one."
                : selectedWorkspace is null
                    ? "Choose a local workspace or create one in P4V."
                    : "The selected workspace preview reflects its live Perforce root and View.");
            refreshed = true;
        });

        if (refreshed && WorkspaceComboBox.SelectedItem is PerforceWorkspaceEntry)
            await ReadSelectedWorkspaceAsync();
    }

    private async Task ReadSelectedWorkspaceAsync()
    {
        if (ConnectionComboBox.SelectedItem is not TeaBoxPerforceConnectionProfile connection
            || WorkspaceComboBox.SelectedItem is not PerforceWorkspaceEntry workspace)
        {
            ClearWorkspaceSpec();
            return;
        }

        await RunBusyAsync(async () =>
        {
            ClearWorkspaceSpec();
            var response = await _messageRouter.HandleAsync(
                CreateRequest("teabox-workspace-read", connection, workspace.Client),
                _windowLifetime.Token);
            if (!response.Success || response.Payload is not { } payload)
                throw new InvalidOperationException(response.Error ?? "The Perforce workspace spec could not be read.");

            var spec = payload.Deserialize<PerforceWorkspaceSpec>(PayloadJsonOptions)
                ?? throw new InvalidDataException("The Perforce workspace spec response is empty.");
            WorkspaceRootTextBox.Text = spec.Root;
            WorkspaceViewTextBox.Text = spec.View;
            SetStatus("The preview reflects the live client spec. Edit mappings in P4V.");
        });
    }

    private async Task RunBusyAsync(Func<Task> operation)
    {
        if (_isBusy)
            return;

        SetBusy(true);
        try
        {
            await operation();
        }
        catch (OperationCanceledException) when (_windowLifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SetStatus(exception.Message, isError: true);
        }
        finally
        {
            SetBusy(false);
            var refreshPending = _refreshPending;
            _refreshPending = false;
            if (refreshPending && !_windowLifetime.IsCancellationRequested)
                await RefreshWorkspacesAsync(preserveCurrentSelection: true);
        }
    }

    private LauncherRequest CreateRequest(
        string type,
        TeaBoxPerforceConnectionProfile connection,
        string? workspace,
        string? suggestedWorkspaceName = null) =>
        new(
            Guid.NewGuid().ToString("N"),
            type,
            _projectId,
            PerforceServer: connection.Server,
            PerforceUserName: connection.UserName,
            PerforceWorkspace: workspace,
            PerforceWorkspaceNameSuggestion: suggestedWorkspaceName);

    private void ShowProjectDefaults()
    {
        WorkspaceRootTextBox.Text = _suggestedWorkspaceRoot ?? string.Empty;
        WorkspaceViewTextBox.Text = _defaultView?.Replace(
            "{Workspace}", _suggestedWorkspaceName ?? string.Empty, StringComparison.Ordinal) ?? string.Empty;
        WorkspaceRootLabel.Text = "Suggested workspace root";
        WorkspaceViewLabel.Text = "Suggested Client View from project JSON";
    }

    private void ClearWorkspaceSpec()
    {
        WorkspaceRootTextBox.Clear();
        WorkspaceViewTextBox.Clear();
        WorkspaceRootLabel.Text = "Workspace root";
        WorkspaceViewLabel.Text = "Client View from Perforce";
    }

    private void SetBusy(bool isBusy)
    {
        _isBusy = isBusy;
        ConnectionComboBox.IsEnabled = !isBusy;
        WorkspaceComboBox.IsEnabled = !isBusy;
        CreateWorkspaceButton.IsEnabled = !isBusy && ConnectionComboBox.SelectedItem is TeaBoxPerforceConnectionProfile;
        OpenP4VButton.IsEnabled = !isBusy
            && ConnectionComboBox.SelectedItem is TeaBoxPerforceConnectionProfile
            && WorkspaceComboBox.SelectedItem is PerforceWorkspaceEntry;
        ImportButton.IsEnabled = !isBusy && WorkspaceComboBox.SelectedItem is PerforceWorkspaceEntry;
    }

    private void SetStatus(string message, bool isError = false)
    {
        StatusTextBlock.Text = message;
        StatusTextBlock.Foreground = (System.Windows.Media.Brush)FindResource(
            isError ? "StatusErrorTextBrush" : "StatusTextBrush");
        StatusBorder.Background = (System.Windows.Media.Brush)FindResource(
            isError ? "StatusErrorSurfaceBrush" : "StatusSurfaceBrush");
        StatusBorder.BorderBrush = (System.Windows.Media.Brush)FindResource(
            isError ? "StatusErrorBorderBrush" : "StatusBorderBrush");
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void WorkspaceSetupWindow_Closed(object? sender, EventArgs e) => _windowLifetime.Cancel();
}
