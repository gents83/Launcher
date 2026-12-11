using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Launcher.App.Settings;
using Launcher.Core.Configuration;

namespace Launcher.App.Perforce;

public enum PerforceWorkspaceProvisionStatus
{
    Existing,
    ExistingAndSynced,
    Created,
    CreatedAndSynced,
    SyncPending,
    Failed
}

public enum PerforceWorkspaceProvisionPhase
{
    InitialSyncStarted
}

public sealed record PerforceWorkspaceProvisionResult(
    PerforceWorkspaceProvisionStatus Status,
    string StatusMessage,
    string? WorkspaceName = null,
    string? WorkspaceRoot = null)
{
    public bool Succeeded => Status is PerforceWorkspaceProvisionStatus.Existing
        or PerforceWorkspaceProvisionStatus.ExistingAndSynced
        or PerforceWorkspaceProvisionStatus.Created
        or PerforceWorkspaceProvisionStatus.CreatedAndSynced;
}

public interface IPerforceWorkspaceProvisioner
{
    Task<PerforceWorkspaceProvisionResult> EnsureWorkspaceAsync(
        ProjectConfig project,
        TeaBoxPerforceCredentials credentials,
        string launcherRoot,
        CancellationToken cancellationToken = default);

    Task<PerforceWorkspaceProvisionResult> CreateWorkspaceOnlyAsync(
        ProjectConfig project,
        TeaBoxPerforceCredentials credentials,
        string launcherRoot,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new PerforceWorkspaceProvisionResult(
            PerforceWorkspaceProvisionStatus.Failed,
            "Automatic Perforce workspace creation is unavailable."));

    Task<PerforceWorkspaceProvisionResult> EnsureWorkspaceAsync(
        ProjectConfig project,
        TeaBoxPerforceCredentials credentials,
        string launcherRoot,
        CancellationToken cancellationToken,
        string? workspaceView) =>
        EnsureWorkspaceAsync(project, credentials, launcherRoot, cancellationToken);

    Task<PerforceWorkspaceProvisionResult> EnsureImportedWorkspaceAsync(
        ProjectConfig project,
        TeaBoxPerforceCredentials credentials,
        string launcherRoot,
        string? workspaceView,
        CancellationToken cancellationToken = default,
        IProgress<PerforceWorkspaceProvisionPhase>? workspaceProgress = null) =>
        EnsureWorkspaceAsync(project, credentials, launcherRoot, cancellationToken, workspaceView);

    Task<PerforceWorkspaceProvisionResult> RecordImportedWorkspaceAsync(
        ProjectConfig project,
        string server,
        string user,
        string workspace,
        string workspaceRoot,
        string workspaceView,
        string launcherRoot,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new PerforceWorkspaceProvisionResult(
            PerforceWorkspaceProvisionStatus.Failed,
            "Imported workspace state persistence is unavailable."));

    Task<string?> LoadSavedViewAsync(
        string projectId,
        string server,
        string user,
        string workspace,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);
}

/// <summary>
/// Creates and initially syncs a project Perforce client only when an explicit settings save requests it.
/// </summary>
public sealed class PerforceWorkspaceProvisioner : IPerforceWorkspaceProvisioner
{
    private const int MaximumMarkerBytes = 256 * 1024;
    private const int MaximumViewCharacters = 32 * 1024;
    private const int MaximumViewLines = 256;
    private const int MaximumWorkspaceNameLength = 128;
    private const string DefaultWorkspaceViewTemplate = "//rnd/proto/unreal/... //{Workspace}/...";
    private static readonly JsonSerializerOptions MarkerJsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    private readonly IPerforceLoginService _loginService;
    private readonly IPerforceCommandRunner _commandRunner;
    private readonly string _stateDirectory;

    public PerforceWorkspaceProvisioner(
        IPerforceLoginService loginService,
        IPerforceCommandRunner commandRunner,
        string stateDirectory)
    {
        _loginService = loginService ?? throw new ArgumentNullException(nameof(loginService));
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        _stateDirectory = Path.GetFullPath(stateDirectory);
    }

    public async Task<string?> LoadSavedViewAsync(
        string projectId,
        string server,
        string user,
        string workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        cancellationToken.ThrowIfCancellationRequested();

        var markerPath = GetMarkerPath(projectId, server, user, workspace);
        var marker = await ReadMarkerAsync(markerPath, cancellationToken).ConfigureAwait(false);
        return marker?.View is { } savedView
            ? RestoreWorkspaceToken(savedView, workspace)
            : null;
    }

    public async Task<PerforceWorkspaceProvisionResult> RecordImportedWorkspaceAsync(
        ProjectConfig project,
        string server,
        string user,
        string workspace,
        string requestedRoot,
        string workspaceView,
        string launcherRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(project.Error)
            || project.PerforceStream is not null
            || !IsSafeConnectionValue(server)
            || !IsSafeConnectionValue(user)
            || !IsSafeWorkspaceName(workspace))
        {
            return Failed("The imported Perforce workspace settings are invalid.");
        }

        if (!TryValidateWorkspaceRoot(requestedRoot, launcherRoot, out var workspaceRoot, out var rootError))
            return Failed(rootError);
        if (!TryNormalizeWorkspaceView(workspaceView, workspace, out var normalizedView))
            return Failed("The imported Perforce client View is invalid.");

        PerforceCommandResult clientSpec;
        try
        {
            clientSpec = await _commandRunner.RunAsync(
                server,
                user,
                workspace: null,
                ["client", "-o", workspace],
                standardInput: null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Failed("The imported Perforce workspace could not be verified.");
        }

        var credentials = new TeaBoxPerforceCredentials(
            server,
            user,
            workspace,
            string.Empty,
            workspaceRoot);
        if (!clientSpec.Succeeded
            || !ClassicClientSpecMatches(clientSpec.StandardOutput, credentials, workspaceRoot, normalizedView))
        {
            return Failed("The Perforce client spec changed before import and was not applied.");
        }

        try
        {
            var markerPath = GetMarkerPath(project.Id, credentials);
            var status = ProjectRootExists(project, workspaceRoot)
                ? WorkspaceMarkerStatus.Completed
                : WorkspaceMarkerStatus.Pending;
            await WriteMarkerAsync(
                markerPath,
                CreateMarker(project, credentials, workspaceRoot, status, normalizedView),
                cancellationToken).ConfigureAwait(false);
            return new PerforceWorkspaceProvisionResult(
                PerforceWorkspaceProvisionStatus.Existing,
                "The imported Perforce client spec was recorded.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Failed("The imported Perforce workspace state could not be saved.");
        }
    }

    public async Task<PerforceWorkspaceProvisionResult> CreateWorkspaceOnlyAsync(
        ProjectConfig project,
        TeaBoxPerforceCredentials credentials,
        string launcherRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentException.ThrowIfNullOrWhiteSpace(launcherRoot);
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(project.Error) || project.PerforceStream is not null)
            return Failed("This project cannot create a classic Perforce workspace.");
        if (string.IsNullOrWhiteSpace(project.PerforceView))
            return Failed("Configure PerforceView in the project JSON before creating a classic workspace.");
        if (!IsSafeConnectionValue(credentials.PerforceServer)
            || !IsSafeConnectionValue(credentials.PerforceUserName)
            || !IsSafeWorkspaceName(credentials.PerforceWorkspace))
        {
            return Failed("Perforce workspace settings are incomplete.");
        }
        if (!TryValidateWorkspaceRoot(credentials.WorkspaceRoot, launcherRoot, out var initialRoot, out var rootError))
            return Failed(rootError);
        if (!TryNormalizeWorkspaceView(project.PerforceView, credentials.PerforceWorkspace, out _))
            return Failed("The project's Perforce client View is invalid.");

        if (!string.IsNullOrWhiteSpace(credentials.Password))
        {
            PerforceLoginResult loginResult;
            try
            {
                loginResult = await _loginService.LoginAsync(
                    credentials,
                    includeWorkspaceContext: false,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return Failed("Perforce login failed. Connect with the selected server and user, then try again.");
            }

            if (!loginResult.Succeeded)
                return Failed(loginResult.StatusMessage);
        }

        var workspaceName = credentials.PerforceWorkspace;
        var workspaceRoot = initialRoot;
        if (!TryNormalizeWorkspaceView(project.PerforceView, workspaceName, out var normalizedView))
            return Failed("The project's Perforce client View is invalid.");

        var candidateCredentials = new TeaBoxPerforceCredentials(
            credentials.PerforceServer,
            credentials.PerforceUserName,
            workspaceName,
            credentials.Password,
            workspaceRoot);
        var clientQuery = await RunAsync(
            candidateCredentials,
            workspace: null,
            ["-ztag", "clients", "-e", workspaceName],
            standardInput: null,
            cancellationToken).ConfigureAwait(false);
        if (!clientQuery.Succeeded)
            return Failed("Perforce workspace availability could not be checked. Connect and try again.");

        if (HasClient(clientQuery.StandardOutput, workspaceName))
        {
            var existing = await ReadExistingClientSpecAsync(candidateCredentials, cancellationToken).ConfigureAwait(false);
            if (!existing.Succeeded)
                return Failed("The existing Perforce workspace could not be verified.");

            var existingHost = ReadClientSpecField(existing.StandardOutput, "Host");
            if (!ClassicClientSpecMatches(existing.StandardOutput, candidateCredentials, workspaceRoot, normalizedView)
                || (!string.IsNullOrWhiteSpace(existingHost)
                    && !string.Equals(existingHost, Environment.MachineName, StringComparison.OrdinalIgnoreCase)))
            {
                return Failed($"The Perforce workspace '{workspaceName}' already exists with different settings. Resolve its client spec before retrying.");
            }

            if (!TryPrepareWorkspaceRoot(workspaceRoot, out var prepareError))
                return Failed(prepareError);

            return new PerforceWorkspaceProvisionResult(
                PerforceWorkspaceProvisionStatus.Existing,
                "The matching Perforce workspace is ready to select.",
                workspaceName,
                workspaceRoot);
        }

        workspaceRoot = credentials.WorkspaceRootWasOverridden
            ? initialRoot
            : PerforceWorkspaceDefaults.ResolveSuggestedWorkspaceRoot(project.PerforceWorkspaceRoot, workspaceName);
        if (!TryValidateWorkspaceRoot(workspaceRoot, launcherRoot, out workspaceRoot, out rootError))
            return Failed(rootError);
        candidateCredentials = new TeaBoxPerforceCredentials(
            credentials.PerforceServer,
            credentials.PerforceUserName,
            workspaceName,
            credentials.Password,
            workspaceRoot);

        var template = await RunAsync(
            candidateCredentials,
            workspace: null,
            ["client", "-o", workspaceName],
            standardInput: null,
            cancellationToken).ConfigureAwait(false);
        if (!template.Succeeded)
            return Failed("The Perforce client template could not be loaded. Connect and try again.");

        string clientForm;
        try
        {
            clientForm = SetClientSpecField(template.StandardOutput, "Client", workspaceName);
            clientForm = SetClientSpecField(clientForm, "Owner", credentials.PerforceUserName);
            clientForm = SetClientSpecField(clientForm, "Root", FormatClientRoot(workspaceRoot));
            clientForm = SetClientSpecView(clientForm, normalizedView);
        }
        catch (InvalidDataException)
        {
            return Failed("The Perforce client template or project View is invalid.");
        }

        var finalClientQuery = await RunAsync(
            candidateCredentials,
            workspace: null,
            ["-ztag", "clients", "-e", workspaceName],
            standardInput: null,
            cancellationToken).ConfigureAwait(false);
        if (!finalClientQuery.Succeeded)
            return Failed("Perforce workspace availability could not be checked. Connect and try again.");

        if (HasClient(finalClientQuery.StandardOutput, workspaceName))
        {
            var appearedClient = await ReadExistingClientSpecAsync(candidateCredentials, cancellationToken).ConfigureAwait(false);
            if (!appearedClient.Succeeded)
                return Failed("The existing Perforce workspace could not be verified.");

            var appearedHost = ReadClientSpecField(appearedClient.StandardOutput, "Host");
            if (!ClassicClientSpecMatches(appearedClient.StandardOutput, candidateCredentials, workspaceRoot, normalizedView)
                || (!string.IsNullOrWhiteSpace(appearedHost)
                    && !string.Equals(appearedHost, Environment.MachineName, StringComparison.OrdinalIgnoreCase)))
            {
                return Failed($"The Perforce workspace '{workspaceName}' already exists with different settings. Resolve its client spec before retrying.");
            }

            if (!TryPrepareWorkspaceRoot(workspaceRoot, out var appearedRootError))
                return Failed(appearedRootError);

            return new PerforceWorkspaceProvisionResult(
                PerforceWorkspaceProvisionStatus.Existing,
                "The matching Perforce workspace is ready to select.",
                workspaceName,
                workspaceRoot);
        }

        if (!TryPrepareWorkspaceRoot(workspaceRoot, out var rootPrepareError))
            return Failed(rootPrepareError);

        // p4 client -i can create or edit; the final check narrows but cannot eliminate that race.
        var createResult = await RunAsync(
            candidateCredentials,
            workspace: null,
            ["client", "-i"],
            clientForm,
            cancellationToken).ConfigureAwait(false);
        if (!createResult.Succeeded)
            return Failed("The Perforce workspace could not be created. Connect and try again.");

        var createdSpec = await ReadExistingClientSpecAsync(candidateCredentials, cancellationToken).ConfigureAwait(false);
        var createdHost = createdSpec.Succeeded
            ? ReadClientSpecField(createdSpec.StandardOutput, "Host")
            : null;
        if (!createdSpec.Succeeded
            || !ClassicClientSpecMatches(createdSpec.StandardOutput, candidateCredentials, workspaceRoot, normalizedView)
            || (!string.IsNullOrWhiteSpace(createdHost)
                && !string.Equals(createdHost, Environment.MachineName, StringComparison.OrdinalIgnoreCase)))
        {
            return Failed("The Perforce workspace was created but could not be verified.");
        }

        return new PerforceWorkspaceProvisionResult(
            PerforceWorkspaceProvisionStatus.Created,
            "The Perforce workspace was created and is ready to select.",
            workspaceName,
            workspaceRoot);
    }

    Task<PerforceWorkspaceProvisionResult> IPerforceWorkspaceProvisioner.EnsureWorkspaceAsync(
        ProjectConfig project,
        TeaBoxPerforceCredentials credentials,
        string launcherRoot,
        CancellationToken cancellationToken) =>
        EnsureWorkspaceAsync(project, credentials, launcherRoot, cancellationToken, workspaceView: null);

    public Task<PerforceWorkspaceProvisionResult> EnsureWorkspaceAsync(
        ProjectConfig project,
        TeaBoxPerforceCredentials credentials,
        string launcherRoot,
        CancellationToken cancellationToken = default,
        string? workspaceView = null) =>
        EnsureWorkspaceCoreAsync(
            project,
            credentials,
            launcherRoot,
            cancellationToken,
            workspaceView,
            allowClientCreation: true,
            acceptImportedSpec: false);

    public Task<PerforceWorkspaceProvisionResult> EnsureImportedWorkspaceAsync(
        ProjectConfig project,
        TeaBoxPerforceCredentials credentials,
        string launcherRoot,
        string? workspaceView,
        CancellationToken cancellationToken = default,
        IProgress<PerforceWorkspaceProvisionPhase>? workspaceProgress = null) =>
        EnsureWorkspaceCoreAsync(
            project,
            credentials,
            launcherRoot,
            cancellationToken,
            workspaceView,
            allowClientCreation: false,
            acceptImportedSpec: true,
            syncProgress: workspaceProgress);

    private async Task<PerforceWorkspaceProvisionResult> EnsureWorkspaceCoreAsync(
        ProjectConfig project,
        TeaBoxPerforceCredentials credentials,
        string launcherRoot,
        CancellationToken cancellationToken,
        string? workspaceView,
        bool allowClientCreation,
        bool acceptImportedSpec,
        IProgress<PerforceWorkspaceProvisionPhase>? syncProgress = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentException.ThrowIfNullOrWhiteSpace(launcherRoot);
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(project.Error))
        {
            return Failed("The project configuration is invalid.");
        }

        var isStreamClient = project.PerforceStream is not null;
        if (isStreamClient && !IsSafeStream(project.PerforceStream!))
        {
            return Failed("The project's Perforce stream is invalid.");
        }

        if (!TryValidateWorkspaceRoot(credentials.WorkspaceRoot, launcherRoot, out var workspaceRoot, out var error))
        {
            return Failed(error);
        }

        if (!IsSafeConnectionValue(credentials.PerforceServer)
            || !IsSafeConnectionValue(credentials.PerforceUserName)
            || !IsSafeWorkspaceName(credentials.PerforceWorkspace)
            || string.IsNullOrWhiteSpace(credentials.Password))
        {
            return Failed("Perforce workspace settings are incomplete.");
        }

        string? normalizedView = null;
        if (!isStreamClient
            && !TryNormalizeWorkspaceView(
                workspaceView ?? project.PerforceView ?? DefaultWorkspaceViewTemplate,
                credentials.PerforceWorkspace,
                out normalizedView))
        {
            return Failed("The project's Perforce client view is invalid.");
        }

        var markerPath = GetMarkerPath(project.Id, credentials);
        var marker = await ReadMarkerAsync(markerPath, cancellationToken).ConfigureAwait(false);
        if (marker is not null
            && !MarkerMatches(marker, project, credentials, workspaceRoot, normalizedView))
        {
            if (!acceptImportedSpec)
                return Failed("Saved workspace setup state does not match the selected project settings.");

            marker = null;
        }

        PerforceLoginResult loginResult;
        try
        {
            loginResult = await _loginService.LoginAsync(
                credentials,
                includeWorkspaceContext: false,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Failed("Perforce login could not be completed.");
        }

        if (!loginResult.Succeeded)
        {
            return Failed(loginResult.StatusMessage);
        }

        var clientQuery = await RunAsync(
            credentials,
            workspace: null,
            ["-ztag", "clients", "-e", credentials.PerforceWorkspace],
            standardInput: null,
            cancellationToken).ConfigureAwait(false);
        if (!clientQuery.Succeeded)
        {
            return Failed("The Perforce workspace could not be checked.");
        }

        var clientExists = HasClient(clientQuery.StandardOutput, credentials.PerforceWorkspace);
        var createdClient = false;
        if (clientExists)
        {
            var clientSpec = await ReadExistingClientSpecAsync(credentials, cancellationToken).ConfigureAwait(false);
            if (!clientSpec.Succeeded)
            {
                return Failed("The existing Perforce workspace could not be read.");
            }

            var clientSpecMatches = isStreamClient
                ? ClientSpecMatches(clientSpec.StandardOutput, credentials, project.PerforceStream!, workspaceRoot)
                : ClassicClientSpecMatches(clientSpec.StandardOutput, credentials, workspaceRoot, normalizedView!);
            if (!clientSpecMatches)
            {
                return Failed("The existing Perforce workspace has a different stream, view, or root and was left unchanged.");
            }

            if (marker?.Status == WorkspaceMarkerStatus.Completed)
            {
                return new PerforceWorkspaceProvisionResult(
                    PerforceWorkspaceProvisionStatus.Existing,
                    "The existing Perforce workspace was left unchanged.");
            }

            if (marker is null && ProjectRootExists(project, workspaceRoot))
            {
                marker = CreateMarker(project, credentials, workspaceRoot, WorkspaceMarkerStatus.Completed, normalizedView);
                await WriteMarkerAsync(markerPath, marker, cancellationToken).ConfigureAwait(false);
                return new PerforceWorkspaceProvisionResult(
                    PerforceWorkspaceProvisionStatus.Existing,
                    "The existing Perforce workspace was left unchanged.");
            }
        }
        else
        {
            if (!allowClientCreation)
                return Failed("The imported Perforce workspace no longer exists. Create it in P4V and refresh.");

            createdClient = true;
            marker = CreateMarker(project, credentials, workspaceRoot, WorkspaceMarkerStatus.Pending, normalizedView);
            await WriteMarkerAsync(markerPath, marker, cancellationToken).ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(workspaceRoot);
                EnsureNoReparsePointComponents(workspaceRoot);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return Pending("The local workspace directory could not be prepared.");
            }

            var templateArguments = isStreamClient
                ? new[] { "client", "-S", project.PerforceStream!, "-o", credentials.PerforceWorkspace }
                : ["client", "-o", credentials.PerforceWorkspace];
            var template = await RunAsync(
                credentials,
                workspace: null,
                templateArguments,
                standardInput: null,
                cancellationToken).ConfigureAwait(false);
            if (!template.Succeeded)
            {
                return Pending(isStreamClient
                    ? "The Perforce stream workspace template could not be created."
                    : "The Perforce client template could not be created.");
            }

            string clientForm;
            try
            {
                clientForm = SetClientSpecField(template.StandardOutput, "Client", credentials.PerforceWorkspace);
                clientForm = SetClientSpecField(clientForm, "Owner", credentials.PerforceUserName);
                clientForm = SetClientSpecField(clientForm, "Root", FormatClientRoot(workspaceRoot));
                clientForm = isStreamClient
                    ? SetClientSpecField(clientForm, "Stream", project.PerforceStream!)
                    : SetClientSpecView(clientForm, normalizedView!);
            }
            catch (InvalidDataException)
            {
                return Pending(isStreamClient
                    ? "The Perforce stream workspace template is invalid."
                    : "The Perforce client template is invalid.");
            }

            var finalClientQuery = await RunAsync(
                credentials,
                workspace: null,
                ["-ztag", "clients", "-e", credentials.PerforceWorkspace],
                standardInput: null,
                cancellationToken).ConfigureAwait(false);
            if (!finalClientQuery.Succeeded)
                return Pending("The Perforce workspace could not be checked before creation. Save again to retry.");

            var submitClientForm = true;
            if (HasClient(finalClientQuery.StandardOutput, credentials.PerforceWorkspace))
            {
                var appearedClient = await ReadExistingClientSpecAsync(credentials, cancellationToken).ConfigureAwait(false);
                if (!appearedClient.Succeeded)
                    return Pending("The existing Perforce workspace could not be verified.");

                var appearedClientMatches = isStreamClient
                    ? ClientSpecMatches(appearedClient.StandardOutput, credentials, project.PerforceStream!, workspaceRoot)
                    : ClassicClientSpecMatches(appearedClient.StandardOutput, credentials, workspaceRoot, normalizedView!);
                if (!appearedClientMatches)
                    return Pending("The existing Perforce workspace has a different stream, View, or root and was left unchanged.");

                createdClient = false;
                submitClientForm = false;
            }

            if (submitClientForm)
            {
                var createResult = await RunAsync(
                    credentials,
                    workspace: null,
                    ["client", "-i"],
                    clientForm,
                    cancellationToken).ConfigureAwait(false);
                if (!createResult.Succeeded)
                {
                    return Pending("The Perforce workspace could not be created. Save again to retry.");
                }
            }

            var createdSpec = await ReadExistingClientSpecAsync(credentials, cancellationToken).ConfigureAwait(false);
            var createdSpecMatches = createdSpec.Succeeded && (isStreamClient
                ? ClientSpecMatches(createdSpec.StandardOutput, credentials, project.PerforceStream!, workspaceRoot)
                : ClassicClientSpecMatches(createdSpec.StandardOutput, credentials, workspaceRoot, normalizedView!));
            if (!createdSpecMatches)
            {
                return Pending("The new Perforce workspace could not be verified. Save again to retry.");
            }
        }

        if (marker is null)
        {
            marker = CreateMarker(project, credentials, workspaceRoot, WorkspaceMarkerStatus.Pending, normalizedView);
            await WriteMarkerAsync(markerPath, marker, cancellationToken).ConfigureAwait(false);
        }

        if (!isStreamClient)
        {
            try
            {
                Directory.CreateDirectory(workspaceRoot);
                EnsureNoReparsePointComponents(workspaceRoot);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return Pending("The local workspace directory could not be prepared.");
            }
        }

        syncProgress?.Report(PerforceWorkspaceProvisionPhase.InitialSyncStarted);
        var syncResult = await RunAsync(
            credentials,
            credentials.PerforceWorkspace,
            ["sync"],
            standardInput: null,
            cancellationToken).ConfigureAwait(false);
        if (!syncResult.Succeeded)
        {
            marker = marker with { Status = WorkspaceMarkerStatus.Pending };
            await WriteMarkerAsync(markerPath, marker, cancellationToken).ConfigureAwait(false);
            return Pending("The initial Perforce sync did not complete. Save again to retry.");
        }

        if (!isStreamClient && !ProjectRootExists(project, workspaceRoot))
        {
            marker = marker with { Status = WorkspaceMarkerStatus.Pending };
            await WriteMarkerAsync(markerPath, marker, cancellationToken).ConfigureAwait(false);
            return Pending("The sync completed, but the client View did not populate the project root. Check the View and save again.");
        }

        marker = CreateMarker(project, credentials, workspaceRoot, WorkspaceMarkerStatus.Completed, normalizedView);
        await WriteMarkerAsync(markerPath, marker, cancellationToken).ConfigureAwait(false);
        var successStatus = createdClient
            ? PerforceWorkspaceProvisionStatus.CreatedAndSynced
            : PerforceWorkspaceProvisionStatus.ExistingAndSynced;
        return new PerforceWorkspaceProvisionResult(successStatus, "The project Perforce workspace is ready.");
    }

    private Task<PerforceCommandResult> ReadExistingClientSpecAsync(
        TeaBoxPerforceCredentials credentials,
        CancellationToken cancellationToken) =>
        RunAsync(
            credentials,
            workspace: null,
            ["client", "-o", credentials.PerforceWorkspace],
            standardInput: null,
            cancellationToken);

    private Task<PerforceCommandResult> RunAsync(
        TeaBoxPerforceCredentials credentials,
        string? workspace,
        IReadOnlyList<string> arguments,
        string? standardInput,
        CancellationToken cancellationToken) =>
        _commandRunner.RunAsync(
            credentials.PerforceServer,
            credentials.PerforceUserName,
            workspace,
            arguments,
            standardInput,
            cancellationToken);

    private async Task<WorkspaceMarker?> ReadMarkerAsync(string markerPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(markerPath))
        {
            return null;
        }

        var attributes = File.GetAttributes(markerPath);
        if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) != 0)
        {
            throw new InvalidDataException("Perforce workspace setup state is not a regular file.");
        }

        var fileInfo = new FileInfo(markerPath);
        if (fileInfo.Length > MaximumMarkerBytes)
        {
            throw new InvalidDataException("Perforce workspace setup state exceeds its size limit.");
        }

        var bytes = await File.ReadAllBytesAsync(markerPath, cancellationToken).ConfigureAwait(false);
        WorkspaceMarker marker;
        try
        {
            marker = JsonSerializer.Deserialize<WorkspaceMarker>(bytes, MarkerJsonOptions)
                ?? throw new InvalidDataException("Perforce workspace setup state is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Perforce workspace setup state is invalid.", exception);
        }

        if (marker.SchemaVersion != 1
            || marker.Status is not (WorkspaceMarkerStatus.Pending or WorkspaceMarkerStatus.Completed)
            || (marker.Stream is null) == (marker.View is null))
        {
            throw new InvalidDataException("Perforce workspace setup state is unsupported.");
        }

        if (marker.View is not null
            && (marker.View.Length > MaximumViewCharacters
                || !TryNormalizeWorkspaceView(marker.View, marker.Workspace, out var normalizedView)
                || !string.Equals(marker.View, normalizedView, StringComparison.Ordinal)))
        {
            throw new InvalidDataException("Perforce workspace setup state contains an invalid client view.");
        }

        return marker;
    }

    private async Task WriteMarkerAsync(
        string markerPath,
        WorkspaceMarker marker,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_stateDirectory);
        var temporaryPath = Path.Combine(_stateDirectory, $".{Path.GetFileName(markerPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(marker, MarkerJsonOptions);
            if (bytes.Length > MaximumMarkerBytes)
            {
                throw new InvalidDataException("Perforce workspace setup state exceeds its size limit.");
            }

            await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, markerPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private string GetMarkerPath(string projectId, TeaBoxPerforceCredentials credentials) =>
        GetMarkerPath(
            projectId,
            credentials.PerforceServer,
            credentials.PerforceUserName,
            credentials.PerforceWorkspace);

    private string GetMarkerPath(string projectId, string server, string user, string workspace)
    {
        var key = string.Join("\0", projectId, server, user, workspace);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(_stateDirectory, $"{hash}.json");
    }

    private static bool MarkerMatches(
        WorkspaceMarker marker,
        ProjectConfig project,
        TeaBoxPerforceCredentials credentials,
        string workspaceRoot,
        string? view) =>
        string.Equals(marker.Server, credentials.PerforceServer, StringComparison.Ordinal)
        && string.Equals(marker.User, credentials.PerforceUserName, StringComparison.Ordinal)
        && string.Equals(marker.Workspace, credentials.PerforceWorkspace, StringComparison.Ordinal)
        && string.Equals(marker.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase)
        && string.Equals(marker.Stream, project.PerforceStream, StringComparison.Ordinal)
        && string.Equals(marker.View, view, StringComparison.Ordinal)
        && PathsEqual(marker.Root, workspaceRoot);

    private static WorkspaceMarker CreateMarker(
        ProjectConfig project,
        TeaBoxPerforceCredentials credentials,
        string workspaceRoot,
        WorkspaceMarkerStatus status,
        string? view = null) =>
        new(
            1,
            credentials.PerforceServer,
            credentials.PerforceUserName,
            credentials.PerforceWorkspace,
            project.Id,
            project.PerforceStream,
            workspaceRoot,
            status,
            view);

    private static bool HasClient(string taggedOutput, string workspace)
    {
        foreach (var line in taggedOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            const string ClientTag = "... client ";
            if (line.StartsWith(ClientTag, StringComparison.Ordinal)
                && string.Equals(line[ClientTag.Length..].Trim(), workspace, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ClientSpecMatches(
        string clientSpec,
        TeaBoxPerforceCredentials credentials,
        string stream,
        string workspaceRoot) =>
        string.Equals(ReadClientSpecField(clientSpec, "Client"), credentials.PerforceWorkspace, StringComparison.OrdinalIgnoreCase)
        && string.Equals(ReadClientSpecField(clientSpec, "Owner"), credentials.PerforceUserName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(ReadClientSpecField(clientSpec, "Stream"), stream, StringComparison.Ordinal)
        && PathsEqual(ReadClientSpecField(clientSpec, "Root"), workspaceRoot);

    private static bool ClassicClientSpecMatches(
        string clientSpec,
        TeaBoxPerforceCredentials credentials,
        string workspaceRoot,
        string expectedView) =>
        string.Equals(ReadClientSpecField(clientSpec, "Client"), credentials.PerforceWorkspace, StringComparison.OrdinalIgnoreCase)
        && string.Equals(ReadClientSpecField(clientSpec, "Owner"), credentials.PerforceUserName, StringComparison.OrdinalIgnoreCase)
        && PathsEqual(ReadClientSpecField(clientSpec, "Root"), workspaceRoot)
        && TryReadClientSpecView(clientSpec, credentials.PerforceWorkspace, out var actualView)
        && string.Equals(actualView, expectedView, StringComparison.Ordinal);

    internal static bool TryReadClientSpecView(string clientSpec, string workspace, out string normalizedView)
    {
        normalizedView = string.Empty;
        var lines = clientSpec.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var fieldIndex = Array.FindIndex(lines, static line => line.StartsWith("View:", StringComparison.OrdinalIgnoreCase));
        if (fieldIndex < 0)
        {
            return false;
        }

        var viewLines = new List<string>();
        for (var index = fieldIndex + 1; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                break;
            }

            if (!string.IsNullOrWhiteSpace(line))
            {
                viewLines.Add(line.Trim());
            }
        }

        return TryNormalizeWorkspaceView(string.Join('\n', viewLines), workspace, out normalizedView);
    }

    private static bool TryNormalizeWorkspaceView(
        string? view,
        string workspace,
        out string normalizedView)
    {
        normalizedView = string.Empty;
        if (string.IsNullOrWhiteSpace(view)
            || view.Length > MaximumViewCharacters
            || view.Any(static character => char.IsControl(character) && character is not '\r' and not '\n'))
        {
            return false;
        }

        var substitutedView = view.Replace("{Workspace}", workspace, StringComparison.Ordinal);
        if (substitutedView.Length > MaximumViewCharacters)
        {
            return false;
        }

        var mappings = new List<string>();
        var lines = substitutedView.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        foreach (var line in lines)
        {
            var mapping = line.Trim();
            if (mapping.Length == 0)
            {
                continue;
            }

            var fields = mapping.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 2
                || !IsSafeDepotPath(fields[0], allowMappingModifier: true)
                || !IsSafeClientViewPath(fields[1], workspace))
            {
                return false;
            }

            mappings.Add(string.Join(' ', fields));
            if (mappings.Count > MaximumViewLines)
            {
                return false;
            }
        }

        if (mappings.Count == 0)
        {
            return false;
        }

        normalizedView = string.Join('\n', mappings);
        return normalizedView.Length <= MaximumViewCharacters;
    }

    internal static string RestoreWorkspaceToken(string view, string workspace)
    {
        var destinationPrefix = $"//{workspace}/";
        var mappings = view.Split('\n');
        for (var index = 0; index < mappings.Length; index++)
        {
            var fields = mappings[index].Split(' ', 2, StringSplitOptions.None);
            if (fields.Length == 2 && fields[1].StartsWith(destinationPrefix, StringComparison.OrdinalIgnoreCase))
            {
                fields[1] = $"//{{Workspace}}/{fields[1][destinationPrefix.Length..]}";
                mappings[index] = string.Join(' ', fields);
            }
        }

        return string.Join('\n', mappings);
    }

    private static bool IsSafeDepotPath(string path, bool allowMappingModifier)
    {
        if (allowMappingModifier && path.Length > 1 && path[0] is '+' or '-')
        {
            path = path[1..];
        }

        return IsSafePerforcePath(path);
    }

    private static bool IsSafeClientViewPath(string path, string workspace)
    {
        var prefix = $"//{workspace}/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsSafePerforcePath(path)
            && path[prefix.Length..].Split('/').All(static segment => segment.Length > 0 && segment is not "." and not "..");
    }

    private static bool IsSafePerforcePath(string path)
    {
        if (!path.StartsWith("//", StringComparison.Ordinal)
            || path.Contains('\\')
            || path.EndsWith("/", StringComparison.Ordinal)
            || path.Any(char.IsWhiteSpace))
        {
            return false;
        }

        return path[2..].Split('/').All(static segment => segment.Length > 0 && segment is not "." and not "..");
    }

    private static string SetClientSpecView(string clientSpec, string view)
    {
        var lines = clientSpec.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n').ToList();
        var fieldIndex = lines.FindIndex(static line => line.StartsWith("View:", StringComparison.OrdinalIgnoreCase));
        if (fieldIndex < 0)
        {
            throw new InvalidDataException("The Perforce client form is missing View.");
        }

        var blockEnd = fieldIndex + 1;
        while (blockEnd < lines.Count
            && (lines[blockEnd].Length == 0 || char.IsWhiteSpace(lines[blockEnd][0])))
        {
            blockEnd++;
        }

        lines[fieldIndex] = "View:";
        lines.RemoveRange(fieldIndex + 1, blockEnd - fieldIndex - 1);
        lines.InsertRange(fieldIndex + 1, view.Split('\n').Select(static mapping => $"\t{mapping}"));
        return string.Join('\n', lines);
    }

    private static bool ProjectRootExists(ProjectConfig project, string workspaceRoot)
    {
        var rootTemplate = project.RootTemplate;
        var projectRoot = !string.IsNullOrWhiteSpace(rootTemplate)
            && rootTemplate.Contains("{WorkspaceRoot}", StringComparison.Ordinal)
                ? rootTemplate.Replace("{WorkspaceRoot}", workspaceRoot, StringComparison.Ordinal)
                : project.Root ?? rootTemplate;
        if (string.IsNullOrWhiteSpace(projectRoot)
            || projectRoot.Contains("{WorkspaceRoot}", StringComparison.Ordinal))
        {
            return false;
        }

        if (!Path.IsPathFullyQualified(projectRoot))
        {
            var baseDirectory = string.IsNullOrWhiteSpace(project.ConfigDirectory)
                ? workspaceRoot
                : project.ConfigDirectory;
            projectRoot = Path.Combine(baseDirectory, projectRoot);
        }

        try
        {
            var fullProjectRoot = Path.GetFullPath(projectRoot);
            return Directory.Exists(fullProjectRoot)
                && Directory.EnumerateFiles(fullProjectRoot, "*.uproject", SearchOption.TopDirectoryOnly).Any();
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static string SetClientSpecField(string clientSpec, string fieldName, string fieldValue)
    {
        var lines = clientSpec.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var prefix = fieldName + ":";
        var fieldIndex = lines.FindIndex(line => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (fieldIndex < 0)
        {
            throw new InvalidDataException($"The Perforce client form is missing {fieldName}.");
        }

        lines[fieldIndex] = $"{fieldName}: {fieldValue}";
        return string.Join('\n', lines);
    }

    internal static string? ReadClientSpecField(string clientSpec, string fieldName)
    {
        var prefix = fieldName + ":";
        foreach (var line in clientSpec.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var value = line[prefix.Length..].Trim();
                if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                {
                    value = value[1..^1];
                }

                return value;
            }
        }

        return null;
    }

    private static string FormatClientRoot(string workspaceRoot) =>
        workspaceRoot.Any(char.IsWhiteSpace) ? $"\"{workspaceRoot}\"" : workspaceRoot;

    private static bool TryPrepareWorkspaceRoot(string workspaceRoot, out string error)
    {
        try
        {
            Directory.CreateDirectory(workspaceRoot);
            EnsureNoReparsePointComponents(workspaceRoot);
            error = string.Empty;
            return true;
        }
        catch (InvalidDataException)
        {
            error = "The Perforce workspace root cannot contain reparse points.";
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            error = "Access was denied while preparing the Perforce workspace root.";
            return false;
        }
        catch (System.Security.SecurityException)
        {
            error = "Access was denied while preparing the Perforce workspace root.";
            return false;
        }
        catch (IOException)
        {
            error = "The Perforce workspace root could not be prepared. Check the drive, path, and available space.";
            return false;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            error = "The Perforce workspace root path is invalid or unsupported.";
            return false;
        }
    }

    internal static bool TryValidateWorkspaceRoot(
        string? requestedRoot,
        string launcherRoot,
        out string workspaceRoot,
        out string error)
    {
        workspaceRoot = string.Empty;
        if (string.IsNullOrWhiteSpace(requestedRoot))
        {
            error = "Enter a Perforce workspace root.";
            return false;
        }

        if (!string.Equals(requestedRoot, requestedRoot.Trim(), StringComparison.Ordinal)
            || requestedRoot.Any(char.IsControl))
        {
            error = "The Perforce workspace root must not contain leading/trailing whitespace or control characters.";
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(requestedRoot))
            {
                error = "The Perforce workspace root must be an absolute path.";
                return false;
            }

            workspaceRoot = Path.GetFullPath(requestedRoot);
            var fullLauncherRoot = Path.GetFullPath(launcherRoot);
            if (PathsOverlap(workspaceRoot, fullLauncherRoot))
            {
                error = "The Perforce workspace root must not overlap the Launcher installation directory.";
                return false;
            }

            if (File.Exists(workspaceRoot))
            {
                error = "The Perforce workspace root is a file, not a directory.";
                return false;
            }

            EnsureNoReparsePointComponents(workspaceRoot);
            error = string.Empty;
            return true;
        }
        catch (InvalidDataException)
        {
            error = "The Perforce workspace root cannot contain reparse points.";
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            error = "Access was denied while validating the Perforce workspace root.";
            return false;
        }
        catch (System.Security.SecurityException)
        {
            error = "Access was denied while validating the Perforce workspace root.";
            return false;
        }
        catch (IOException)
        {
            error = "The Perforce workspace root could not be validated because the path could not be accessed.";
            return false;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            error = "The Perforce workspace root path is invalid or unsupported.";
            return false;
        }
    }

    private static bool PathsOverlap(string firstPath, string secondPath) =>
        IsWithin(firstPath, secondPath) || IsWithin(secondPath, firstPath);

    private static bool IsWithin(string root, string candidate)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(candidate));
        return relative == "."
            || (!Path.IsPathRooted(relative)
                && relative is not ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    private static bool PathsEqual(string? left, string right)
    {
        if (string.IsNullOrWhiteSpace(left))
        {
            return false;
        }

        try
        {
            return string.Equals(
                NormalizeWindowsPath(left),
                NormalizeWindowsPath(right),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static string NormalizeWindowsPath(string path)
    {
        var value = path.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            value = value[1..^1];
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
    }

    private static void EnsureNoReparsePointComponents(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var volumeRoot = Path.GetPathRoot(fullPath)
            ?? throw new InvalidDataException("The Perforce workspace path has no filesystem root.");
        var relative = Path.GetRelativePath(volumeRoot, fullPath);
        var currentPath = volumeRoot;
        if ((File.GetAttributes(currentPath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("The Perforce workspace path cannot use a reparse-point root.");
        }

        if (relative == ".")
        {
            return;
        }

        foreach (var component in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            currentPath = Path.Combine(currentPath, component);
            if (!File.Exists(currentPath) && !Directory.Exists(currentPath))
            {
                break;
            }

            if ((File.GetAttributes(currentPath) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("The Perforce workspace path cannot contain reparse points.");
            }
        }
    }

    private static bool IsSafeStream(string stream) =>
        stream.StartsWith("//", StringComparison.Ordinal)
        && !stream.Contains('\\')
        && !stream.Contains('@')
        && !stream.Contains('#')
        && !stream.Contains('*')
        && !stream.Contains('%')
        && !stream.Contains('?')
        && !stream.Contains("...", StringComparison.Ordinal)
        && !stream.Any(char.IsControl)
        && stream[2..].Split('/').Length >= 2
        && stream[2..].Split('/').All(static segment =>
            segment.Length > 0 && segment is not "." and not "..");

    private static bool IsSafeWorkspaceName(string value) =>
        IsSafeConnectionValue(value)
        && value.Length <= 128
        && char.IsAsciiLetterOrDigit(value[0])
        && value.All(static character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    private static bool IsSafeConnectionValue(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && string.Equals(value, value.Trim(), StringComparison.Ordinal)
        && !value.Any(char.IsControl);

    private static PerforceWorkspaceProvisionResult Pending(string message) =>
        new(PerforceWorkspaceProvisionStatus.SyncPending, message);

    private static PerforceWorkspaceProvisionResult Failed(string message) =>
        new(PerforceWorkspaceProvisionStatus.Failed, message);

    private enum WorkspaceMarkerStatus
    {
        Pending,
        Completed
    }

    private sealed record WorkspaceMarker(
        int SchemaVersion,
        string Server,
        string User,
        string Workspace,
        string ProjectId,
        string? Stream,
        string Root,
        WorkspaceMarkerStatus Status,
        string? View = null);
}
