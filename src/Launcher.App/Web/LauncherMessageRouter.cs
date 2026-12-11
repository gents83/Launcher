using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Launcher.Core.Artwork;
using Launcher.Core.Actions;
using Launcher.Core.Configuration;
using Launcher.Core.Processes;
using Launcher.App.Perforce;
using Launcher.App.Settings;

namespace Launcher.App.Web;

public sealed class LauncherMessageRouter
{
    public const int MaximumMessageSizeBytes = 64 * 1024;

    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        MaxDepth = 8,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static readonly JsonSerializerOptions PayloadJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly IProcessLauncher _processLauncher;
    private readonly ITeaBoxProjectSettingsStore _teaBoxSettingsStore;
    private readonly IPerforceLoginService _perforceLoginService;
    private readonly IPerforceWorkspaceProvisioner? _perforceWorkspaceProvisioner;
    private readonly IPerforceWorkspaceCatalog? _perforceWorkspaceCatalog;
    private readonly IP4vWorkspaceFormAutomation? _p4vWorkspaceFormAutomation;
    private readonly IPerforceToolLocator _perforceToolLocator;
    private readonly string? _launcherRoot;
    private readonly bool _testMode;
    private readonly Func<CancellationToken, Task<LauncherConfiguration>> _reloadConfiguration;
    private readonly string _artworkHostName;
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly SemaphoreSlim _perforceLoginLock = new(1, 1);
    private readonly PerforceLaunchQueue _perforceLaunchQueue = new();
    private readonly ConcurrentDictionary<string, TeaBoxPerforceConnectionProfile> _selectedPerforceConnections =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, WorkspaceSetupSession> _workspaceSetupSessions =
        new(StringComparer.Ordinal);
    private LauncherConfiguration _configuration;

    public LauncherMessageRouter(
        LauncherConfiguration configuration,
        IProcessLauncher processLauncher,
        bool testMode,
        Func<CancellationToken, Task<LauncherConfiguration>> reloadConfiguration,
        ITeaBoxProjectSettingsStore teaBoxSettingsStore,
        IPerforceLoginService perforceLoginService,
        string? artworkHostName = null,
        IPerforceWorkspaceProvisioner? perforceWorkspaceProvisioner = null,
        string? launcherRoot = null,
        IPerforceWorkspaceCatalog? perforceWorkspaceCatalog = null,
        IP4vWorkspaceFormAutomation? p4vWorkspaceFormAutomation = null,
        IPerforceToolLocator? perforceToolLocator = null)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _processLauncher = processLauncher ?? throw new ArgumentNullException(nameof(processLauncher));
        _reloadConfiguration = reloadConfiguration ?? throw new ArgumentNullException(nameof(reloadConfiguration));
        _teaBoxSettingsStore = teaBoxSettingsStore ?? throw new ArgumentNullException(nameof(teaBoxSettingsStore));
        _perforceLoginService = perforceLoginService ?? throw new ArgumentNullException(nameof(perforceLoginService));
        _perforceWorkspaceProvisioner = perforceWorkspaceProvisioner;
        _perforceWorkspaceCatalog = perforceWorkspaceCatalog;
        _p4vWorkspaceFormAutomation = p4vWorkspaceFormAutomation;
        _perforceToolLocator = perforceToolLocator ?? new PerforceToolLocator();
        _launcherRoot = string.IsNullOrWhiteSpace(launcherRoot) ? null : Path.GetFullPath(launcherRoot);
        _artworkHostName = artworkHostName ?? LauncherHostOrigin.CreateArtworkHost(
            typeof(LauncherMessageRouter).Assembly.GetName().Version
                ?? throw new InvalidOperationException("The launcher assembly has no version."));
        _testMode = testMode;
    }

    public LauncherConfiguration Configuration => Volatile.Read(ref _configuration);

    internal string? ResolveConfiguredPerforceExecutable(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return null;

        var project = Configuration.Projects.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, projectId, StringComparison.OrdinalIgnoreCase));
        if (project is null)
            return null;

        try
        {
            return ResolveConfiguredPerforcePlan(project).Executable;
        }
        catch (Exception exception) when (
            exception is InvalidDataException or ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    internal string BeginWorkspaceSetupSession(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new ArgumentException("A project id is required.", nameof(projectId));

        var project = Configuration.Projects.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, projectId, StringComparison.OrdinalIgnoreCase));
        if (project?.TeaBox is null)
            throw new InvalidOperationException("The selected project is unavailable for Workspace Setup.");
        if (project.PerforceStream is not null)
            throw new InvalidOperationException("Stream projects must use their configured workspace setup flow.");

        while (true)
        {
            var sessionId = Guid.NewGuid().ToString("N");
            if (_workspaceSetupSessions.TryAdd(sessionId, new WorkspaceSetupSession(project.Id, null)))
                return sessionId;
        }
    }

    internal void EndWorkspaceSetupSession(string sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
            _workspaceSetupSessions.TryRemove(sessionId, out _);
    }

    internal void InvalidateWorkspaceSetupAuthentication(string sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId)
            && _workspaceSetupSessions.TryGetValue(sessionId, out var session))
        {
            _workspaceSetupSessions[sessionId] = session with
            {
                Connection = null,
                AuthenticatedPasswordFingerprint = null
            };
        }
    }

    internal string? GetInitialWorkspaceSetupProjectId()
    {
        var configuration = Configuration;
        var project = configuration.Projects.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, configuration.DefaultProjectId, StringComparison.OrdinalIgnoreCase))
            ?? configuration.Projects.FirstOrDefault();
        if (project?.TeaBox is null || project.PerforceStream is not null)
            return null;

        try
        {
            var settings = _teaBoxSettingsStore.Load(project);
            if (HasFieldConflict(settings.PerforceServer)
                || HasFieldConflict(settings.PerforceUserName)
                || HasFieldConflict(settings.PerforceWorkspace)
                || HasFieldConflict(settings.WorkspaceRoot)
                || settings.PasswordState is TeaBoxPasswordState.Conflict or TeaBoxPasswordState.Unreadable
                || !string.IsNullOrWhiteSpace(settings.PerforceWorkspace.Value))
            {
                return null;
            }

            var hasSavedProjectConnection = _teaBoxSettingsStore.ListPerforceConnections().Any(connection =>
                string.Equals(connection.DisplayName, settings.ProjectName, StringComparison.OrdinalIgnoreCase)
                && (settings.PerforceServer.Value is null
                    || string.Equals(connection.Server, settings.PerforceServer.Value, StringComparison.OrdinalIgnoreCase))
                && (settings.PerforceUserName.Value is null
                    || string.Equals(connection.UserName, settings.PerforceUserName.Value, StringComparison.Ordinal)));
            return hasSavedProjectConnection ? null : project.Id;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal async Task<PerforceLoginResult> ConnectFirstUsePerforceAsync(
        string sessionId,
        string projectId,
        string server,
        string userName,
        string? password,
        CancellationToken cancellationToken = default)
    {
        if (!_workspaceSetupSessions.TryGetValue(sessionId, out var session)
            || !string.Equals(session.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
        {
            return new PerforceLoginResult(false, "This Workspace Setup session is no longer active.");
        }

        InvalidateWorkspaceSetupAuthentication(sessionId);

        var project = Configuration.Projects.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, projectId, StringComparison.OrdinalIgnoreCase));
        if (project?.TeaBox is null || project.PerforceStream is not null)
            return new PerforceLoginResult(false, "This project cannot use classic Perforce workspace setup.");
        if (!IsSafePerforceLaunchValue(server) || !IsSafePerforceLaunchValue(userName))
            return new PerforceLoginResult(false, "Enter a valid Perforce server and user.");

        TeaBoxProjectSettingsSnapshot settings;
        try
        {
            settings = _teaBoxSettingsStore.Load(project);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new PerforceLoginResult(false, "Project Perforce settings could not be loaded. Resolve them in Project settings.");
        }

        if (HasFieldConflict(settings.PerforceServer) || HasFieldConflict(settings.PerforceUserName))
            return new PerforceLoginResult(false, "Resolve Perforce server or user conflicts in Project settings before connecting.");
        if (settings.PasswordState is TeaBoxPasswordState.Conflict or TeaBoxPasswordState.Unreadable)
            return new PerforceLoginResult(false, "Resolve the saved Perforce password in Project settings before connecting.");

        TeaBoxPerforceCredentials? credentials = null;
        var loadedMatchingProtectedCredential = false;
        if (!string.IsNullOrWhiteSpace(password))
        {
            credentials = new TeaBoxPerforceCredentials(
                server,
                userName,
                string.Empty,
                password,
                project.WorkspaceRoot);
        }
        else
        {
            try
            {
                var savedCredentials = _teaBoxSettingsStore.LoadPerforceConnectionCredentials(project);
                if (string.Equals(savedCredentials.PerforceServer, server, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(savedCredentials.PerforceUserName, userName, StringComparison.Ordinal))
                {
                    credentials = savedCredentials;
                    loadedMatchingProtectedCredential = true;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A valid ticket for the selected identity may still authorize this session.
            }
        }

        var authenticatedWithPassword = credentials is not null
            && !string.IsNullOrWhiteSpace(credentials.Password);
        var cliTicketValidated = false;
        if (authenticatedWithPassword)
        {
            var loginSucceeded = false;
            await _perforceLoginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var loginResult = await _perforceLoginService.LoginAsync(
                    credentials!,
                    includeWorkspaceContext: false,
                    cancellationToken).ConfigureAwait(false);
                loginSucceeded = loginResult.Succeeded;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // A stale saved password may coexist with a valid CLI ticket.
            }
            finally
            {
                _perforceLoginLock.Release();
            }

            if (!loginSucceeded)
            {
                if (!loadedMatchingProtectedCredential
                    || !await HasValidPerforceCliTicketAsync(server, userName, cancellationToken).ConfigureAwait(false))
                {
                    return new PerforceLoginResult(
                        false,
                        "Perforce login failed. Verify the server, user, and password, then press Connect again.");
                }

                cliTicketValidated = true;
                authenticatedWithPassword = false;
            }
        }

        if (!authenticatedWithPassword && !cliTicketValidated)
        {
            if (!await HasValidPerforceCliTicketAsync(server, userName, cancellationToken).ConfigureAwait(false))
            {
                return new PerforceLoginResult(
                    false,
                    _perforceWorkspaceCatalog is null
                        ? "Enter a Perforce password, or configure a valid CLI ticket for this server and user, then press Connect."
                        : "Connect failed. Enter the Perforce password for the selected server and user, then press Connect again.");
            }

            cliTicketValidated = true;
        }

        if (!_workspaceSetupSessions.TryGetValue(sessionId, out var activeSession)
            || !string.Equals(activeSession.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase))
        {
            return new PerforceLoginResult(false, "This Workspace Setup session is no longer active.");
        }

        _workspaceSetupSessions[sessionId] = activeSession with
        {
            Connection = new TeaBoxPerforceConnectionProfile(project.Name, server, userName),
            AuthenticatedPasswordFingerprint = authenticatedWithPassword
                ? CreatePasswordFingerprint(credentials!.Password)
                : null
        };
        return new PerforceLoginResult(
            true,
            authenticatedWithPassword
                ? "Perforce login succeeded."
                : "Connected using the valid Perforce CLI ticket.");
    }

    private async Task<bool> HasValidPerforceCliTicketAsync(
        string server,
        string userName,
        CancellationToken cancellationToken)
    {
        if (_perforceWorkspaceCatalog is null)
            return false;

        try
        {
            await _perforceWorkspaceCatalog.ListWorkspacesAsync(server, userName, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<LauncherResponse> HandleAsync(
        LauncherRequest request,
        CancellationToken cancellationToken = default,
        IProgress<PerforceWorkspaceProvisionPhase>? workspaceProgress = null,
        IProgress<LauncherOperationOutputEvent>? operationOutput = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestId = request.RequestId ?? string.Empty;
        if (string.IsNullOrWhiteSpace(requestId))
        {
            return Failure(string.Empty, "A requestId is required.");
        }

        if (string.IsNullOrWhiteSpace(request.Type))
        {
            return Failure(requestId, "A request type is required.");
        }

        if (request.PerforceWorkspaceNameSuggestion is not null
            && request.Type != "teabox-workspace-open")
        {
            return Failure(requestId, "A workspace name suggestion is valid only for a P4V create request.");
        }

        if (request.Type == "perforce-login")
        {
            return await PerforceLoginAsync(request, requestId, cancellationToken).ConfigureAwait(false);
        }

        if (request.Type == "launch")
        {
            try
            {
                return await LaunchAsync(request, requestId, cancellationToken, operationOutput).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                return Failure(requestId, exception.Message);
            }
        }

        await _requestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return request.Type switch
            {
                "catalog" => Success(requestId, CreateCatalogPayload(Configuration)),
                "perforce-latest-synced-change" => await LatestSyncedChangeAsync(request, requestId, cancellationToken).ConfigureAwait(false),
                "refresh" => await RefreshAsync(requestId, cancellationToken).ConfigureAwait(false),
                "teabox-settings-load" => await LoadTeaBoxSettingsAsync(
                    request,
                    requestId,
                    cancellationToken).ConfigureAwait(false),
                "teabox-workspace-connections" => LoadPerforceConnections(request, requestId),
                "teabox-workspace-connection-select" => SelectPerforceConnection(request, requestId),
                "teabox-workspace-setup-open" => RequestWorkspaceSetupWindow(request, requestId),
                "teabox-workspace-list" => await ListPerforceWorkspacesAsync(request, requestId, cancellationToken).ConfigureAwait(false),
                "teabox-workspace-read" => await ReadPerforceWorkspaceAsync(request, requestId, cancellationToken).ConfigureAwait(false),
                "teabox-workspace-import" => await ImportPerforceWorkspaceAsync(
                    request,
                    requestId,
                    cancellationToken,
                    workspaceProgress: workspaceProgress).ConfigureAwait(false),
                "teabox-workspace-open" => await OpenPerforceWorkspaceAsync(request, requestId, cancellationToken).ConfigureAwait(false),
                "teabox-settings-save" => await SaveTeaBoxSettingsAsync(request, requestId, cancellationToken).ConfigureAwait(false),
                _ => Failure(requestId, $"Unknown request type: {request.Type}")
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Failure(requestId, exception.Message);
        }
        finally
        {
            _requestLock.Release();
        }
    }

    public async Task<LauncherResponse> HandleMessageAsync(
        string? message,
        CancellationToken cancellationToken = default,
        IProgress<LauncherOperationOutputEvent>? operationOutput = null)
    {
        if (string.IsNullOrEmpty(message))
        {
            return Failure(string.Empty, "The message must be a JSON object.");
        }

        if (Encoding.UTF8.GetByteCount(message) > MaximumMessageSizeBytes)
        {
            return Failure(string.Empty, $"The message exceeds the {MaximumMessageSizeBytes}-byte limit.");
        }

        var requestId = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(message, new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Failure(string.Empty, "The message must be a JSON object.");
            }

            if (document.RootElement.TryGetProperty("requestId", out var requestIdElement) &&
                requestIdElement.ValueKind == JsonValueKind.String)
            {
                requestId = requestIdElement.GetString() ?? string.Empty;
            }

            var request = document.RootElement.Deserialize<LauncherRequest>(RequestJsonOptions);
            if (request is null)
            {
                return Failure(requestId, "The message does not contain a valid request.");
            }

            request = request with
            {
                HasSettingsProperty = document.RootElement.TryGetProperty("settings", out _)
            };
            return await HandleAsync(request, cancellationToken, operationOutput: operationOutput).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return Failure(requestId, "The message contains malformed or unsupported JSON.");
        }
    }

    private async Task<LauncherResponse> PerforceLoginAsync(
        LauncherRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        await _perforceLoginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (request.ActionId is not null || request.HasSettingsProperty || request.Settings is not null)
            {
                return Failure(requestId, "A Perforce login request accepts only projectId.");
            }

            var configuration = Configuration;
            var project = string.IsNullOrWhiteSpace(request.ProjectId)
                ? null
                : configuration.Projects.FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, request.ProjectId, StringComparison.OrdinalIgnoreCase));
            if (project is null || !string.IsNullOrWhiteSpace(project.Error) || !CanConfigureTeaBox(project))
            {
                return Success(
                    requestId,
                    new PerforceLoginResult(false, "Perforce login is not available for this project."));
            }

            TeaBoxPerforceCredentials credentials;
            try
            {
                credentials = _teaBoxSettingsStore.LoadPerforceCredentials(project);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return Success(
                    requestId,
                    new PerforceLoginResult(false, "Saved Perforce credentials are unavailable."));
            }

            try
            {
                var result = await _perforceLoginService
                    .LoginAsync(credentials, cancellationToken)
                    .ConfigureAwait(false);
                return Success(requestId, result);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return Success(
                    requestId,
                    new PerforceLoginResult(false, "Perforce login failed. Check your credentials and connection."));
            }
        }
        finally
        {
            _perforceLoginLock.Release();
        }
    }

    private async Task<LauncherResponse> LatestSyncedChangeAsync(
        LauncherRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (request.ActionId is not null
            || request.HasSettingsProperty
            || request.Settings is not null
            || request.PerforceServer is not null
            || request.PerforceUserName is not null
            || request.PerforceWorkspace is not null)
        {
            return Failure(requestId, "A latest-synced-change request accepts only projectId.");
        }

        var project = ResolveTeaBoxProject(request.ProjectId, requestId, out var errorResponse);
        if (project is null)
            return errorResponse!;

        if (_perforceWorkspaceCatalog is null)
            return Success(requestId, new LatestSyncedChangePayload(null));

        try
        {
            var settings = _teaBoxSettingsStore.Load(project);
            var server = settings.PerforceServer.Value;
            var user = settings.PerforceUserName.Value;
            var workspace = settings.PerforceWorkspace.Value;
            if (HasFieldConflict(settings.PerforceServer)
                || HasFieldConflict(settings.PerforceUserName)
                || HasFieldConflict(settings.PerforceWorkspace)
                || !IsSafePerforceLaunchValue(server)
                || !IsSafePerforceLaunchValue(user)
                || !IsSafePerforceLaunchValue(workspace)
                || !IsSavedPerforceConnection(server!, user!))
            {
                return Success(requestId, new LatestSyncedChangePayload(null));
            }

            var changeNumber = await _perforceWorkspaceCatalog.GetLatestSyncedChangeAsync(
                server!,
                user!,
                workspace!,
                cancellationToken).ConfigureAwait(false);
            return Success(requestId, new LatestSyncedChangePayload(changeNumber));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Success(requestId, new LatestSyncedChangePayload(null));
        }
    }

    private Task<LauncherResponse> LaunchAsync(
        LauncherRequest request,
        string requestId,
        CancellationToken cancellationToken,
        IProgress<LauncherOperationOutputEvent>? operationOutput)
    {
        if (string.Equals(request.ActionId, "button:open-perforce", StringComparison.OrdinalIgnoreCase))
        {
            return _perforceLaunchQueue.EnqueueAsync(
                queuedCancellationToken => LaunchCoreAsync(
                    request,
                    requestId,
                    queuedCancellationToken,
                    operationOutput),
                cancellationToken);
        }

        return LaunchCoreAsync(request, requestId, cancellationToken, operationOutput);
    }

    private async Task<LauncherResponse> LaunchCoreAsync(
        LauncherRequest request,
        string requestId,
        CancellationToken cancellationToken,
        IProgress<LauncherOperationOutputEvent>? operationOutput)
    {
        if (string.IsNullOrWhiteSpace(request.ProjectId) || string.IsNullOrWhiteSpace(request.ActionId))
        {
            return Failure(requestId, "A launch request requires projectId and actionId.");
        }

        var configuration = Configuration;
        var plan = ActionResolver.Resolve(configuration.Projects, request.ProjectId, request.ActionId);
        if (string.Equals(request.ActionId, "button:open-perforce", StringComparison.OrdinalIgnoreCase)
            && plan.Arguments.Count == 0)
        {
            plan = plan with
            {
                Arguments = Array.AsReadOnly(["-p", "{PerforceServer}", "-u", "{PerforceUserName}"])
            };
        }

        var isDashboardPerforceLaunch = string.Equals(
            request.ActionId,
            "button:open-perforce",
            StringComparison.OrdinalIgnoreCase);
        string? dashboardServer = null;
        string? dashboardUser = null;
        string? dashboardWorkspace = null;
        var requiresServer = plan.Arguments.Any(argument => argument.Contains("{PerforceServer}", StringComparison.Ordinal));
        var requiresUser = plan.Arguments.Any(argument => argument.Contains("{PerforceUserName}", StringComparison.Ordinal));
        var requiresWorkspace = plan.Arguments.Any(argument => argument.Contains("{PerforceWorkspace}", StringComparison.Ordinal));
        if (isDashboardPerforceLaunch)
        {
            var project = configuration.Projects.First(candidate =>
                string.Equals(candidate.Id, request.ProjectId, StringComparison.OrdinalIgnoreCase));
            TeaBoxPerforceConnectionSettings settings;
            try
            {
                settings = _teaBoxSettingsStore.LoadPerforceConnectionSettings(project);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return Failure(requestId, "Saved Perforce workspace settings are unavailable.");
            }

            _selectedPerforceConnections.TryGetValue(request.ProjectId!, out var selectedConnection);
            dashboardServer = selectedConnection?.Server ?? settings.PerforceServer.Value;
            dashboardUser = selectedConnection?.UserName ?? settings.PerforceUserName.Value;
            if (HasFieldConflict(settings.PerforceWorkspace))
            {
                return Failure(requestId,
                    "Resolve the saved Perforce workspace conflict in Project settings before opening P4V.");
            }

            var savedWorkspace = settings.PerforceWorkspace.Value;
            dashboardWorkspace = string.IsNullOrWhiteSpace(savedWorkspace) ? null : savedWorkspace;
            if (!IsSafePerforceLaunchValue(dashboardServer)
                || !IsSafePerforceLaunchValue(dashboardUser))
            {
                return Failure(requestId, "Select a saved Perforce connection before opening P4V.");
            }

            if (dashboardWorkspace is not null && !IsSafePerforceLaunchValue(dashboardWorkspace))
                return Failure(requestId, "Import a valid Perforce workspace before opening P4V.");

            try
            {
                plan = plan with
                {
                    Arguments = BuildPerforceLaunchArguments(
                        plan.Arguments,
                        dashboardServer!,
                        dashboardUser!,
                        dashboardWorkspace)
                };
            }
            catch (InvalidDataException exception)
            {
                return Failure(requestId, exception.Message);
            }
        }
        else if (requiresServer || requiresUser || requiresWorkspace)
        {
            var project = configuration.Projects.First(candidate =>
                string.Equals(candidate.Id, request.ProjectId, StringComparison.OrdinalIgnoreCase));
            TeaBoxProjectSettingsSnapshot settings;
            try
            {
                settings = _teaBoxSettingsStore.Load(project);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return Failure(requestId, "Saved Perforce workspace settings are unavailable.");
            }

            _selectedPerforceConnections.TryGetValue(request.ProjectId!, out var selectedConnection);
            var server = selectedConnection?.Server ?? settings.PerforceServer.Value;
            var user = selectedConnection?.UserName ?? settings.PerforceUserName.Value;
            var workspace = settings.PerforceWorkspace.Value;
            if ((requiresServer && !IsSafePerforceLaunchValue(server))
                || (requiresUser && !IsSafePerforceLaunchValue(user))
                || (requiresWorkspace && !IsSafePerforceLaunchValue(workspace)))
            {
                return Failure(requestId, requiresWorkspace
                    ? "Import a valid Perforce workspace before opening P4V."
                    : "Select a saved Perforce connection before opening P4V.");
            }

            plan = plan with
            {
                Arguments = Array.AsReadOnly(plan.Arguments.Select(argument =>
                    argument
                        .Replace("{PerforceServer}", server ?? string.Empty, StringComparison.Ordinal)
                        .Replace("{PerforceUserName}", user ?? string.Empty, StringComparison.Ordinal)
                        .Replace("{PerforceWorkspace}", workspace ?? string.Empty, StringComparison.Ordinal)).ToArray())
            };
        }

        var outputProgress = operationOutput is not null && !string.IsNullOrWhiteSpace(request.OperationId)
            ? new OperationOutputProgressAdapter(request.OperationId, operationOutput)
            : null;
        var requiresWorkspaceSelection = isDashboardPerforceLaunch
            && dashboardWorkspace is not null
            && !_testMode;
        if (requiresWorkspaceSelection && _p4vWorkspaceFormAutomation is null)
        {
            return Failure(requestId,
                "P4V workspace selection is unavailable. Use the Connection menu in P4V.");
        }

        var matchingP4vProcessIds = requiresWorkspaceSelection
            ? P4vWorkspaceFormAutomation.ResolveP4vProcessIds(
                launchedProcessId: 0,
                dashboardServer!,
                dashboardUser!,
                GetP4vProcessWindows())
            : Array.Empty<int>();
        if (matchingP4vProcessIds.Length > 1)
        {
            return Failure(requestId,
                "Multiple P4V windows match the saved connection. Close the duplicate windows and retry.");
        }

        var result = matchingP4vProcessIds.Length == 1
            ? new LaunchResult(
                plan.Executable,
                plan.Arguments,
                plan.WorkingDirectory,
                TestMode: false,
                ProcessId: matchingP4vProcessIds[0],
                ExitCode: null)
            : await _processLauncher
                .LaunchAsync(plan, _testMode, cancellationToken, outputProgress)
                .ConfigureAwait(false);

        if (!requiresWorkspaceSelection)
            return Success(requestId, result);

        if (result.ProcessId is not int p4vProcessId)
        {
            return Failure(requestId,
                "P4V started, but its workspace could not be selected automatically.");
        }

        try
        {
            await _p4vWorkspaceFormAutomation!
                .OpenWorkspaceFormAsync(
                    new P4vWorkspaceFormRequest(
                        p4vProcessId,
                        dashboardServer!,
                        dashboardUser!,
                        P4vWorkspaceFormAction.Switch,
                        dashboardWorkspace!,
                        WorkspaceRoot: null),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (P4vWorkspaceFormAutomationException exception)
        {
            return Failure(requestId, exception.Message);
        }
        catch (Exception)
        {
            return Failure(requestId,
                "P4V opened, but its saved workspace could not be selected safely.");
        }

        return Success(requestId, result);
    }

    private static (int ProcessId, string MainWindowTitle)[] GetP4vProcessWindows()
    {
        var windows = new List<(int ProcessId, string MainWindowTitle)>();
        foreach (var process in Process.GetProcessesByName("p4v"))
        {
            using (process)
            {
                try
                {
                    windows.Add((process.Id, process.MainWindowTitle));
                }
                catch (InvalidOperationException)
                {
                    // P4V may close while dashboard launch is resolving an existing window.
                }
                catch (Win32Exception)
                {
                    // An exiting P4V process may no longer expose its window title.
                }
            }
        }

        return windows.ToArray();
    }

    private sealed class OperationOutputProgressAdapter : IProgress<ProcessOutputUpdate>
    {
        private readonly string _operationId;
        private readonly IProgress<LauncherOperationOutputEvent> _output;

        public OperationOutputProgressAdapter(
            string operationId,
            IProgress<LauncherOperationOutputEvent> output)
        {
            _operationId = operationId;
            _output = output;
        }

        public void Report(ProcessOutputUpdate update)
        {
            var stream = update.Stream switch
            {
                ProcessOutputStream.StandardOutput => "standardOutput",
                ProcessOutputStream.StandardError => "standardError",
                null => null,
                _ => throw new ArgumentOutOfRangeException(nameof(update))
            };
            _output.Report(new LauncherOperationOutputEvent(
                LauncherOperationOutputEvent.OutputEventType,
                _operationId,
                stream,
                update.Text,
                update.IsComplete));
        }
    }

    private static bool ContainsPerforceContextToken(string argument) =>
        argument.Contains("{PerforceServer}", StringComparison.Ordinal)
        || argument.Contains("{PerforceUserName}", StringComparison.Ordinal)
        || argument.Contains("{PerforceWorkspace}", StringComparison.Ordinal);

    internal static bool IsSafePerforceLaunchValue(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && string.Equals(value, value.Trim(), StringComparison.Ordinal)
        && value.Length <= 512
        && !value.Any(static character => char.IsControl(character) || char.IsWhiteSpace(character));

    private LauncherResponse RequestWorkspaceSetupWindow(LauncherRequest request, string requestId)
    {
        if (request.ActionId is not null
            || request.HasSettingsProperty
            || request.Settings is not null
            || request.PerforceServer is not null
            || request.PerforceUserName is not null
            || request.PerforceWorkspace is not null)
        {
            return Failure(requestId, "A workspace setup window request accepts only projectId.");
        }

        var project = ResolveTeaBoxProject(request.ProjectId, requestId, out var errorResponse);
        if (project is null)
            return errorResponse!;
        var streamProjectError = RejectStreamWorkspaceSetup(project, requestId);
        return streamProjectError
            ?? Success(requestId, new WorkspaceSetupWindowPayload(project.Id, ShowWorkspaceSetupWindow: true));
    }

    private LauncherResponse LoadPerforceConnections(LauncherRequest request, string requestId)
    {
        if (request.ActionId is not null || request.HasSettingsProperty || request.Settings is not null)
            return Failure(requestId, "A workspace connection request accepts only projectId.");

        var project = ResolveTeaBoxProject(request.ProjectId, requestId, out var errorResponse);
        if (project is null)
            return errorResponse!;

        try
        {
            var settings = _teaBoxSettingsStore.Load(project);
            var hasConnectionConflict = HasFieldConflict(settings.PerforceServer)
                || HasFieldConflict(settings.PerforceUserName);
            var defaultServer = hasConnectionConflict
                ? null
                : settings.PerforceServer.Value ?? project.PerforceServer;
            var defaultUserName = hasConnectionConflict
                ? null
                : settings.PerforceUserName.Value ?? project.PerforceUserName;
            var defaultWorkspace = hasConnectionConflict
                || HasFieldConflict(settings.PerforceWorkspace)
                || string.IsNullOrWhiteSpace(defaultUserName)
                    ? null
                    : settings.PerforceWorkspace.Value;

            return Success(requestId, new PerforceConnectionsPayload(
                _teaBoxSettingsStore.ListPerforceConnections(),
                project.Name,
                defaultServer,
                defaultUserName,
                defaultWorkspace,
                hasConnectionConflict,
                project.PerforceWorkspaceRoot,
                project.PerforceView,
                settings.PasswordState));
        }
        catch (Exception)
        {
            return Failure(requestId, "Saved Perforce connection choices could not be loaded.");
        }
    }

    private static bool HasFieldConflict(TeaBoxFieldValue value) =>
        value.BranchValue is not null
        && value.ProjectOptionsValue is not null
        && !string.Equals(value.BranchValue, value.ProjectOptionsValue, StringComparison.Ordinal);

    private LauncherResponse SelectPerforceConnection(LauncherRequest request, string requestId)
    {
        if (request.ActionId is not null
            || request.HasSettingsProperty
            || request.Settings is not null
            || request.PerforceWorkspace is not null
            || string.IsNullOrWhiteSpace(request.PerforceServer)
            || string.IsNullOrWhiteSpace(request.PerforceUserName))
        {
            return Failure(requestId, "A connection selection requires projectId, perforceServer, and perforceUserName.");
        }

        var project = ResolveTeaBoxProject(request.ProjectId, requestId, out var errorResponse);
        if (project is null)
            return errorResponse!;
        var streamProjectError = RejectStreamWorkspaceSetup(project, requestId);
        if (streamProjectError is not null)
            return streamProjectError;
        if (!IsSafePerforceLaunchValue(request.PerforceServer)
            || !IsSafePerforceLaunchValue(request.PerforceUserName))
        {
            return Failure(requestId, "The selected Perforce connection is invalid.");
        }

        try
        {
            var connection = _teaBoxSettingsStore.ListPerforceConnections().FirstOrDefault(candidate =>
                string.Equals(candidate.Server, request.PerforceServer, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.UserName, request.PerforceUserName, StringComparison.Ordinal));
            if (connection is null)
                return Failure(requestId, "Select a saved TeaBox Perforce connection first.");

            _selectedPerforceConnections[project.Id] = connection;
            return Success(requestId, new PerforceConnectionSelectionPayload(true));
        }
        catch (Exception)
        {
            return Failure(requestId, "Saved Perforce connection choices could not be loaded.");
        }
    }

    private async Task<LauncherResponse> ListPerforceWorkspacesAsync(
        LauncherRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (request.ActionId is not null
            || request.HasSettingsProperty
            || request.Settings is not null
            || request.PerforceWorkspace is not null
            || string.IsNullOrWhiteSpace(request.PerforceServer)
            || string.IsNullOrWhiteSpace(request.PerforceUserName))
        {
            return Failure(requestId, "A workspace list request requires projectId, perforceServer, and perforceUserName.");
        }

        var project = ResolveTeaBoxProject(request.ProjectId, requestId, out var errorResponse);
        if (project is null)
            return errorResponse!;
        var streamProjectError = RejectStreamWorkspaceSetup(project, requestId);
        if (streamProjectError is not null)
            return streamProjectError;
        if (_perforceWorkspaceCatalog is null)
            return Failure(requestId, "Perforce workspace discovery is unavailable.");

        try
        {
            if (!IsWorkspaceConnectionAllowed(request))
                return Failure(requestId, "Connect with the selected Perforce server and user before continuing.");

            var workspaces = await _perforceWorkspaceCatalog.ListWorkspacesAsync(
                request.PerforceServer!,
                request.PerforceUserName!,
                cancellationToken).ConfigureAwait(false);
            return Success(requestId, new PerforceWorkspaceListPayload(workspaces));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Failure(requestId, "Perforce workspaces could not be loaded. Log in to the selected connection, then return to Setup to retry.");
        }
    }

    private async Task<LauncherResponse> ReadPerforceWorkspaceAsync(
        LauncherRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (request.ActionId is not null
            || request.HasSettingsProperty
            || request.Settings is not null
            || string.IsNullOrWhiteSpace(request.PerforceServer)
            || string.IsNullOrWhiteSpace(request.PerforceUserName)
            || string.IsNullOrWhiteSpace(request.PerforceWorkspace))
        {
            return Failure(requestId, "A workspace spec request requires projectId and a selected Perforce connection/workspace.");
        }

        var project = ResolveTeaBoxProject(request.ProjectId, requestId, out var errorResponse);
        if (project is null)
            return errorResponse!;
        var streamProjectError = RejectStreamWorkspaceSetup(project, requestId);
        if (streamProjectError is not null)
            return streamProjectError;
        if (_perforceWorkspaceCatalog is null)
            return Failure(requestId, "Perforce workspace discovery is unavailable.");

        try
        {
            if (!IsWorkspaceConnectionAllowed(request))
                return Failure(requestId, "Connect with the selected Perforce server and user before continuing.");

            var workspace = await _perforceWorkspaceCatalog.ReadWorkspaceAsync(
                request.PerforceServer!,
                request.PerforceUserName!,
                request.PerforceWorkspace!,
                cancellationToken).ConfigureAwait(false);
            return Success(requestId, workspace);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Failure(requestId, "The selected Perforce workspace spec could not be read.");
        }
    }

    private static LauncherResponse? RejectStreamWorkspaceSetup(ProjectConfig project, string requestId) =>
        project.PerforceStream is null
            ? null
            : Failure(requestId, "This project uses a Perforce stream. Use its existing stream workspace settings flow.");

    private static byte[] CreatePasswordFingerprint(string password) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(password));

    private static bool PasswordMatchesFingerprint(string password, byte[] fingerprint)
    {
        var candidate = CreatePasswordFingerprint(password);
        try
        {
            return CryptographicOperations.FixedTimeEquals(candidate, fingerprint);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(candidate);
        }
    }

    private bool IsSavedPerforceConnection(string server, string user) =>
        _teaBoxSettingsStore.ListPerforceConnections().Any(connection =>
            string.Equals(connection.Server, server, StringComparison.OrdinalIgnoreCase)
            && string.Equals(connection.UserName, user, StringComparison.Ordinal));

    private bool IsWorkspaceConnectionAllowed(LauncherRequest request) =>
        !string.IsNullOrWhiteSpace(request.NativeWorkspaceSetupSessionId)
        && _workspaceSetupSessions.TryGetValue(request.NativeWorkspaceSetupSessionId, out var session)
        && string.Equals(session.ProjectId, request.ProjectId, StringComparison.OrdinalIgnoreCase)
        && session.Connection is { } connection
        && string.Equals(connection.Server, request.PerforceServer, StringComparison.OrdinalIgnoreCase)
        && string.Equals(connection.UserName, request.PerforceUserName, StringComparison.Ordinal);

    internal async Task<LauncherResponse> CreatePerforceWorkspaceFromSetupAsync(
        LauncherRequest request,
        string sessionId,
        string? createPassword = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestId = request.RequestId ?? string.Empty;
        if (request.Type != "teabox-workspace-create"
            || string.IsNullOrWhiteSpace(sessionId)
            || !string.Equals(request.NativeWorkspaceSetupSessionId, sessionId, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(request.ProjectId)
            || request.ActionId is not null
            || request.HasSettingsProperty
            || request.Settings is not null
            || request.PerforceWorkspace is not null
            || !PerforceWorkspaceDefaults.IsValidWorkspaceName(request.PerforceWorkspaceNameSuggestion)
            || !IsSafePerforceLaunchValue(request.PerforceServer)
            || !IsSafePerforceLaunchValue(request.PerforceUserName))
        {
            return Failure(requestId, "The native workspace create request is invalid.");
        }

        if (!_workspaceSetupSessions.TryGetValue(sessionId, out var session)
            || !string.Equals(session.ProjectId, request.ProjectId, StringComparison.OrdinalIgnoreCase))
        {
            return Failure(requestId, "This Workspace Setup session is no longer active.");
        }

        var project = Configuration.Projects.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, request.ProjectId, StringComparison.OrdinalIgnoreCase));
        if (project?.TeaBox is null || project.PerforceStream is not null)
            return Failure(requestId, "This project cannot create a classic Perforce workspace.");
        if (_perforceWorkspaceProvisioner is null || _launcherRoot is null || _testMode)
            return Failure(requestId, "Automatic Perforce workspace creation is unavailable.");
        if (string.IsNullOrWhiteSpace(project.PerforceView))
            return Failure(requestId, "Configure PerforceView in the project JSON before creating a workspace.");

        try
        {
            var settings = _teaBoxSettingsStore.Load(project);
            if (HasFieldConflict(settings.PerforceServer) || HasFieldConflict(settings.PerforceUserName)
                || settings.PasswordState is TeaBoxPasswordState.Conflict or TeaBoxPasswordState.Unreadable)
            {
                return Failure(requestId, "Resolve Perforce connection or password conflicts in Project settings before creating a workspace.");
            }

            var savedConnections = _teaBoxSettingsStore.ListPerforceConnections();
            if (savedConnections.Count > 0)
            {
                if (!_selectedPerforceConnections.TryGetValue(project.Id, out var selectedProfile)
                    || !savedConnections.Any(connection =>
                        string.Equals(connection.Server, selectedProfile.Server, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(connection.UserName, selectedProfile.UserName, StringComparison.Ordinal))
                    || !string.Equals(selectedProfile.Server, request.PerforceServer, StringComparison.OrdinalIgnoreCase))
                {
                    return Failure(requestId, "Select a saved Perforce connection before creating a workspace.");
                }

            }

            if (!IsWorkspaceConnectionAllowed(request))
                return Failure(requestId, "Connect with the selected Perforce server and user before creating a workspace.");

            if (createPassword is not null
                && session.AuthenticatedPasswordFingerprint is { Length: > 0 }
                && !PasswordMatchesFingerprint(createPassword, session.AuthenticatedPasswordFingerprint))
            {
                return Failure(requestId, "The Perforce password changed after Connect. Connect again before creating a workspace.");
            }

            var password = createPassword ?? string.Empty;
            if (string.IsNullOrWhiteSpace(password)
                && session.AuthenticatedPasswordFingerprint is { Length: > 0 } authenticatedPasswordFingerprint)
            {
                try
                {
                    var savedCredentials = _teaBoxSettingsStore.LoadPerforceConnectionCredentials(project);
                    if (string.Equals(savedCredentials.PerforceServer, request.PerforceServer, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(savedCredentials.PerforceUserName, request.PerforceUserName, StringComparison.Ordinal)
                        && PasswordMatchesFingerprint(savedCredentials.Password, authenticatedPasswordFingerprint))
                    {
                        password = savedCredentials.Password;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // A current CLI ticket may still authorize this native create request.
                }
            }

            var workspaceName = request.PerforceWorkspaceNameSuggestion!;
            var workspaceRoot = request.PerforceWorkspaceRootOverride
                ?? PerforceWorkspaceDefaults.ResolveSuggestedWorkspaceRoot(
                    project.PerforceWorkspaceRoot,
                    workspaceName);
            var credentials = new TeaBoxPerforceCredentials(
                request.PerforceServer!,
                request.PerforceUserName!,
                workspaceName,
                password,
                workspaceRoot)
            {
                WorkspaceRootWasOverridden = request.PerforceWorkspaceRootOverride is not null
            };

            await _requestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _perforceLoginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                PerforceWorkspaceProvisionResult result;
                try
                {
                    result = await _perforceWorkspaceProvisioner.CreateWorkspaceOnlyAsync(
                        project,
                        credentials,
                        _launcherRoot,
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _perforceLoginLock.Release();
                }

                if (!result.Succeeded)
                    return Failure(requestId, result.StatusMessage);

                return Success(requestId, new
                {
                    workspaceName = result.WorkspaceName ?? workspaceName,
                    workspaceRoot = result.WorkspaceRoot ?? workspaceRoot,
                    created = result.Status == PerforceWorkspaceProvisionStatus.Created,
                    statusMessage = result.StatusMessage
                });
            }
            finally
            {
                _requestLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Failure(requestId, "The Perforce workspace could not be created safely.");
        }
    }

    internal async Task<LauncherResponse> OpenFirstUsePerforceWorkspaceAsync(
        LauncherRequest request,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestId = request.RequestId ?? string.Empty;
        if (request.Type != "teabox-workspace-open"
            || string.IsNullOrWhiteSpace(sessionId)
            || !string.Equals(request.NativeWorkspaceSetupSessionId, sessionId, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(request.ProjectId)
            || request.PerforceWorkspace is not null
            || !PerforceWorkspaceDefaults.IsValidWorkspaceName(request.PerforceWorkspaceNameSuggestion)
            || !IsSafePerforceLaunchValue(request.PerforceServer)
            || !IsSafePerforceLaunchValue(request.PerforceUserName))
        {
            return Failure(requestId, "The first-use P4V create request is invalid.");
        }

        if (!_workspaceSetupSessions.TryGetValue(sessionId, out var session)
            || !string.Equals(session.ProjectId, request.ProjectId, StringComparison.OrdinalIgnoreCase))
        {
            return Failure(requestId, "This Workspace Setup session is no longer active.");
        }

        var project = Configuration.Projects.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, request.ProjectId, StringComparison.OrdinalIgnoreCase));
        if (project?.TeaBox is null || project.PerforceStream is not null)
            return Failure(requestId, "This project cannot use classic Perforce workspace setup.");

        try
        {
            var savedConnections = _teaBoxSettingsStore.ListPerforceConnections();
            var settings = _teaBoxSettingsStore.Load(project);
            if (HasFieldConflict(settings.PerforceServer) || HasFieldConflict(settings.PerforceUserName)
                || settings.PasswordState is TeaBoxPasswordState.Conflict or TeaBoxPasswordState.Unreadable)
            {
                return Failure(requestId, "Resolve Perforce connection or password conflicts in Project settings before creating a workspace.");
            }

            if (savedConnections.Count > 0
                && (!_selectedPerforceConnections.TryGetValue(project.Id, out var selectedProfile)
                    || !savedConnections.Any(connection =>
                        string.Equals(connection.Server, selectedProfile.Server, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(connection.UserName, selectedProfile.UserName, StringComparison.Ordinal))
                    || !string.Equals(selectedProfile.Server, request.PerforceServer, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(selectedProfile.UserName, request.PerforceUserName, StringComparison.Ordinal)))
            {
                return Failure(requestId, "Select a saved Perforce connection and use its server with a session-only username override before creating this workspace.");
            }
        }
        catch (Exception)
        {
            return Failure(requestId, "Project Perforce settings could not be loaded.");
        }

        if (!IsWorkspaceConnectionAllowed(request))
        {
            return Failure(requestId, "Connect with the selected Perforce server and user before opening the P4V workspace form.");
        }

        await _requestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await OpenPerforceWorkspaceAsync(
                request,
                requestId,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _requestLock.Release();
        }
    }

    internal async Task<LauncherResponse> ImportFirstUsePerforceWorkspaceAsync(
        LauncherRequest request,
        string sessionId,
        string? firstUsePassword,
        CancellationToken cancellationToken = default,
        IProgress<PerforceWorkspaceProvisionPhase>? workspaceProgress = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Type != "teabox-workspace-import"
            || string.IsNullOrWhiteSpace(sessionId)
            || !string.Equals(request.NativeWorkspaceSetupSessionId, sessionId, StringComparison.Ordinal))
        {
            return Failure(request.RequestId ?? string.Empty, "The first-use workspace import request is invalid.");
        }

        if (!_workspaceSetupSessions.TryGetValue(sessionId, out var session)
            || !string.Equals(session.ProjectId, request.ProjectId, StringComparison.OrdinalIgnoreCase))
        {
            return Failure(request.RequestId ?? string.Empty, "This Workspace Setup session is no longer active.");
        }

        if (session.Connection is not { } connection
            || session.AuthenticatedPasswordFingerprint is not { Length: > 0 }
            || !string.Equals(connection.Server, request.PerforceServer, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(connection.UserName, request.PerforceUserName, StringComparison.Ordinal))
        {
            return Failure(request.RequestId ?? string.Empty, "Connect with a Perforce password for the selected server and user before importing.");
        }

        if (firstUsePassword is not null
            && !PasswordMatchesFingerprint(firstUsePassword, session.AuthenticatedPasswordFingerprint))
        {
            return Failure(request.RequestId ?? string.Empty, "The Perforce password changed after Connect. Connect again before importing.");
        }

        await _requestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ImportPerforceWorkspaceAsync(
                request,
                request.RequestId ?? string.Empty,
                cancellationToken,
                firstUsePassword,
                workspaceProgress).ConfigureAwait(false);
        }
        finally
        {
            _requestLock.Release();
        }
    }

    private async Task<LauncherResponse> ImportPerforceWorkspaceAsync(
        LauncherRequest request,
        string requestId,
        CancellationToken cancellationToken,
        string? firstUsePassword = null,
        IProgress<PerforceWorkspaceProvisionPhase>? workspaceProgress = null)
    {
        if (request.ActionId is not null
            || request.HasSettingsProperty
            || request.Settings is not null
            || string.IsNullOrWhiteSpace(request.PerforceServer)
            || string.IsNullOrWhiteSpace(request.PerforceUserName)
            || string.IsNullOrWhiteSpace(request.PerforceWorkspace))
        {
            return Failure(requestId, "A workspace import requires a selected Perforce connection and workspace.");
        }

        var project = ResolveTeaBoxProject(request.ProjectId, requestId, out var errorResponse);
        if (project is null)
            return errorResponse!;
        var streamProjectError = RejectStreamWorkspaceSetup(project, requestId);
        if (streamProjectError is not null)
            return streamProjectError;
        if (_perforceWorkspaceCatalog is null || _perforceWorkspaceProvisioner is null || _launcherRoot is null)
            return Failure(requestId, "Perforce workspace setup is unavailable.");

        try
        {
            if (!IsWorkspaceConnectionAllowed(request))
                return Failure(requestId, "Connect with the selected Perforce server and user before continuing.");

            var workspaceSpec = await _perforceWorkspaceCatalog.ReadWorkspaceAsync(
                request.PerforceServer!,
                request.PerforceUserName!,
                request.PerforceWorkspace!,
                cancellationToken).ConfigureAwait(false);
            if (!PerforceWorkspaceProvisioner.TryValidateWorkspaceRoot(
                    workspaceSpec.Root,
                    _launcherRoot,
                    out var workspaceRoot,
                    out var rootError))
            {
                return Failure(requestId, rootError);
            }

            workspaceSpec = workspaceSpec with { Root = workspaceRoot };
            var importedSettings = _teaBoxSettingsStore.ImportPerforceWorkspace(
                project,
                request.PerforceServer!,
                request.PerforceUserName!,
                workspaceSpec,
                firstUsePassword);

            if (_testMode)
            {
                return Success(requestId, new WorkspaceImportPayload(
                    importedSettings,
                    WorkspaceProvisioningRequired: true,
                    WorkspaceProvisioned: false,
                    StatusMessage: "Settings were imported. Workspace provisioning is disabled in test mode."));
            }

            await _perforceLoginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var recordResult = await _perforceWorkspaceProvisioner.RecordImportedWorkspaceAsync(
                    project,
                    request.PerforceServer!,
                    request.PerforceUserName!,
                    workspaceSpec.Client,
                    workspaceRoot,
                    workspaceSpec.View,
                    _launcherRoot,
                    cancellationToken).ConfigureAwait(false);
                if (!recordResult.Succeeded)
                {
                    return Success(requestId, new WorkspaceImportPayload(
                        importedSettings,
                        WorkspaceProvisioningRequired: true,
                        WorkspaceProvisioned: false,
                        StatusMessage: recordResult.StatusMessage));
                }

                TeaBoxPerforceCredentials credentials;
                try
                {
                    credentials = _teaBoxSettingsStore.LoadPerforceCredentials(project);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    return Success(requestId, new WorkspaceImportPayload(
                        importedSettings,
                        WorkspaceProvisioningRequired: true,
                        WorkspaceProvisioned: false,
                        StatusMessage: "Settings were imported. Save a protected TeaBox password before the initial sync."));
                }

                var provisionResult = await _perforceWorkspaceProvisioner.EnsureImportedWorkspaceAsync(
                    project,
                    credentials,
                    _launcherRoot,
                    workspaceSpec.View,
                    cancellationToken,
                    workspaceProgress).ConfigureAwait(false);
                return Success(requestId, new WorkspaceImportPayload(
                    importedSettings,
                    WorkspaceProvisioningRequired: true,
                    WorkspaceProvisioned: provisionResult.Succeeded,
                    StatusMessage: provisionResult.StatusMessage));
            }
            finally
            {
                _perforceLoginLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Failure(requestId, "The Perforce workspace could not be imported.");
        }
    }

    private async Task<LauncherResponse> OpenPerforceWorkspaceAsync(
        LauncherRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (request.ActionId is not null || request.HasSettingsProperty || request.Settings is not null
            || string.IsNullOrWhiteSpace(request.PerforceServer)
            || string.IsNullOrWhiteSpace(request.PerforceUserName))
        {
            return Failure(requestId, "Opening P4V requires a selected Perforce connection.");
        }

        if (request.PerforceWorkspace is not null && request.PerforceWorkspaceNameSuggestion is not null)
            return Failure(requestId, "A workspace name suggestion is valid only when creating a P4V client.");

        var project = ResolveTeaBoxProject(request.ProjectId, requestId, out var errorResponse);
        if (project is null)
            return errorResponse!;
        var streamProjectError = RejectStreamWorkspaceSetup(project, requestId);
        if (streamProjectError is not null)
            return streamProjectError;

        if (!IsWorkspaceConnectionAllowed(request))
            return Failure(requestId, "Connect with the selected Perforce server and user before continuing.");

        LaunchPlan plan;
        try
        {
            plan = ResolveConfiguredPerforcePlan(project);
        }
        catch (InvalidDataException exception)
        {
            return Failure(requestId, exception.Message);
        }
        catch (Exception)
        {
            return Failure(requestId, "The configured P4V action or working directory is invalid.");
        }

        string? workspace = null;
        if (request.PerforceWorkspace is not null)
        {
            if (string.IsNullOrWhiteSpace(request.PerforceWorkspace) || _perforceWorkspaceCatalog is null)
                return Failure(requestId, "The selected Perforce workspace is invalid.");

            try
            {
                var selectedSpec = await _perforceWorkspaceCatalog.ReadWorkspaceAsync(
                    request.PerforceServer!,
                    request.PerforceUserName!,
                    request.PerforceWorkspace,
                    cancellationToken).ConfigureAwait(false);
                workspace = selectedSpec.Client;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return Failure(requestId, "The selected Perforce workspace spec could not be read. Refresh the list and try again.");
            }
        }

        IReadOnlyList<string> arguments;
        try
        {
            arguments = BuildPerforceLaunchArguments(
                plan.Arguments,
                request.PerforceServer!,
                request.PerforceUserName!,
                workspace);
        }
        catch (InvalidDataException exception)
        {
            return Failure(requestId, exception.Message);
        }

        plan = plan with { Arguments = arguments };
        LaunchResult result;
        try
        {
            result = await _processLauncher
                .LaunchAsync(plan, _testMode, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Win32Exception exception)
        {
            return Failure(requestId, DescribeP4vStartFailure(exception));
        }
        catch (LauncherException)
        {
            return Failure(requestId, "P4V did not start. Check the configured executable and working directory.");
        }
        catch (Exception)
        {
            return Failure(requestId, "P4V could not be started. Check the configured executable and working directory.");
        }

        if (_testMode)
            return Success(requestId, result);

        if (result.ProcessId is not int processId || _p4vWorkspaceFormAutomation is null)
        {
            return Failure(requestId,
                "P4V started, but its workspace form automation is unavailable. Use the Connection menu in P4V.");
        }

        var formRequest = workspace is null
            ? CreateP4vWorkspaceFormRequest(
                project,
                request.PerforceServer!,
                request.PerforceUserName!,
                request.PerforceWorkspaceNameSuggestion,
                processId)
            : new P4vWorkspaceFormRequest(
                processId,
                request.PerforceServer!,
                request.PerforceUserName!,
                P4vWorkspaceFormAction.Edit,
                workspace,
                null);
        try
        {
            await _p4vWorkspaceFormAutomation
                .OpenWorkspaceFormAsync(formRequest, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (P4vWorkspaceFormAutomationException exception)
        {
            return Failure(requestId, exception.Message);
        }
        catch (Exception)
        {
            return Failure(requestId,
                "P4V opened, but its workspace form could not be opened automatically. No client spec was changed.");
        }

        return Success(requestId, result);
    }

    private static string DescribeP4vStartFailure(Win32Exception exception) =>
        exception.NativeErrorCode switch
        {
            2 or 3 => "P4V executable or working directory was not found.",
            5 => "Windows denied access to start P4V.",
            _ => $"Windows could not start P4V (error {exception.NativeErrorCode})."
        };

    private static P4vWorkspaceFormRequest CreateP4vWorkspaceFormRequest(
        ProjectConfig project,
        string server,
        string userName,
        string? suggestedWorkspaceName,
        int processId)
    {
        var workspaceName = suggestedWorkspaceName
            ?? PerforceWorkspaceDefaults.CreateSuggestedWorkspaceNameForProjectUser(
                Environment.UserName,
                project.Name);
        if (!PerforceWorkspaceDefaults.IsValidWorkspaceName(workspaceName))
            throw new InvalidDataException("The suggested Perforce workspace name is invalid.");

        var workspaceRoot = PerforceWorkspaceDefaults.ResolveSuggestedWorkspaceRoot(
            project.PerforceWorkspaceRoot,
            workspaceName);
        return new P4vWorkspaceFormRequest(
            processId,
            server,
            userName,
            P4vWorkspaceFormAction.Create,
            workspaceName,
            workspaceRoot);
    }

    private LaunchPlan ResolveConfiguredPerforcePlan(ProjectConfig project)
    {
        var button = project.Buttons.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, "open-perforce", StringComparison.Ordinal));
        if (button is null || string.IsNullOrWhiteSpace(button.Executable))
            throw new InvalidDataException("The project has no configured Open P4V action.");

        var configDirectory = Path.GetFullPath(project.ConfigDirectory
            ?? throw new InvalidDataException("The project configuration directory is unavailable."));
        var projectRoot = project.Root ?? configDirectory;
        var executableValue = ExpandProjectActionTokens(button.Executable, projectRoot, configDirectory);
        var executable = Path.GetFullPath(Path.IsPathRooted(executableValue)
            ? executableValue
            : Path.Combine(configDirectory, executableValue));
        var workingDirectoryValue = string.IsNullOrWhiteSpace(button.WorkingDirectory)
            ? configDirectory
            : ExpandProjectActionTokens(button.WorkingDirectory, projectRoot, configDirectory);
        var workingDirectory = Path.GetFullPath(Path.IsPathRooted(workingDirectoryValue)
            ? workingDirectoryValue
            : Path.Combine(configDirectory, workingDirectoryValue));
        if (!_testMode
            && _perforceToolLocator.ResolveP4vExecutable(executable) is { } resolvedP4v
            && !string.Equals(executable, resolvedP4v, StringComparison.OrdinalIgnoreCase))
        {
            executable = resolvedP4v;
            workingDirectory = Path.GetDirectoryName(resolvedP4v) ?? workingDirectory;
        }

        return new LaunchPlan(
            project.Id,
            project.Name,
            "button:open-perforce",
            button.Label,
            "Application",
            executable,
            Array.AsReadOnly(button.Arguments.ToArray()),
            workingDirectory);
    }

    private static string ExpandProjectActionTokens(string value, string projectRoot, string configDirectory) =>
        value
            .Replace("{ProjectRoot}", projectRoot, StringComparison.Ordinal)
            .Replace("{ProjectConfigDirectory}", configDirectory, StringComparison.Ordinal);

    private static IReadOnlyList<string> BuildPerforceLaunchArguments(
        IReadOnlyList<string> configuredArguments,
        string server,
        string user,
        string? workspace)
    {
        if (!IsSafePerforceLaunchValue(server)
            || !IsSafePerforceLaunchValue(user)
            || (workspace is not null && !IsSafePerforceLaunchValue(workspace)))
        {
            throw new InvalidDataException("The selected Perforce connection is invalid.");
        }

        if (configuredArguments.Count == 0)
        {
            return Array.AsReadOnly(workspace is null
                ? new[] { "-p", server, "-u", user }
                : new[] { "-p", server, "-u", user, "-c", workspace });
        }

        var hasServerToken = configuredArguments.Any(argument =>
            argument.Contains("{PerforceServer}", StringComparison.Ordinal));
        var hasUserToken = configuredArguments.Any(argument =>
            argument.Contains("{PerforceUserName}", StringComparison.Ordinal));
        if (!hasServerToken || !hasUserToken)
            throw new InvalidDataException("The Open P4V action is missing its connection context arguments.");

        var arguments = new List<string>(configuredArguments.Count);
        for (var index = 0; index < configuredArguments.Count; index++)
        {
            if (configuredArguments[index] == "-c"
                && index + 1 < configuredArguments.Count
                && configuredArguments[index + 1] == "{PerforceWorkspace}")
            {
                index++;
                if (workspace is not null)
                {
                    arguments.Add("-c");
                    arguments.Add(workspace);
                }

                continue;
            }

            var argument = configuredArguments[index]
                .Replace("{PerforceServer}", server, StringComparison.Ordinal)
                .Replace("{PerforceUserName}", user, StringComparison.Ordinal);
            if (argument.Contains("{PerforceWorkspace}", StringComparison.Ordinal))
                throw new InvalidDataException("The Open P4V workspace argument is invalid.");

            arguments.Add(argument);
        }

        if (workspace is not null && !arguments.Contains("-c"))
        {
            arguments.Add("-c");
            arguments.Add(workspace);
        }

        return Array.AsReadOnly(arguments.ToArray());
    }

    private async Task<LauncherResponse> LoadTeaBoxSettingsAsync(
        LauncherRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (request.HasSettingsProperty || request.Settings is not null)
        {
            return Failure(requestId, "A TeaBox settings load request must not include settings.");
        }

        var project = ResolveTeaBoxProject(request.ProjectId, requestId, out var errorResponse);
        if (project is null)
            return errorResponse!;

        try
        {
            var snapshot = _teaBoxSettingsStore.Load(project);
            string? savedView = null;
            var server = snapshot.PerforceServer.Value;
            var user = snapshot.PerforceUserName.Value;
            var workspace = snapshot.PerforceWorkspace.Value;
            if (project.PerforceStream is null
                && _perforceWorkspaceProvisioner is not null
                && !string.IsNullOrWhiteSpace(server)
                && !string.IsNullOrWhiteSpace(user)
                && !string.IsNullOrWhiteSpace(workspace))
            {
                try
                {
                    savedView = await _perforceWorkspaceProvisioner.LoadSavedViewAsync(
                        project.Id,
                        server,
                        user,
                        workspace,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // The configured project View remains a safe first-use fallback.
                }
            }

            return Success(requestId, snapshot with
            {
                PerforceView = string.IsNullOrWhiteSpace(savedView) ? snapshot.PerforceView : savedView
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Failure(requestId, "TeaBox settings could not be loaded.");
        }
    }

    private async Task<LauncherResponse> SaveTeaBoxSettingsAsync(
        LauncherRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (!TryCreateSettingsSaveRequest(request.Settings, out var saveRequest))
        {
            return Failure(requestId, "The TeaBox settings save request is malformed.");
        }

        var project = ResolveTeaBoxProject(request.ProjectId, requestId, out var errorResponse);
        if (project is null)
            return errorResponse!;

        TeaBoxProjectSettingsSnapshot currentSnapshot;
        try
        {
            currentSnapshot = _teaBoxSettingsStore.Load(project);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Failure(requestId, "TeaBox settings could not be loaded for saving.");
        }

        if (!HasValidConflictResolutions(currentSnapshot, saveRequest!))
        {
            return Failure(requestId, "Resolve every conflicting TeaBox setting before saving.");
        }

        var workspaceView = saveRequest!.WorkspaceView ?? project.PerforceView ?? string.Empty;
        if (project.PerforceStream is null
            && project.PerforceView is not null
            && string.IsNullOrWhiteSpace(workspaceView))
        {
            return Failure(requestId, "Enter a Perforce client View before saving workspace settings.");
        }

        if (workspaceView.Length > 32 * 1024)
        {
            return Failure(requestId, "The Perforce client View exceeds its size limit.");
        }

        saveRequest = saveRequest with { WorkspaceView = workspaceView };

        TeaBoxProjectSettingsSnapshot savedSettings;
        try
        {
            savedSettings = _teaBoxSettingsStore.Save(project, saveRequest!);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Failure(requestId, "TeaBox settings could not be saved.");
        }

        var workspaceProvisioningRequired = project.PerforceStream is not null
            || !string.IsNullOrWhiteSpace(saveRequest.WorkspaceView);
        if (!workspaceProvisioningRequired || _testMode)
        {
            return Success(requestId, savedSettings);
        }

        if (_perforceWorkspaceProvisioner is null || _launcherRoot is null)
        {
            return Success(requestId, new TeaBoxSettingsSaveResult(
                savedSettings,
                WorkspaceProvisioningRequired: true,
                WorkspaceProvisioned: false,
                StatusMessage: "Workspace provisioning is unavailable. Save again to retry."));
        }

        await _perforceLoginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var credentials = _teaBoxSettingsStore.LoadPerforceCredentials(project);
            var provisionResult = await _perforceWorkspaceProvisioner.EnsureWorkspaceAsync(
                project,
                credentials,
                _launcherRoot,
                cancellationToken,
                workspaceView: saveRequest.WorkspaceView).ConfigureAwait(false);
            return Success(requestId, new TeaBoxSettingsSaveResult(
                savedSettings,
                WorkspaceProvisioningRequired: true,
                WorkspaceProvisioned: provisionResult.Succeeded,
                StatusMessage: provisionResult.StatusMessage));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Success(requestId, new TeaBoxSettingsSaveResult(
                savedSettings,
                WorkspaceProvisioningRequired: true,
                WorkspaceProvisioned: false,
                StatusMessage: "Settings were saved, but workspace setup did not complete. Save again to retry."));
        }
        finally
        {
            _perforceLoginLock.Release();
        }
    }

    private ProjectConfig? ResolveTeaBoxProject(
        string? projectId,
        string requestId,
        out LauncherResponse? errorResponse)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            errorResponse = Failure(requestId, "A TeaBox settings request requires projectId.");
            return null;
        }

        var project = Configuration.Projects.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, projectId, StringComparison.OrdinalIgnoreCase));
        if (project is null)
        {
            errorResponse = Failure(requestId, "The requested project is not loaded.");
            return null;
        }

        if (!string.IsNullOrWhiteSpace(project.Error))
        {
            errorResponse = Failure(requestId, "The selected project configuration is invalid.");
            return null;
        }

        if (!CanConfigureTeaBox(project))
        {
            errorResponse = Failure(requestId, "The selected project has no resolved TeaBox executable.");
            return null;
        }

        errorResponse = null;
        return project;
    }

    private static bool TryCreateSettingsSaveRequest(
        TeaBoxSettingsRequest? settings,
        out TeaBoxProjectSettingsSaveRequest? saveRequest)
    {
        saveRequest = null;
        if (settings is null || settings.PerforceServer is null || settings.PerforceUserName is null ||
            settings.PerforceWorkspace is null || settings.WorkspaceRoot is null ||
            settings.ProjectFolderName is null || string.IsNullOrWhiteSpace(settings.EngineFolder) ||
            settings.Resolutions is null || settings.PasswordResolution is not { } passwordResolution ||
            !Enum.IsDefined(passwordResolution) ||
            (passwordResolution == TeaBoxPasswordResolution.Replace
                ? string.IsNullOrWhiteSpace(settings.NewPassword)
                : settings.NewPassword is not null) ||
            settings.Resolutions.Any(resolution =>
                resolution is null || resolution.Field is null || resolution.Source is not { } source ||
                !Enum.IsDefined(source)))
        {
            return false;
        }

        saveRequest = new TeaBoxProjectSettingsSaveRequest(
            settings.PerforceServer,
            settings.PerforceUserName,
            settings.PerforceWorkspace,
            settings.WorkspaceRoot,
            settings.ProjectFolderName,
            settings.EngineFolder,
            settings.Resolutions
                .Select(resolution => new TeaBoxFieldResolution(
                    resolution!.Field!,
                    resolution.Source!.Value))
                .ToArray(),
            passwordResolution,
            settings.NewPassword)
        {
            WorkspaceView = settings.WorkspaceView
        };
        return true;
    }

    private static bool HasValidConflictResolutions(
        TeaBoxProjectSettingsSnapshot snapshot,
        TeaBoxProjectSettingsSaveRequest request)
    {
        var conflicts = new Dictionary<string, (string? Branch, string? ProjectOptions, string RequestValue)>(StringComparer.Ordinal);
        AddConflict(conflicts, "PerforceServer", snapshot.PerforceServer, request.PerforceServer);
        AddConflict(conflicts, "PerforceUserName", snapshot.PerforceUserName, request.PerforceUserName);
        AddConflict(conflicts, "PerforceWorkspace", snapshot.PerforceWorkspace, request.PerforceWorkspace);
        AddConflict(conflicts, "WorkspaceRoot", snapshot.WorkspaceRoot, request.WorkspaceRoot);

        var resolvedFields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resolution in request.Resolutions)
        {
            if (!conflicts.TryGetValue(resolution.Field, out var conflict) ||
                !resolvedFields.Add(resolution.Field))
            {
                return false;
            }

            var selectedValue = resolution.Source switch
            {
                TeaBoxFieldSource.Branch => conflict.Branch,
                TeaBoxFieldSource.ProjectOptions => conflict.ProjectOptions,
                TeaBoxFieldSource.Custom => conflict.RequestValue,
                _ => null
            };
            if (selectedValue is null ||
                !string.Equals(conflict.RequestValue, selectedValue, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return resolvedFields.Count == conflicts.Count;
    }

    private static void AddConflict(
        IDictionary<string, (string? Branch, string? ProjectOptions, string RequestValue)> conflicts,
        string fieldName,
        TeaBoxFieldValue field,
        string requestValue)
    {
        if (field.BranchValue is not null && field.ProjectOptionsValue is not null &&
            !string.Equals(field.BranchValue, field.ProjectOptionsValue, StringComparison.Ordinal))
        {
            conflicts.Add(fieldName, (field.BranchValue, field.ProjectOptionsValue, requestValue));
        }
    }

    private async Task<LauncherResponse> RefreshAsync(
        string requestId,
        CancellationToken cancellationToken)
    {
        var refreshedConfiguration = await _reloadConfiguration(cancellationToken).ConfigureAwait(false);
        if (refreshedConfiguration is null)
        {
            return Failure(requestId, "Configuration reload returned no configuration.");
        }

        Volatile.Write(ref _configuration, refreshedConfiguration);
        return Success(requestId, CreateCatalogPayload(refreshedConfiguration));
    }

    private object CreateCatalogPayload(LauncherConfiguration configuration) =>
        new CatalogPayload(
            configuration.DefaultProjectId,
            configuration.Theme,
            configuration.ThemeColors,
            configuration.Projects.Select(project => CreateProjectPayload(configuration, project)).ToArray());

    private CatalogProjectPayload CreateProjectPayload(LauncherConfiguration configuration, ProjectConfig project)
    {
        if (!string.IsNullOrWhiteSpace(project.Error))
        {
            return new CatalogProjectPayload(
                project.Id,
                project.Name,
                project.Error,
                false,
                null,
                Array.Empty<CatalogActionPayload>());
        }

        try
        {
            var artworkResolver = new ArtworkResolver(configuration);
            var backgroundImageUrl = CreateArtworkUrl(
                artworkResolver.Resolve(project.Id, "background", null),
                project.Id,
                "background",
                null);
            var actions = ActionCatalog.GetActions(project)
                .Select(action => new CatalogActionPayload(
                    action.Id,
                    action.Name,
                    action.ActionType,
                    action.Category,
                    CreateArtworkUrl(
                        artworkResolver.Resolve(project.Id, "action", action.Id),
                        project.Id,
                        "action",
                        action.Id)))
                .ToArray();
            return new CatalogProjectPayload(
                project.Id,
                project.Name,
                null,
                CanConfigureTeaBox(project),
                backgroundImageUrl,
                actions);
        }
        catch (Exception exception)
        {
            return new CatalogProjectPayload(
                project.Id,
                project.Name,
                exception.Message,
                CanConfigureTeaBox(project),
                null,
                Array.Empty<CatalogActionPayload>());
        }
    }

    private static bool CanConfigureTeaBox(ProjectConfig project)
    {
        if (!string.IsNullOrWhiteSpace(project.Error))
            return false;

        var executable = project.TeaBox?.Executable;
        return !string.IsNullOrWhiteSpace(executable)
            && (Path.IsPathFullyQualified(executable)
                || executable.Contains("{WorkspaceRoot}", StringComparison.Ordinal));
    }

    private string? CreateArtworkUrl(
        ArtworkLocation? location,
        string projectId,
        string kind,
        string? actionId)
    {
        if (location?.RemoteUri is { } remoteUri)
        {
            return remoteUri.OriginalString;
        }

        if (string.IsNullOrWhiteSpace(location?.LocalPath))
        {
            return null;
        }

        var query = $"projectId={Uri.EscapeDataString(projectId)}&kind={Uri.EscapeDataString(kind)}";
        if (actionId is not null)
        {
            query += $"&actionId={Uri.EscapeDataString(actionId)}";
        }

        return $"https://{_artworkHostName}/artwork?{query}";
    }

    private static LauncherResponse Success<TPayload>(string requestId, TPayload payload) =>
        new(requestId, true, JsonSerializer.SerializeToElement(payload, PayloadJsonOptions), null);

    private static LauncherResponse Failure(string requestId, string error) =>
        new(requestId, false, null, error);

    private sealed record TeaBoxSettingsSaveResult(
        TeaBoxProjectSettingsSnapshot Settings,
        bool WorkspaceProvisioningRequired,
        bool WorkspaceProvisioned,
        string? StatusMessage);

    private sealed record CatalogPayload(
        string DefaultProjectId,
        string Theme,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ThemeColors,
        IReadOnlyList<CatalogProjectPayload> Projects);

    private sealed record WorkspaceSetupSession(
        string ProjectId,
        TeaBoxPerforceConnectionProfile? Connection,
        byte[]? AuthenticatedPasswordFingerprint = null);

    private sealed record WorkspaceSetupWindowPayload(string ProjectId, bool ShowWorkspaceSetupWindow);

    private sealed record PerforceConnectionsPayload(
        IReadOnlyList<TeaBoxPerforceConnectionProfile> Connections,
        string ProjectName,
        string? DefaultServer,
        string? DefaultUserName,
        string? DefaultWorkspace,
        bool ConnectionConflict,
        string? DefaultWorkspaceRoot,
        string? DefaultView,
        TeaBoxPasswordState PasswordState);

    private sealed record PerforceConnectionSelectionPayload(bool Selected);

    private sealed record LatestSyncedChangePayload(long? ChangeNumber);

    private sealed record PerforceWorkspaceListPayload(
        IReadOnlyList<PerforceWorkspaceEntry> Workspaces);

    private sealed record WorkspaceImportPayload(
        TeaBoxProjectSettingsSnapshot Settings,
        bool WorkspaceProvisioningRequired,
        bool WorkspaceProvisioned,
        string StatusMessage);

    private sealed record CatalogProjectPayload(
        string Id,
        string Name,
        string? Error,
        bool CanConfigureTeaBox,
        string? BackgroundImageUrl,
        IReadOnlyList<CatalogActionPayload> Actions);

    private sealed record CatalogActionPayload(
        string Id,
        string Name,
        string ActionType,
        string Category,
        string? ArtworkUrl);
}
