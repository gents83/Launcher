using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using Launcher.App.Perforce;
using Launcher.App.Settings;
using Launcher.App.Web;
using Launcher.App.Views;
using Launcher.Core.Configuration;
using Launcher.Core.Processes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Launcher.App;

public partial class MainWindow : Window
{
    private static readonly JsonSerializerOptions WebMessageJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _virtualHostName;
    private readonly string _artworkHostName;
    private readonly string _entryPoint;
    private readonly LauncherMessageRouter _messageRouter;
    private readonly PerforceToolSetupService _perforceToolSetupService;
    private readonly ArtworkRequestHandler _artworkRequestHandler;
    private readonly Func<Task>? _acknowledgeHealth;
    private readonly CancellationTokenSource _windowLifetime = new();
    private CoreWebView2? _webViewCore;
    private bool _hasAcknowledgedHealth;
    private bool _hasCheckedInitialWorkspaceSetup;

    public MainWindow(
        LauncherConfiguration configuration,
        LauncherSettings settings,
        bool testMode,
        Func<Task>? acknowledgeHealth = null)
    {
        InitializeComponent();
        _acknowledgeHealth = acknowledgeHealth;
        var assembly = typeof(MainWindow).Assembly;
        var assemblyVersion = assembly.GetName().Version
            ?? throw new InvalidOperationException("The launcher assembly has no version.");
        var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assemblyVersion.ToString(3);
        var launcherVersion = FormatLauncherVersion(informationalVersion);
        Title = FormatWindowTitle(informationalVersion);
        _virtualHostName = LauncherHostOrigin.Create(assemblyVersion);
        _artworkHostName = LauncherHostOrigin.CreateArtworkHost(assemblyVersion);
        _entryPoint = CreateEntryPoint(_virtualHostName, launcherVersion);
        ConfigIndexPath = settings.ConfigIndexPath;
        WebView2UserDataDirectory = settings.WebView2UserDataDirectory;
        TestMode = testMode;
        var teaBoxSettingsStore = new TeaBoxProjectSettingsStore(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            new WindowsDpapiPasswordProtector());
        var perforceToolLocator = new PerforceToolLocator();
        var perforceLoginService = new PerforceLoginService(perforceToolLocator);
        _perforceToolSetupService = new PerforceToolSetupService(
            perforceToolLocator,
            new PerforceClientInstaller());
        var perforceCommandRunner = new PerforceCommandRunner(perforceToolLocator);
        var localAppDataRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _messageRouter = new LauncherMessageRouter(
            configuration,
            new ProcessLauncher(),
            testMode,
            cancellationToken => LauncherConfigLoader.LoadAsync(
                ConfigIndexPath,
                cancellationToken,
                teaBoxSettingsStore.LoadWorkspaceRoot),
            teaBoxSettingsStore,
            perforceLoginService,
            _artworkHostName,
            new PerforceWorkspaceProvisioner(
                perforceLoginService,
                perforceCommandRunner,
                Path.Combine(localAppDataRoot, "ProjectLauncher", "workspaces")),
            ResolveLauncherInstallRoot(ConfigIndexPath),
            new PerforceWorkspaceCatalog(perforceCommandRunner),
            new P4vWorkspaceFormAutomation(),
            perforceToolLocator);
        _artworkRequestHandler = new ArtworkRequestHandler(
            _artworkHostName,
            () => _messageRouter.Configuration);
    }

    internal static string ResolveLauncherInstallRoot(string configIndexPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configIndexPath);
        var fullConfigPath = Path.GetFullPath(configIndexPath);
        var configDirectory = Path.GetDirectoryName(fullConfigPath)
            ?? throw new ArgumentException("The config index has no parent directory.", nameof(configIndexPath));

        for (DirectoryInfo? currentDirectory = new DirectoryInfo(configDirectory);
             currentDirectory is not null;
             currentDirectory = currentDirectory.Parent)
        {
            if (File.Exists(Path.Combine(currentDirectory.FullName, "launcher.json"))
                && File.Exists(Path.Combine(currentDirectory.FullName, "LAUNCHER.exe")))
            {
                return Path.GetFullPath(currentDirectory.FullName);
            }
        }

        return Path.GetFullPath(configDirectory);
    }

    public LauncherConfiguration Configuration => _messageRouter.Configuration;

    public string ConfigIndexPath { get; }

    public string WebView2UserDataDirectory { get; }

    public bool TestMode { get; }

    internal static string FormatLauncherVersion(string informationalVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(informationalVersion);
        var buildMetadataStart = informationalVersion.IndexOf('+');
        return buildMetadataStart < 0
            ? informationalVersion
            : informationalVersion[..buildMetadataStart];
    }

    internal static string FormatWindowTitle(string informationalVersion) =>
        $"Project Launcher - v{FormatLauncherVersion(informationalVersion)}";

    internal static string CreateEntryPoint(string virtualHostName, string launcherVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualHostName);
        ArgumentException.ThrowIfNullOrWhiteSpace(launcherVersion);
        return $"https://{virtualHostName}/index.html?launcherVersion={Uri.EscapeDataString(launcherVersion)}";
    }

    internal static bool IsTrustedWebMessageSource(string? source, string expectedHost)
    {
        if (string.IsNullOrWhiteSpace(expectedHost) || !Uri.TryCreate(source, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(uri.Host, expectedHost, StringComparison.OrdinalIgnoreCase) &&
               uri.Port == 443 &&
               string.IsNullOrEmpty(uri.UserInfo);
    }

    internal static bool ShouldAutoOpenFirstUseWorkspaceSetup(
        bool navigationSucceeded,
        bool testMode,
        bool alreadyChecked) =>
        navigationSucceeded && !testMode && !alreadyChecked;

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var webRootDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
            var entryFile = Path.Combine(webRootDirectory, "index.html");
            if (!File.Exists(entryFile))
            {
                throw new FileNotFoundException("The launcher dashboard was not found in the app's wwwroot directory.", entryFile);
            }

            Directory.CreateDirectory(WebView2UserDataDirectory);
            LauncherWebView.CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = WebView2UserDataDirectory
            };

            await LauncherWebView.EnsureCoreWebView2Async();
            _webViewCore = LauncherWebView.CoreWebView2;
            _webViewCore.SetVirtualHostNameToFolderMapping(
                _virtualHostName,
                webRootDirectory,
                CoreWebView2HostResourceAccessKind.DenyCors);
            _webViewCore.WebMessageReceived += WebView_WebMessageReceived;
            _webViewCore.NavigationCompleted += WebView_NavigationCompleted;
            _webViewCore.AddWebResourceRequestedFilter(
                $"https://{_artworkHostName}/artwork*",
                CoreWebView2WebResourceContext.Image);
            _webViewCore.WebResourceRequested += WebView_WebResourceRequested;
            _webViewCore.Navigate(_entryPoint);
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                this,
                $"The launcher dashboard could not be initialized. {exception.Message}",
                "Project Launcher",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Close();
        }
    }

    private async void WebView_NavigationCompleted(
        object? sender,
        CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
            return;

        if (!_hasAcknowledgedHealth && _acknowledgeHealth is not null)
        {
            _hasAcknowledgedHealth = true;
            await _acknowledgeHealth();
        }

        if (!ShouldAutoOpenFirstUseWorkspaceSetup(e.IsSuccess, TestMode, _hasCheckedInitialWorkspaceSetup))
            return;

        _hasCheckedInitialWorkspaceSetup = true;
        await AutoOpenFirstUseWorkspaceSetupAsync();
    }

    private async Task AutoOpenFirstUseWorkspaceSetupAsync()
    {
        if (TestMode || _windowLifetime.IsCancellationRequested)
            return;

        var projectId = _messageRouter.GetInitialWorkspaceSetupProjectId();
        if (projectId is null)
            return;

        try
        {
            var response = await _messageRouter.HandleAsync(
                new LauncherRequest(Guid.NewGuid().ToString("N"), "teabox-workspace-setup-open", projectId),
                _windowLifetime.Token);
            if (TryGetWorkspaceSetupProjectId(response, out var setupProjectId))
                ShowWorkspaceSetupWindow(setupProjectId);
        }
        catch (OperationCanceledException) when (_windowLifetime.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            MessageBox.Show(
                this,
                "Workspace Setup could not be opened automatically. Open it from the project's Perforce settings.",
                "Project Launcher",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void ShowWorkspaceSetupWindow(string projectId)
    {
        new WorkspaceSetupWindow(projectId, _messageRouter, _perforceToolSetupService)
        {
            Owner = this
        }.ShowDialog();
    }

    private async void WebView_WebMessageReceived(
        object? sender,
        CoreWebView2WebMessageReceivedEventArgs e)
    {
        var webViewCore = _webViewCore;
        if (webViewCore is null || !IsTrustedWebMessageSource(e.Source, _virtualHostName))
        {
            return;
        }

        var message = e.WebMessageAsJson;
        LauncherResponse response;
        if (Encoding.UTF8.GetByteCount(message) > LauncherMessageRouter.MaximumMessageSizeBytes)
        {
            response = new LauncherResponse(
                string.Empty,
                false,
                null,
                $"The message exceeds the {LauncherMessageRouter.MaximumMessageSizeBytes}-byte limit.");
        }
        else
        {
            try
            {
                var outputProgress = new Progress<LauncherOperationOutputEvent>(outputEvent =>
                {
                    if (!_windowLifetime.IsCancellationRequested)
                    {
                        webViewCore.PostWebMessageAsJson(JsonSerializer.Serialize(outputEvent, WebMessageJsonOptions));
                    }
                });
                response = await _messageRouter.HandleMessageAsync(message, _windowLifetime.Token, outputProgress);
                if (TryGetWorkspaceSetupProjectId(response, out var workspaceProjectId))
                {
                    try
                    {
                        ShowWorkspaceSetupWindow(workspaceProjectId);
                    }
                    catch (Exception)
                    {
                        response = new LauncherResponse(
                            response.RequestId,
                            false,
                            null,
                            "The Perforce workspace setup window could not be opened.");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        if (!_windowLifetime.IsCancellationRequested)
        {
            webViewCore.PostWebMessageAsJson(JsonSerializer.Serialize(response, WebMessageJsonOptions));
        }
    }

    private void WebView_WebResourceRequested(
        object? sender,
        CoreWebView2WebResourceRequestedEventArgs e)
    {
        var webViewCore = _webViewCore;
        if (webViewCore is null || !Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var requestUri))
        {
            return;
        }

        var resource = _artworkRequestHandler.Handle(requestUri);
        var reasonPhrase = resource.StatusCode == 200 ? "OK" : "Not Found";
        var headers = $"Content-Type: {resource.ContentType}\r\n" +
                      "Cache-Control: no-store\r\n" +
                      "X-Content-Type-Options: nosniff\r\n";
        e.Response = webViewCore.Environment.CreateWebResourceResponse(
            new MemoryStream(resource.Content, writable: false),
            resource.StatusCode,
            reasonPhrase,
            headers);
    }

    private static bool TryGetWorkspaceSetupProjectId(LauncherResponse response, out string projectId)
    {
        projectId = string.Empty;
        if (!response.Success
            || response.Payload is not { ValueKind: JsonValueKind.Object } payload
            || !payload.TryGetProperty("showWorkspaceSetupWindow", out var showWindow)
            || showWindow.ValueKind != JsonValueKind.True
            || !payload.TryGetProperty("projectId", out var projectIdElement)
            || projectIdElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        projectId = projectIdElement.GetString() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(projectId);
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _windowLifetime.Cancel();
        if (_webViewCore is not null)
        {
            _webViewCore.WebMessageReceived -= WebView_WebMessageReceived;
            _webViewCore.NavigationCompleted -= WebView_NavigationCompleted;
            _webViewCore.WebResourceRequested -= WebView_WebResourceRequested;
            _webViewCore = null;
        }
    }
}
