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
    private readonly PerforceToolSetupService _perforceToolSetupService;
    private readonly string _workspaceSetupSessionId;
    private TeaBoxPasswordState _passwordState = TeaBoxPasswordState.Missing;
    private TeaBoxPerforceConnectionProfile? _firstUseConnection;
    private bool _isFirstUse;
    private bool _passwordRequired;
    private string? _defaultServer;
    private string? _defaultUserName;
    private string? _defaultWorkspace;
    private bool _hasConnectionConflict;
    private string? _defaultWorkspaceRoot;
    private string? _defaultView;
    private string? _projectName;
    private string? _suggestedWorkspaceName;
    private string? _suggestedWorkspaceRootBase;
    private string? _suggestedWorkspaceView;
    private readonly CancellationTokenSource _windowLifetime = new();
    private bool _isBusy;
    private bool _isLoadingSelections;
    private bool _hasActivated;
    private bool _refreshPending;
    private bool _autoCreateAttemptedForCurrentConnection;
    private bool _perforceToolsAvailable;
    private bool _isInstallProgressActive;
    private bool _isWorkspaceSyncProgressActive;

    public WorkspaceSetupWindow(
        string projectId,
        LauncherMessageRouter messageRouter,
        PerforceToolSetupService perforceToolSetupService)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        _projectId = projectId;
        _messageRouter = messageRouter ?? throw new ArgumentNullException(nameof(messageRouter));
        _perforceToolSetupService = perforceToolSetupService
            ?? throw new ArgumentNullException(nameof(perforceToolSetupService));
        InitializeComponent();
        _workspaceSetupSessionId = _messageRouter.BeginWorkspaceSetupSession(_projectId);
        SetBusy(false);
    }

    internal static string ResolveUserNameDefault(
        TeaBoxPerforceConnectionProfile? savedConnection,
        string? projectDefaultUserName) =>
        savedConnection?.UserName ?? projectDefaultUserName ?? string.Empty;

    internal static TeaBoxPerforceConnectionProfile CreateUserOverrideProfile(
        TeaBoxPerforceConnectionProfile selectedConnection,
        string userName)
    {
        ArgumentNullException.ThrowIfNull(selectedConnection);
        return selectedConnection with { UserName = userName };
    }

    internal static bool CanEditPerforceUser(
        bool isBusy,
        bool toolsAvailable,
        bool hasConnectionConflict,
        TeaBoxPasswordState passwordState) =>
        !isBusy
        && toolsAvailable
        && !hasConnectionConflict
        && passwordState is not (TeaBoxPasswordState.Conflict or TeaBoxPasswordState.Unreadable);

    internal static bool IsUserNameOverride(string? profileUserName, string? userName) =>
        !string.Equals(profileUserName, userName, StringComparison.Ordinal);

    internal static bool HasMatchingProtectedCredential(
        TeaBoxPasswordState passwordState,
        string? credentialServer,
        string? credentialUserName,
        string? requestedServer,
        string? requestedUserName) =>
        passwordState == TeaBoxPasswordState.Saved
        && string.Equals(credentialServer, requestedServer, StringComparison.OrdinalIgnoreCase)
        && string.Equals(credentialUserName, requestedUserName, StringComparison.Ordinal);

    internal static bool RequiresNewPerforcePasswordForUserOverride(
        string? profileUserName,
        string? userName,
        string? server,
        string? credentialServer,
        string? credentialUserName,
        TeaBoxPasswordState passwordState) =>
        IsUserNameOverride(profileUserName, userName)
        && !HasMatchingProtectedCredential(
            passwordState,
            credentialServer,
            credentialUserName,
            server,
            userName);

    internal static bool CanConnectFirstUse(
        string? server,
        string? userName,
        TeaBoxPasswordState passwordState,
        bool hasConnectionConflict) =>
        !hasConnectionConflict
        && passwordState is not (TeaBoxPasswordState.Conflict or TeaBoxPasswordState.Unreadable)
        && LauncherMessageRouter.IsSafePerforceLaunchValue(server)
        && LauncherMessageRouter.IsSafePerforceLaunchValue(userName);

    internal static TeaBoxPerforceConnectionProfile ResolveConnectionToRemember(
        TeaBoxPerforceConnectionProfile activeConnection,
        TeaBoxPerforceConnectionProfile? selectedSavedConnection) =>
        selectedSavedConnection ?? activeConnection;

    internal static string? ReadEnteredPerforcePassword(string? password) =>
        string.IsNullOrWhiteSpace(password) ? null : password;

    internal static bool ShouldUsePasswordBoundImport(
        bool isFirstUse,
        bool isUserNameOverride,
        TeaBoxPasswordState passwordState,
        string? enteredPassword) =>
        isFirstUse
        || isUserNameOverride
        || passwordState == TeaBoxPasswordState.Missing
        || !string.IsNullOrWhiteSpace(enteredPassword);

    internal static bool CanCreateFirstUseWorkspace(
        string? server,
        string? userName,
        TeaBoxPasswordState passwordState,
        bool hasConnectionConflict) =>
        !hasConnectionConflict
        && passwordState is not (TeaBoxPasswordState.Conflict or TeaBoxPasswordState.Unreadable)
        && LauncherMessageRouter.IsSafePerforceLaunchValue(server)
        && LauncherMessageRouter.IsSafePerforceLaunchValue(userName);

    internal static bool CanCreateSavedProfileUserOverrideWorkspace(
        bool isUserNameOverride,
        string? server,
        string? userName,
        TeaBoxPasswordState passwordState,
        bool hasConnectionConflict) =>
        isUserNameOverride
        && CanCreateFirstUseWorkspace(server, userName, passwordState, hasConnectionConflict);

    internal static bool CanCreateWorkspace(
        bool isBusy,
        bool toolsAvailable,
        bool hasAuthenticatedConnection) =>
        !isBusy && toolsAvailable && hasAuthenticatedConnection;

    internal static (string WorkspaceName, string WorkspaceRoot, string View) CreateFirstUseWorkspaceSuggestion(
        string windowsUserName,
        string projectName,
        string? workspaceRootTemplate,
        string? viewTemplate,
        IEnumerable<string>? existingWorkspaceNames = null)
    {
        var workspaceName = PerforceWorkspaceDefaults.CreateSuggestedWorkspaceNameForProjectUser(
            windowsUserName,
            projectName,
            existingWorkspaceNames);
        var workspaceRoot = PerforceWorkspaceDefaults.ResolveSuggestedWorkspaceRoot(
            workspaceRootTemplate,
            workspaceName);
        var view = viewTemplate?.Replace(
            "{Workspace}", workspaceName, StringComparison.Ordinal) ?? string.Empty;
        return (workspaceName, workspaceRoot, view);
    }

    internal static bool ShouldAutoCreateWorkspace(
        bool refreshSucceeded,
        int workspaceCount,
        bool alreadyAttempted) =>
        refreshSucceeded && workspaceCount == 0 && !alreadyAttempted;

    internal static PerforceWorkspaceEntry? SelectWorkspace(
        IReadOnlyList<PerforceWorkspaceEntry> workspaces,
        string? currentWorkspace,
        string? preferredWorkspace,
        string? configuredDefaultWorkspace)
    {
        ArgumentNullException.ThrowIfNull(workspaces);

        PerforceWorkspaceEntry? Find(string? name) => string.IsNullOrWhiteSpace(name)
            ? null
            : workspaces.FirstOrDefault(workspace =>
                string.Equals(workspace.Client, name, StringComparison.OrdinalIgnoreCase));

        return Find(currentWorkspace)
            ?? Find(preferredWorkspace)
            ?? Find(configuredDefaultWorkspace)
            ?? (workspaces.Count == 1 ? workspaces[0] : null);
    }

    private async void WorkspaceSetupWindow_Loaded(object sender, RoutedEventArgs e) =>
        await EnsurePerforceToolsAsync();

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
        if (_isLoadingSelections || _isBusy)
            return;

        ResetUserNameForSelectedConnection();
        await RefreshWorkspacesAsync(preserveCurrentSelection: false, rememberConnection: true);
    }

    private async void WorkspaceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isLoadingSelections && !_isBusy)
            await ReadSelectedWorkspaceAsync();
    }

    private async void OpenP4VButton_Click(object sender, RoutedEventArgs e)
    {
        if (GetActiveConnection() is not { } connection
            || WorkspaceComboBox.SelectedItem is not PerforceWorkspaceEntry workspace)
        {
            SetStatus("Select a workspace to edit. Use Create workspace to provision one when none is available.", isError: true);
            return;
        }

        await OpenP4VAsync(connection, workspace.Client);
    }

    private async void CreateWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        var connection = GetActiveConnection();
        if (connection is null && _isFirstUse
            && CanCreateFirstUseWorkspace(
                FirstUseServerTextBox.Text,
                FirstUseUserNameTextBox.Text,
                _passwordState,
                _hasConnectionConflict))
        {
            connection = new TeaBoxPerforceConnectionProfile(
                _projectName ?? _projectId,
                FirstUseServerTextBox.Text,
                FirstUseUserNameTextBox.Text);
        }

        if (connection is null)
        {
            SetStatus("Enter valid Perforce server/user values or select a saved connection.", isError: true);
            return;
        }

        if (!HasSessionConnection(connection))
        {
            SetStatus("Enter the Perforce password if needed, then press Connect before creating a workspace.", isError: true);
            return;
        }

        if (IsSavedProfileUserOverride
            && !CanCreateSavedProfileUserOverrideWorkspace(
                isUserNameOverride: true,
                connection.Server,
                connection.UserName,
                _passwordState,
                _hasConnectionConflict))
        {
            SetStatus("Enter a valid Perforce server and user before creating a workspace.", isError: true);
            return;
        }

        UpdateFirstUseWorkspaceSuggestion();
        _autoCreateAttemptedForCurrentConnection = true;
        var createPassword = ReadEnteredPerforcePassword(FirstUsePasswordBox.Password);
        await CreateWorkspaceAsync(connection, createPassword, automatic: false);
    }

    private async Task CreateWorkspaceAsync(
        TeaBoxPerforceConnectionProfile connection,
        string? password,
        bool automatic)
    {
        if (string.IsNullOrWhiteSpace(_suggestedWorkspaceName))
            UpdateFirstUseWorkspaceSuggestion();

        var request = CreateRequest(
            "teabox-workspace-create",
            connection,
            workspace: null,
            suggestedWorkspaceName: _suggestedWorkspaceName,
            workspaceRootOverride: GetEditedWorkspaceRootBase());
        string? workspaceName = null;
        string? workspaceRoot = null;
        string? statusMessage = null;
        await RunBusyAsync(async () =>
        {
            if (automatic)
                SetStatus("No usable workspace was found. Creating one from the project defaults.");
            else
                SetStatus("Creating the Perforce workspace.");

            var response = await _messageRouter.CreatePerforceWorkspaceFromSetupAsync(
                request,
                _workspaceSetupSessionId,
                password,
                _windowLifetime.Token);
            if (!response.Success || response.Payload is not { } payload)
                throw new InvalidOperationException(response.Error ?? "The Perforce workspace could not be created.");

            workspaceName = payload.GetProperty("workspaceName").GetString();
            workspaceRoot = payload.GetProperty("workspaceRoot").GetString();
            statusMessage = payload.GetProperty("statusMessage").GetString();
            if (string.IsNullOrWhiteSpace(workspaceName) || string.IsNullOrWhiteSpace(workspaceRoot))
                throw new InvalidDataException("The Perforce workspace create response is incomplete.");

            _suggestedWorkspaceName = workspaceName;
            _suggestedWorkspaceView = _defaultView?.Replace(
                "{Workspace}", workspaceName, StringComparison.Ordinal) ?? string.Empty;
            _defaultWorkspace = workspaceName;
            ShowProjectDefaults();
        });

        if (workspaceName is null)
            return;

        await RefreshWorkspacesAsync(
            preserveCurrentSelection: false,
            preferredWorkspace: workspaceName);
        SetStatus($"{statusMessage ?? "Workspace created."} Selected '{workspaceName}'. Import it when ready to save TeaBox settings and sync files.");
    }

    private async void FirstUseConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (await ConnectFirstUseAsync())
        {
            await RefreshWorkspacesAsync(
                preserveCurrentSelection: false,
                rememberConnection: ConnectionComboBox.SelectedItem is TeaBoxPerforceConnectionProfile);
        }
    }

    private void FirstUseConnectionTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingSelections)
            return;

        InvalidateFirstUseAuthentication();
        _passwordRequired = false;
        FirstUsePasswordBox.Clear();
        ClearWorkspaceSelection();
        UpdateFirstUseWorkspaceSuggestion();
        SetBusy(_isBusy);
    }

    private void FirstUseUserNameTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingSelections)
            return;

        InvalidateFirstUseAuthentication();
        _passwordRequired = ConnectionComboBox.SelectedItem is TeaBoxPerforceConnectionProfile selectedConnection
            && RequiresNewPerforcePasswordForUserOverride(
                selectedConnection.UserName,
                FirstUseUserNameTextBox.Text,
                selectedConnection.Server,
                _defaultServer,
                _defaultUserName,
                _passwordState);
        FirstUsePasswordBox.Clear();
        ClearWorkspaceSelection();
        if (_isFirstUse)
            UpdateFirstUseWorkspaceSuggestion();
        SetBusy(_isBusy);
    }

    private void FirstUsePasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSelections)
            return;

        InvalidateFirstUseAuthentication();
        SetBusy(_isBusy);
    }

    private async Task<bool> ConnectFirstUseAsync()
    {
        var server = GetCurrentServer();
        var userName = FirstUseUserNameTextBox.Text;
        var password = string.IsNullOrWhiteSpace(FirstUsePasswordBox.Password)
            ? null
            : FirstUsePasswordBox.Password;
        if (!CanConnectFirstUse(
                server,
                userName,
                _passwordState,
                _hasConnectionConflict))
        {
            SetStatus("Enter a valid server and user, and provide a password when required.", isError: true);
            return false;
        }

        var connected = false;
        await RunBusyAsync(async () =>
        {
            var login = await _messageRouter.ConnectFirstUsePerforceAsync(
                _workspaceSetupSessionId,
                _projectId,
                server!,
                userName,
                password,
                _windowLifetime.Token);
            if (!login.Succeeded)
            {
                _passwordRequired = _passwordState == TeaBoxPasswordState.Saved
                    && login.StatusMessage.StartsWith("Enter a password", StringComparison.OrdinalIgnoreCase);
                SetStatus(login.StatusMessage, isError: true);
                return;
            }

            _passwordRequired = false;
            _firstUseConnection = new TeaBoxPerforceConnectionProfile(
                _projectName ?? _projectId,
                server!,
                userName);
            SetStatus("Connected to Perforce. Workspaces can now be listed or created in P4V.");
            connected = true;
        });
        return connected;
    }

    private async Task OpenP4VAsync(
        TeaBoxPerforceConnectionProfile connection,
        string? workspace,
        string? suggestedWorkspaceName = null,
        bool useFirstUseCreateRoute = false)
    {
        await RunBusyAsync(async () =>
        {
            var request = CreateRequest("teabox-workspace-open", connection, workspace, suggestedWorkspaceName);
            var response = useFirstUseCreateRoute
                ? await _messageRouter.OpenFirstUsePerforceWorkspaceAsync(
                    request,
                    _workspaceSetupSessionId,
                    _windowLifetime.Token)
                : await _messageRouter.HandleAsync(request, _windowLifetime.Token);
            if (!response.Success)
                throw new InvalidOperationException(response.Error ?? "P4V could not be opened.");

            SetStatus(workspace is null
                ? useFirstUseCreateRoute
                    ? $"P4V's New Workspace form opened with suggested name '{_suggestedWorkspaceName}' and root '{WorkspaceRootTextBox.Text}'. Save in P4V, then enter a Perforce password and Connect to list or import the client; no TeaBox settings are saved until Import."
                    : $"P4V's New Workspace form opened with suggested name '{_suggestedWorkspaceName}' and root '{WorkspaceRootTextBox.Text}'. Review the View suggestion here, save in P4V, then return to this window; the list refreshes automatically."
                : $"P4V's Edit form opened for '{workspace}'. Save the mapping in P4V, then return to this window; the list refreshes automatically.");
        });
    }

    private async void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        if (GetActiveConnection() is not { } connection
            || WorkspaceComboBox.SelectedItem is not PerforceWorkspaceEntry workspace)
        {
            SetStatus("Select a connection and workspace first.", isError: true);
            return;
        }

        var enteredPassword = ReadEnteredPerforcePassword(FirstUsePasswordBox.Password);
        var requiresPasswordBoundImport = ShouldUsePasswordBoundImport(
            _isFirstUse,
            IsSavedProfileUserOverride,
            _passwordState,
            enteredPassword);
        if (requiresPasswordBoundImport && !HasSessionConnection(connection))
        {
            SetStatus("Connect with the current Perforce password before importing this workspace.", isError: true);
            return;
        }

        if (requiresPasswordBoundImport
            && (_passwordState == TeaBoxPasswordState.Missing || _passwordRequired)
            && enteredPassword is null)
        {
            SetStatus("A Perforce password is required before importing and syncing this workspace.", isError: true);
            return;
        }

        var workspaceProgress = new Progress<PerforceWorkspaceProvisionPhase>(ShowWorkspaceSyncProgress);
        _isWorkspaceSyncProgressActive = true;
        try
        {
            await RunBusyAsync(async () =>
            {
                var request = CreateRequest("teabox-workspace-import", connection, workspace.Client);
                var response = requiresPasswordBoundImport
                    ? await _messageRouter.ImportFirstUsePerforceWorkspaceAsync(
                        request,
                        _workspaceSetupSessionId,
                        enteredPassword,
                        _windowLifetime.Token,
                        workspaceProgress)
                    : await _messageRouter.HandleAsync(
                        request,
                        _windowLifetime.Token,
                        workspaceProgress);
                if (!response.Success || response.Payload is not { } payload)
                    throw new InvalidOperationException(response.Error ?? "The Perforce workspace could not be imported.");

                var provisioned = payload.GetProperty("workspaceProvisioned").GetBoolean();
                SetStatus(
                    payload.GetProperty("statusMessage").GetString() ?? "Perforce settings were imported.",
                    isError: !provisioned);
                if (requiresPasswordBoundImport)
                {
                    FirstUsePasswordBox.Clear();
                    _passwordState = TeaBoxPasswordState.Saved;
                    _passwordRequired = false;
                }
            });
        }
        finally
        {
            ClearWorkspaceSyncProgress();
        }
    }

    private async Task EnsurePerforceToolsAsync()
    {
        var configuredP4vPath = _messageRouter.ResolveConfiguredPerforceExecutable(_projectId);
        var availability = _perforceToolSetupService.Locate(configuredP4vPath);
        if (!availability.IsComplete)
        {
            SetStatus("Perforce tools are missing. Workspace setup requires both p4.exe and P4V.", isError: true);
            var answer = MessageBox.Show(
                this,
                "Workspace setup requires the Perforce command-line client (p4.exe) and P4V. Download and silently install the latest Perforce client now? Windows may request administrator approval.",
                "Install Perforce",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                SetStatus("Perforce tools are required for workspace discovery and project sync. No Perforce commands were run.", isError: true);
                return;
            }

            await RunBusyAsync(async () =>
            {
                _isInstallProgressActive = true;
                UpdateInstallProgress(new PerforceInstallProgress(PerforceInstallPhase.CheckingLatest));
                var progress = new Progress<PerforceInstallProgress>(UpdateInstallProgress);
                try
                {
                    availability = await _perforceToolSetupService.EnsureAvailableAsync(
                        installApproved: true,
                        cancellationToken: _windowLifetime.Token,
                        configuredP4vPath: configuredP4vPath,
                        progress: progress);
                    _perforceToolsAvailable = availability.IsComplete;
                    SetStatus("Perforce tools are ready. Loading saved connections.");
                }
                finally
                {
                    ClearInstallProgress();
                }
            });
        }
        else
        {
            _perforceToolsAvailable = true;
            SetBusy(false);
        }

        if (_perforceToolsAvailable)
            await LoadConnectionsAsync();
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
            _passwordState = Enum.TryParse(
                payload.GetProperty("passwordState").GetString(),
                ignoreCase: true,
                out TeaBoxPasswordState passwordState)
                ? passwordState
                : TeaBoxPasswordState.Unreadable;
            var hasSavedConnection = _defaultServer is not null || _defaultUserName is not null;
            var preferredIndex = _hasConnectionConflict
                ? -1
                : Array.FindIndex(connections, connection =>
                    (_defaultServer is null
                        || string.Equals(connection.Server, _defaultServer, StringComparison.OrdinalIgnoreCase))
                    && (_defaultUserName is null
                        || string.Equals(connection.UserName, _defaultUserName, StringComparison.Ordinal)));
            _isFirstUse = connections.Length == 0;
            _firstUseConnection = null;
            _isLoadingSelections = true;
            ConnectionComboBox.ItemsSource = connections;
            ConnectionComboBox.SelectedIndex = preferredIndex >= 0
                ? preferredIndex
                : !_hasConnectionConflict && !hasSavedConnection && connections.Length > 0 ? 0 : -1;
            FirstUseUserNameTextBox.Text = ResolveUserNameDefault(
                ConnectionComboBox.SelectedItem as TeaBoxPerforceConnectionProfile,
                _defaultUserName);
            if (_isFirstUse)
            {
                FirstUseServerTextBox.Text = _defaultServer ?? string.Empty;
                FirstUsePasswordBox.Clear();
                WorkspaceComboBox.ItemsSource = null;
                WorkspaceComboBox.SelectedIndex = -1;
            }
            _isLoadingSelections = false;
            UpdateFirstUseWorkspaceSuggestion();
            SetBusy(_isBusy);

            if (connections.Length == 0)
            {
                if (_hasConnectionConflict
                    || _passwordState is TeaBoxPasswordState.Conflict or TeaBoxPasswordState.Unreadable)
                {
                    SetStatus(
                        "Resolve Perforce connection or password conflicts in Project settings before connecting.",
                        isError: true);
                }
                else
                {
                    var hasConnectionDefaults =
                        LauncherMessageRouter.IsSafePerforceLaunchValue(_defaultServer)
                        && LauncherMessageRouter.IsSafePerforceLaunchValue(_defaultUserName);
                    SetStatus(_passwordState == TeaBoxPasswordState.Missing
                        ? hasConnectionDefaults
                            ? "Enter the Perforce password if needed, or use a valid CLI ticket, then press Connect to list workspaces or create one automatically. Import and initial sync require a Perforce password."
                            : "Enter a Perforce server and user, plus a password if needed or a valid CLI ticket, then press Connect. Discovery and creation require a successful connection."
                        : hasConnectionDefaults
                            ? "A matching protected Perforce password is available without display. Press Connect to verify this identity before discovery or workspace creation."
                            : "Enter a Perforce server and user; a matching protected password is reused without display. Press Connect before discovery or workspace creation.");
                }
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

            SetStatus(_passwordState == TeaBoxPasswordState.Saved
                ? "A matching protected Perforce password is available without display. Press Connect before listing or creating workspaces."
                : "Enter the Perforce password if needed, or use a valid CLI ticket, then press Connect before listing or creating workspaces.");
        });
    }

    private async Task RefreshWorkspacesAsync(
        bool preserveCurrentSelection = true,
        bool rememberConnection = false,
        string? preferredWorkspace = null)
    {
        if (_isBusy)
        {
            _refreshPending = true;
            return;
        }

        if (GetActiveConnection() is not { } connection)
            return;

        var connectionIsUsable = IsActiveConnectionUsable(connection);
        var currentWorkspace = preserveCurrentSelection
            ? (WorkspaceComboBox.SelectedItem as PerforceWorkspaceEntry)?.Client
            : null;
        var refreshed = false;
        var discoveredWorkspaceCount = -1;
        _isLoadingSelections = true;
        WorkspaceComboBox.ItemsSource = null;
        WorkspaceComboBox.SelectedIndex = -1;
        _isLoadingSelections = false;

        await RunBusyAsync(async () =>
        {
            ClearWorkspaceSpec();
            if (rememberConnection)
            {
                var connectionToRemember = ResolveConnectionToRemember(
                    connection,
                    ConnectionComboBox.SelectedItem as TeaBoxPerforceConnectionProfile);
                var selectionResponse = await _messageRouter.HandleAsync(
                    new LauncherRequest(
                        Guid.NewGuid().ToString("N"),
                        "teabox-workspace-connection-select",
                        _projectId,
                        PerforceServer: connectionToRemember.Server,
                        PerforceUserName: connectionToRemember.UserName),
                    _windowLifetime.Token);
                if (!selectionResponse.Success)
                    throw new InvalidOperationException(selectionResponse.Error ?? "The saved Perforce connection could not be selected.");
            }

            if (!connectionIsUsable)
            {
                ClearWorkspaceSelection();
                SetStatus("Enter the Perforce password if needed, then press Connect before listing or creating workspaces.", isError: true);
                return;
            }

            var response = await _messageRouter.HandleAsync(
                new LauncherRequest(
                    Guid.NewGuid().ToString("N"),
                    "teabox-workspace-list",
                    _projectId,
                    PerforceServer: connection.Server,
                    PerforceUserName: connection.UserName)
                {
                    NativeWorkspaceSetupSessionId = _workspaceSetupSessionId
                },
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
                    || string.Equals(connection.UserName, _defaultUserName, StringComparison.Ordinal));
            var selectedWorkspace = SelectWorkspace(
                workspaces,
                currentWorkspace,
                preferredWorkspace,
                savedConnectionMatches ? _defaultWorkspace : null);
            discoveredWorkspaceCount = workspaces.Length;

            _isLoadingSelections = true;
            WorkspaceComboBox.ItemsSource = workspaces;
            WorkspaceComboBox.SelectedItem = selectedWorkspace;
            _isLoadingSelections = false;

            if (selectedWorkspace is null && _isFirstUse)
                ShowProjectDefaults();

            SetStatus(workspaces.Length == 0
                ? "No locally usable workspace was found. Creating one from the project defaults."
                : selectedWorkspace is null
                    ? "Choose a local workspace or create one automatically."
                    : "The selected workspace preview reflects its live Perforce root and View.");
            refreshed = true;
        });

        if (ShouldAutoCreateWorkspace(refreshed, discoveredWorkspaceCount, _autoCreateAttemptedForCurrentConnection)
            && GetActiveConnection() is { } autoCreateConnection)
        {
            _autoCreateAttemptedForCurrentConnection = true;
            var autoCreatePassword = ReadEnteredPerforcePassword(FirstUsePasswordBox.Password);
            await CreateWorkspaceAsync(autoCreateConnection, autoCreatePassword, automatic: true);
            return;
        }

        if (refreshed && WorkspaceComboBox.SelectedItem is PerforceWorkspaceEntry)
            await ReadSelectedWorkspaceAsync();
    }

    private async Task ReadSelectedWorkspaceAsync()
    {
        if (GetActiveConnection() is not { } connection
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
            WorkspaceViewTextBox.Text = spec.View;
            WorkspaceViewLabel.Text = "Client View from Perforce";
            SetStatus("The selected workspace's live View is shown below. Edit mappings in P4V.");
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
        string? suggestedWorkspaceName = null,
        string? workspaceRootOverride = null) =>
        new(
            Guid.NewGuid().ToString("N"),
            type,
            _projectId,
            PerforceServer: connection.Server,
            PerforceUserName: connection.UserName,
            PerforceWorkspace: workspace,
            PerforceWorkspaceNameSuggestion: suggestedWorkspaceName,
            PerforceWorkspaceRootOverride: workspaceRootOverride)
        {
            NativeWorkspaceSetupSessionId = _workspaceSetupSessionId
        };

    private string? GetEditedWorkspaceRootBase()
    {
        var rootBase = WorkspaceRootTextBox.Text.Trim();
        return string.IsNullOrWhiteSpace(rootBase)
            || string.Equals(rootBase, _suggestedWorkspaceRootBase, StringComparison.OrdinalIgnoreCase)
                ? null
                : rootBase;
    }

    private void UpdateFirstUseWorkspaceSuggestion()
    {
        var editedRootBase = GetEditedWorkspaceRootBase();
        var suggestion = CreateFirstUseWorkspaceSuggestion(
            Environment.UserName,
            _projectName ?? _projectId,
            _defaultWorkspaceRoot,
            _defaultView,
            WorkspaceComboBox.Items.OfType<PerforceWorkspaceEntry>().Select(workspace => workspace.Client));
        _suggestedWorkspaceName = suggestion.WorkspaceName;
        _suggestedWorkspaceRootBase = suggestion.WorkspaceRoot;
        WorkspaceRootTextBox.Text = editedRootBase ?? suggestion.WorkspaceRoot;
        _suggestedWorkspaceView = suggestion.View;
        ShowProjectDefaults();
    }

    private void ShowProjectDefaults()
    {
        WorkspaceViewTextBox.Text = _suggestedWorkspaceView ?? string.Empty;
        WorkspaceViewLabel.Text = "Suggested Client View from project JSON";
    }

    private void ClearWorkspaceSpec()
    {
        WorkspaceViewTextBox.Clear();
        WorkspaceViewLabel.Text = "Client View from Perforce";
    }

    private TeaBoxPerforceConnectionProfile? GetActiveConnection()
    {
        if (ConnectionComboBox.SelectedItem is TeaBoxPerforceConnectionProfile savedConnection)
            return CreateUserOverrideProfile(savedConnection, FirstUseUserNameTextBox.Text);

        if (!_isFirstUse || _firstUseConnection is not { } firstUseConnection
            || !string.Equals(firstUseConnection.Server, FirstUseServerTextBox.Text, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(firstUseConnection.UserName, FirstUseUserNameTextBox.Text, StringComparison.Ordinal))
        {
            return null;
        }

        return firstUseConnection;
    }

    private bool IsSavedProfileUserOverride =>
        ConnectionComboBox.SelectedItem is TeaBoxPerforceConnectionProfile selectedConnection
        && IsUserNameOverride(selectedConnection.UserName, FirstUseUserNameTextBox.Text);

    private string? GetCurrentServer() => _isFirstUse
        ? FirstUseServerTextBox.Text
        : (ConnectionComboBox.SelectedItem as TeaBoxPerforceConnectionProfile)?.Server;

    private bool HasSessionConnection(TeaBoxPerforceConnectionProfile connection) =>
        _firstUseConnection is { } sessionConnection
        && string.Equals(sessionConnection.Server, connection.Server, StringComparison.OrdinalIgnoreCase)
        && string.Equals(sessionConnection.UserName, connection.UserName, StringComparison.Ordinal);

    private bool IsActiveConnectionUsable(TeaBoxPerforceConnectionProfile? connection) =>
        connection is not null && HasSessionConnection(connection);

    private void InvalidateFirstUseAuthentication()
    {
        _firstUseConnection = null;
        _autoCreateAttemptedForCurrentConnection = false;
        _messageRouter.InvalidateWorkspaceSetupAuthentication(_workspaceSetupSessionId);
    }

    private void ResetUserNameForSelectedConnection()
    {
        InvalidateFirstUseAuthentication();
        _passwordRequired = false;
        FirstUsePasswordBox.Clear();
        _isLoadingSelections = true;
        FirstUseUserNameTextBox.Text = ResolveUserNameDefault(
            ConnectionComboBox.SelectedItem as TeaBoxPerforceConnectionProfile,
            _defaultUserName);
        _isLoadingSelections = false;
        SetBusy(_isBusy);
    }

    private void ClearWorkspaceSelection()
    {
        _isLoadingSelections = true;
        WorkspaceComboBox.ItemsSource = null;
        WorkspaceComboBox.SelectedIndex = -1;
        _isLoadingSelections = false;
        ClearWorkspaceSpec();
    }

    private void SetBusy(bool isBusy)
    {
        _isBusy = isBusy;
        var canEditUser = CanEditPerforceUser(
            isBusy,
            _perforceToolsAvailable,
            _hasConnectionConflict,
            _passwordState);
        var showCredentials = true;
        var firstUseFieldsEnabled = canEditUser && _isFirstUse;
        var canConnect = showCredentials && CanConnectFirstUse(
            GetCurrentServer(),
            FirstUseUserNameTextBox.Text,
            _passwordState,
            _hasConnectionConflict);
        var canCreateFirstUse = _isFirstUse && CanCreateFirstUseWorkspace(
            GetCurrentServer(),
            FirstUseUserNameTextBox.Text,
            _passwordState,
            _hasConnectionConflict);
        var hasSavedConnection = ConnectionComboBox.SelectedItem is TeaBoxPerforceConnectionProfile;
        var activeConnection = GetActiveConnection();
        var canCreateSavedProfileOverride = CanCreateSavedProfileUserOverrideWorkspace(
            IsSavedProfileUserOverride,
            activeConnection?.Server,
            activeConnection?.UserName,
            _passwordState,
            _hasConnectionConflict);
        var hasActiveConnection = IsActiveConnectionUsable(activeConnection);
        var firstUseNeedsPassword = _passwordState == TeaBoxPasswordState.Missing || _passwordRequired;
        var firstUsePasswordAvailable = !firstUseNeedsPassword
            || !string.IsNullOrWhiteSpace(FirstUsePasswordBox.Password);

        ConnectionComboBox.Visibility = _isFirstUse ? Visibility.Collapsed : Visibility.Visible;
        FirstUseServerPanel.Visibility = _isFirstUse ? Visibility.Visible : Visibility.Collapsed;
        FirstUseCredentialPanel.Visibility = showCredentials ? Visibility.Visible : Visibility.Collapsed;
        FirstUsePasswordHint.Visibility = showCredentials ? Visibility.Visible : Visibility.Collapsed;
        FirstUseConnectButton.Visibility = showCredentials ? Visibility.Visible : Visibility.Collapsed;

        ConnectionComboBox.IsEnabled = !isBusy && _perforceToolsAvailable && !_isFirstUse;
        FirstUseServerTextBox.IsEnabled = firstUseFieldsEnabled;
        FirstUseUserNameTextBox.IsEnabled = canEditUser;
        FirstUsePasswordBox.IsEnabled = canEditUser && showCredentials;
        FirstUseConnectButton.IsEnabled = canEditUser && canConnect;
        WorkspaceComboBox.IsEnabled = !isBusy && _perforceToolsAvailable;
        WorkspaceRootTextBox.IsEnabled = !isBusy && _perforceToolsAvailable;
        var connectionValuesValid = _isFirstUse
            ? canCreateFirstUse
            : hasSavedConnection && (!IsSavedProfileUserOverride || canCreateSavedProfileOverride);
        CreateWorkspaceButton.IsEnabled = CanCreateWorkspace(
            isBusy,
            _perforceToolsAvailable,
            hasActiveConnection && connectionValuesValid);
        OpenP4VButton.IsEnabled = !isBusy
            && _perforceToolsAvailable
            && hasActiveConnection
            && WorkspaceComboBox.SelectedItem is PerforceWorkspaceEntry;
        ImportButton.IsEnabled = !isBusy
            && _perforceToolsAvailable
            && hasActiveConnection
            && WorkspaceComboBox.SelectedItem is PerforceWorkspaceEntry
            && (!showCredentials || firstUsePasswordAvailable);
    }

    internal static (bool IsIndeterminate, double Value, string Message) GetWorkspaceSyncProgressPresentation(
        PerforceWorkspaceProvisionPhase phase) => phase switch
    {
        PerforceWorkspaceProvisionPhase.InitialSyncStarted =>
            (true, 0, "The first sync may take a while..."),
        _ => throw new ArgumentOutOfRangeException(nameof(phase))
    };

    internal static (bool IsIndeterminate, double Value, string Message) GetInstallProgressPresentation(
        PerforceInstallProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return progress.Phase switch
        {
            PerforceInstallPhase.CheckingLatest =>
                (true, 0, "Checking the latest Perforce client version..."),
            PerforceInstallPhase.Downloading when progress.TotalBytes is > 0 =>
                CreateDeterminateDownloadPresentation(progress),
            PerforceInstallPhase.Downloading =>
                (true, 0, progress.BytesTransferred is > 0
                    ? $"Downloading the Perforce client ({progress.BytesTransferred.Value:N0} bytes received)..."
                    : "Downloading the Perforce client..."),
            PerforceInstallPhase.Verifying =>
                (true, 0, "Verifying the installer checksum and Perforce publisher signature..."),
            PerforceInstallPhase.Installing =>
                (true, 0, "Installing Perforce. Approve the Windows administrator prompt if shown."),
            _ => throw new ArgumentOutOfRangeException(nameof(progress))
        };
    }

    private static (bool IsIndeterminate, double Value, string Message) CreateDeterminateDownloadPresentation(
        PerforceInstallProgress progress)
    {
        var percentage = Math.Clamp(
            progress.BytesTransferred.GetValueOrDefault() * 100d / progress.TotalBytes!.Value,
            0d,
            100d);
        return (false, percentage, $"Downloading the Perforce client: {percentage:0}%");
    }

    private void ShowWorkspaceSyncProgress(PerforceWorkspaceProvisionPhase phase)
    {
        if (!_isWorkspaceSyncProgressActive || _isInstallProgressActive || _windowLifetime.IsCancellationRequested)
            return;

        var presentation = GetWorkspaceSyncProgressPresentation(phase);
        PerforceInstallProgressBar.Visibility = Visibility.Visible;
        PerforceInstallProgressBar.IsIndeterminate = presentation.IsIndeterminate;
        PerforceInstallProgressBar.Value = presentation.Value;
        SetStatus(presentation.Message);
    }

    private void ClearWorkspaceSyncProgress()
    {
        _isWorkspaceSyncProgressActive = false;
        if (_isInstallProgressActive)
            return;

        PerforceInstallProgressBar.IsIndeterminate = false;
        PerforceInstallProgressBar.Value = 0;
        PerforceInstallProgressBar.Visibility = Visibility.Collapsed;
    }

    private void UpdateInstallProgress(PerforceInstallProgress progress)
    {
        if (!_isInstallProgressActive)
            return;

        var presentation = GetInstallProgressPresentation(progress);
        PerforceInstallProgressBar.Visibility = Visibility.Visible;
        PerforceInstallProgressBar.IsIndeterminate = presentation.IsIndeterminate;
        PerforceInstallProgressBar.Value = presentation.Value;
        SetStatus(presentation.Message);
    }

    private void ClearInstallProgress()
    {
        _isInstallProgressActive = false;
        PerforceInstallProgressBar.IsIndeterminate = false;
        PerforceInstallProgressBar.Value = 0;
        PerforceInstallProgressBar.Visibility = Visibility.Collapsed;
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

    private void WorkspaceSetupWindow_Closed(object? sender, EventArgs e)
    {
        _windowLifetime.Cancel();
        _messageRouter.EndWorkspaceSetupSession(_workspaceSetupSessionId);
        FirstUsePasswordBox.Clear();
    }
}
