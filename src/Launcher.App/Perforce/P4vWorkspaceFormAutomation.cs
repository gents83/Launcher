using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Launcher.App.Perforce;

public sealed class P4vWorkspaceFormAutomation : IP4vWorkspaceFormAutomation
{
    private static readonly TimeSpan UiTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    public Task OpenWorkspaceFormAsync(
        P4vWorkspaceFormRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var automationThread = new Thread(() =>
        {
            try
            {
                OpenWorkspaceForm(request, cancellationToken);
                completion.TrySetResult();
            }
            catch (OperationCanceledException exception)
            {
                completion.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "P4V workspace form automation"
        };
        automationThread.SetApartmentState(ApartmentState.STA);
        automationThread.Start();
        return completion.Task;
    }

    private static void OpenWorkspaceForm(
        P4vWorkspaceFormRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var processIds = GetP4vProcessIds(request);
            var mainWindow = WaitForP4vMainWindow(request, processIds, cancellationToken);
            if (request.Action == P4vWorkspaceFormAction.Create)
            {
                OpenNewWorkspaceForm(mainWindow, processIds, request, cancellationToken);
                return;
            }

            OpenExistingWorkspaceForm(mainWindow, processIds, request, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (P4vWorkspaceFormAutomationException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new P4vWorkspaceFormAutomationException(
                "P4V opened, but its workspace form could not be opened safely. Use the Connection menu in P4V.");
        }
    }

    private static void OpenNewWorkspaceForm(
        AutomationElement mainWindow,
        IReadOnlyCollection<int> processIds,
        P4vWorkspaceFormRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.WorkspaceRoot))
        {
            throw new P4vWorkspaceFormAutomationException(
                "P4V opened, but no safe workspace root suggestion is available.");
        }

        InvokeConnectionCommand(mainWindow, "New Workspace...", cancellationToken);
        var formProcessIds = GetP4vProcessIds(request);
        var form = WaitForWindow(
            formProcessIds,
            window => window.Current.Name.StartsWith("Workspace: New", StringComparison.OrdinalIgnoreCase),
            "P4V opened, but its New Workspace form did not appear.",
            cancellationToken);

        SetEditValue(form, "Workspace name:", request.WorkspaceName);
        SetEditValue(form, "Workspace root:", request.WorkspaceRoot);
    }

    private static void OpenExistingWorkspaceForm(
        AutomationElement mainWindow,
        IReadOnlyCollection<int> processIds,
        P4vWorkspaceFormRequest request,
        CancellationToken cancellationToken)
    {
        processIds = processIds
            .Concat(GetP4vProcessIds(request))
            .Distinct()
            .ToArray();
        var workspaceIsActive = IsWorkspaceActive(mainWindow, request.WorkspaceName);
        if (ShouldSelectWorkspace(request.Action, workspaceIsActive))
        {
            InvokeConnectionCommand(mainWindow, "Switch to Workspace...", cancellationToken);
            processIds = processIds
                .Concat(GetP4vProcessIds(request))
                .Distinct()
                .ToArray();
            var switchDialog = WaitForWorkspaceSelectorOrActive(request, processIds, cancellationToken);
            if (switchDialog is null)
            {
                mainWindow = WaitForP4vMainWindow(request, processIds, cancellationToken);
            }
            else
            {
                ShowAllWorkspaceCandidates(switchDialog);

                var target = WaitForDescendant(
                    switchDialog,
                    element => element.Current.ControlType == ControlType.TreeItem
                        && string.Equals(element.Current.Name, request.WorkspaceName, StringComparison.OrdinalIgnoreCase),
                    "The selected workspace is not available in P4V's workspace list. Check its Host and Root.",
                    cancellationToken,
                    UiTimeout);
                SelectTreeItem(target);
                var acceptSwitch = FindDescendant(
                    switchDialog,
                    element => element.Current.ControlType == ControlType.Button
                        && string.Equals(element.Current.Name, "OK", StringComparison.OrdinalIgnoreCase));
                if (acceptSwitch is null)
                {
                    throw new P4vWorkspaceFormAutomationException(
                        "P4V's workspace selection could not be confirmed.");
                }

                Invoke(acceptSwitch, "P4V's workspace selection could not be confirmed.");

                WaitForWorkspaceSwitch(processIds, request, cancellationToken);
                mainWindow = WaitForP4vMainWindow(request, processIds, cancellationToken);
            }
        }

        else if (request.Action == P4vWorkspaceFormAction.Switch)
        {
            mainWindow.SetFocus();
        }

        if (!OpenEditWorkspaceIfRequested(request.Action, () =>
                InvokeConnectionCommand(mainWindow, "Edit Current Workspace...", cancellationToken)))
        {
            return;
        }
        var editProcessIds = GetP4vProcessIds(request);
        var editWindow = WaitForEditWorkspaceWindow(
            request,
            editProcessIds,
            cancellationToken);
        var workspaceNameField = FindDescendant(
            editWindow,
            element => element.Current.ControlType == ControlType.Edit
                && string.Equals(element.Current.Name, "Workspace name:", StringComparison.OrdinalIgnoreCase));
        if (workspaceNameField is null
            || !string.Equals(ReadValue(workspaceNameField), request.WorkspaceName, StringComparison.OrdinalIgnoreCase))
        {
            throw new P4vWorkspaceFormAutomationException(
                "P4V did not open the selected workspace's edit form. No client spec was changed.");
        }
    }

    internal static bool OpenEditWorkspaceIfRequested(
        P4vWorkspaceFormAction action,
        Action openEditCommand)
    {
        ArgumentNullException.ThrowIfNull(openEditCommand);
        if (action == P4vWorkspaceFormAction.Switch)
            return false;
        if (action != P4vWorkspaceFormAction.Edit)
            throw new ArgumentOutOfRangeException(nameof(action), action, "Only Edit and Switch actions can open an existing workspace.");

        openEditCommand();
        return true;
    }

    internal static bool ShouldSelectWorkspace(
        P4vWorkspaceFormAction action,
        bool activeWorkspaceMatches) =>
        action switch
        {
            P4vWorkspaceFormAction.Switch => !activeWorkspaceMatches,
            P4vWorkspaceFormAction.Edit => !activeWorkspaceMatches,
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Only Edit and Switch actions can open an existing workspace.")
        };

    internal static bool IsWorkspaceSwitchComplete(bool selectorOpen, bool targetWorkspaceActive) =>
        !selectorOpen && targetWorkspaceActive;

    private static void ShowAllWorkspaceCandidates(AutomationElement switchDialog)
    {
        var hostFilter = FindDescendant(
            switchDialog,
            element => element.Current.ControlType == ControlType.CheckBox
                && string.Equals(
                    element.Current.Name,
                    "Show only workspaces available for use on this computer",
                    StringComparison.OrdinalIgnoreCase));
        if (hostFilter is null)
            return;

        try
        {
            var toggle = (TogglePattern)hostFilter.GetCurrentPattern(TogglePattern.Pattern);
            if (toggle.Current.ToggleState == ToggleState.On)
            {
                toggle.Toggle();
                var refreshButton = FindDescendant(
                    switchDialog,
                    element => element.Current.ControlType == ControlType.Button
                        && element.Current.AutomationId.EndsWith("RefreshFilterButton", StringComparison.Ordinal));
                if (refreshButton is not null)
                    Invoke(refreshButton, "P4V could not refresh its workspace list.");
            }
        }
        catch (InvalidOperationException)
        {
            throw new P4vWorkspaceFormAutomationException(
                "P4V's workspace filter could not be adjusted. Select the workspace manually in P4V.");
        }
    }

    private static void SelectTreeItem(AutomationElement item)
    {
        try
        {
            var selection = (SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern);
            selection.Select();
            return;
        }
        catch (InvalidOperationException)
        {
            // Some P4V builds expose the client row without a SelectionItemPattern.
        }

        var bounds = item.Current.BoundingRectangle;
        if (item.Current.IsOffscreen || bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1)
        {
            throw new P4vWorkspaceFormAutomationException(
                "P4V's workspace row cannot be selected automatically. Select it manually, then retry Edit.");
        }

        var x = (int)Math.Round(bounds.X + bounds.Width / 2);
        var y = (int)Math.Round(bounds.Y + bounds.Height / 2);
        if (!NativeMethods.SetCursorPos(x, y))
        {
            throw new P4vWorkspaceFormAutomationException(
                "P4V's workspace row could not be focused. Select it manually, then retry Edit.");
        }

        NativeMethods.ClickLeft();
    }

    private static void WaitForWorkspaceSwitch(
        IReadOnlyCollection<int> processIds,
        P4vWorkspaceFormRequest request,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + UiTimeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfWorkspaceSwitchError(processIds);

            var selectorOpen = FindProcessWindow(
                processIds,
                window => string.Equals(
                        window.Current.Name,
                        "Select Workspace",
                        StringComparison.OrdinalIgnoreCase)
                    && !window.Current.IsOffscreen) is not null;
            var mainWindow = FindP4vMainWindow(request, processIds);
            var targetWorkspaceActive = mainWindow is not null
                && IsWorkspaceActive(mainWindow, request.WorkspaceName);
            if (IsWorkspaceSwitchComplete(selectorOpen, targetWorkspaceActive))
                return;

            Thread.Sleep(PollInterval);
        }

        throw new P4vWorkspaceFormAutomationException(
            "P4V did not switch to the selected workspace. Select it manually and retry Edit.");
    }

    private static void ThrowIfWorkspaceSwitchError(IReadOnlyCollection<int> processIds)
    {
        var switchError = FindProcessWindow(
            processIds,
            window => window.Current.Name.Contains("Workspace switch error", StringComparison.OrdinalIgnoreCase));
        if (switchError is null)
            return;

        bool hostRootIncompatible;
        AutomationElement? okButton;
        try
        {
            hostRootIncompatible = FindDescendant(
                switchError,
                element => element.Current.ControlType == ControlType.Text
                    && element.Current.Name.Contains("cannot be used on this computer", StringComparison.OrdinalIgnoreCase)) is not null;
            okButton = FindDescendant(
                switchError,
                element => element.Current.ControlType == ControlType.Button
                    && string.Equals(element.Current.Name, "OK", StringComparison.OrdinalIgnoreCase));
        }
        catch (ElementNotAvailableException)
        {
            throw new P4vWorkspaceFormAutomationException(
                ResolveWorkspaceSwitchErrorMessage(hostRootIncompatible: false));
        }

        if (okButton is not null)
            Invoke(okButton, "P4V's workspace error could not be dismissed.");

        throw new P4vWorkspaceFormAutomationException(
            ResolveWorkspaceSwitchErrorMessage(hostRootIncompatible));
    }

    internal static string ResolveWorkspaceSwitchErrorMessage(bool hostRootIncompatible) =>
        hostRootIncompatible
            ? "P4V cannot use this workspace on this computer because its Host or Root is incompatible. The client spec was not changed."
            : "P4V could not switch to the selected workspace. The client spec was not changed.";

    private static AutomationElement WaitForEditWorkspaceWindow(
        P4vWorkspaceFormRequest request,
        IReadOnlyCollection<int> processIds,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + UiTimeout;
        var detailEditInvoked = false;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentProcessIds = processIds
                .Concat(GetP4vProcessIds(request))
                .Distinct()
                .ToArray();
            foreach (var window in FindProcessWindows(currentProcessIds))
            {
                var nameField = FindDescendant(
                    window,
                    element => element.Current.ControlType == ControlType.Edit
                        && string.Equals(element.Current.Name, "Workspace name:", StringComparison.OrdinalIgnoreCase));
                if (nameField is not null
                    && string.Equals(ReadValue(nameField), request.WorkspaceName, StringComparison.OrdinalIgnoreCase))
                {
                    return window;
                }

                if (!detailEditInvoked
                    && window.Current.Name.StartsWith($"Workspace: {request.WorkspaceName}", StringComparison.OrdinalIgnoreCase))
                {
                    var editButton = FindDescendant(
                        window,
                        element => element.Current.ControlType == ControlType.Button
                            && string.Equals(element.Current.Name, "Edit", StringComparison.OrdinalIgnoreCase));
                    if (editButton is not null)
                    {
                        detailEditInvoked = true;
                        Invoke(editButton, "P4V's workspace editor could not be opened.");
                    }
                }
            }

            Thread.Sleep(PollInterval);
        }

        throw new P4vWorkspaceFormAutomationException(
            "P4V opened, but the selected workspace's edit form could not be found. No client spec was changed.");
    }

    private static void InvokeConnectionCommand(
        AutomationElement mainWindow,
        string commandName,
        CancellationToken cancellationToken)
    {
        mainWindow.SetFocus();
        var connectionMenu = WaitForDescendant(
            mainWindow,
            element => element.Current.ControlType == ControlType.MenuItem
                && string.Equals(element.Current.Name, "Connection", StringComparison.OrdinalIgnoreCase),
            "P4V's Connection menu was not found.",
            cancellationToken,
            TimeSpan.FromSeconds(3));
        try
        {
            var expand = (ExpandCollapsePattern)connectionMenu.GetCurrentPattern(ExpandCollapsePattern.Pattern);
            if (expand.Current.ExpandCollapseState == ExpandCollapseState.Collapsed)
                expand.Expand();
        }
        catch (InvalidOperationException)
        {
            // Some P4V versions expose the submenu without an expand pattern.
        }

        var command = WaitForDescendant(
            mainWindow,
            element => element.Current.ControlType == ControlType.MenuItem
                && string.Equals(element.Current.Name, commandName, StringComparison.OrdinalIgnoreCase),
            $"P4V's {commandName} command was not available.",
            cancellationToken,
            TimeSpan.FromSeconds(5));
        var allowDisabled = ShouldAllowDisabledConnectionCommand(commandName);
        try
        {
            Invoke(command, $"P4V's {commandName} command could not be invoked.", allowDisabled);
        }
        catch (ElementNotAvailableException) when (allowDisabled)
        {
            // P4V may replace the menu item as it switches directly to the target workspace.
        }
    }

    private static AutomationElement WaitForP4vMainWindow(
        P4vWorkspaceFormRequest request,
        IReadOnlyCollection<int> processIds,
        CancellationToken cancellationToken) =>
        WaitForElement(
            () => FindP4vMainWindow(request, processIds),
            "P4V's main window could not be located.",
            cancellationToken,
            UiTimeout);

    private static AutomationElement WaitForWindow(
        IReadOnlyCollection<int> processIds,
        Func<AutomationElement, bool> predicate,
        string safeMessage,
        CancellationToken cancellationToken) =>
        WaitForElement(
            () => FindProcessWindow(processIds, predicate),
            safeMessage,
            cancellationToken,
            UiTimeout);

    private static AutomationElement? WaitForWorkspaceSelectorOrActive(
        P4vWorkspaceFormRequest request,
        IReadOnlyCollection<int> processIds,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + UiTimeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                ThrowIfWorkspaceSwitchError(processIds);
                var selector = FindProcessWindow(
                    processIds,
                    window => string.Equals(
                        window.Current.Name,
                        "Select Workspace",
                        StringComparison.OrdinalIgnoreCase));
                if (selector is not null)
                    return selector;

                var mainWindow = FindP4vMainWindow(request, processIds);
                var targetWorkspaceActive = mainWindow is not null
                    && IsWorkspaceActive(mainWindow, request.WorkspaceName);
                if (IsWorkspaceSwitchComplete(selectorOpen: false, targetWorkspaceActive))
                    return null;
            }
            catch (ElementNotAvailableException)
            {
                // P4V rebuilds its accessibility tree while applying workspace changes.
            }

            Thread.Sleep(PollInterval);
        }

        throw new P4vWorkspaceFormAutomationException(
            "P4V did not open its workspace selector or activate the saved workspace.");
    }

    private static AutomationElement WaitForDescendant(
        AutomationElement parent,
        Func<AutomationElement, bool> predicate,
        string safeMessage,
        CancellationToken cancellationToken,
        TimeSpan timeout) =>
        WaitForElement(() => FindDescendant(parent, predicate), safeMessage, cancellationToken, timeout);

    private static AutomationElement WaitForElement(
        Func<AutomationElement?> find,
        string safeMessage,
        CancellationToken cancellationToken,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var element = find();
                if (element is not null)
                    return element;
            }
            catch (ElementNotAvailableException)
            {
                // P4V may rebuild its accessibility tree while opening a dialog.
            }

            Thread.Sleep(PollInterval);
        }

        throw new P4vWorkspaceFormAutomationException(safeMessage);
    }

    private static int[] GetP4vProcessIds(P4vWorkspaceFormRequest request)
    {
        var processes = new List<(int ProcessId, string MainWindowTitle)>();
        foreach (var process in Process.GetProcessesByName("p4v"))
        {
            using (process)
            {
                try
                {
                    processes.Add((process.Id, process.MainWindowTitle));
                }
                catch (InvalidOperationException)
                {
                    // A P4V instance may close while the UI automation pass is starting.
                }
            }
        }

        return ResolveP4vProcessIds(
            request.ProcessId,
            request.PerforceServer,
            request.PerforceUserName,
            processes);
    }

    internal static int[] ResolveP4vProcessIds(
        int launchedProcessId,
        string server,
        string userName,
        IEnumerable<(int ProcessId, string MainWindowTitle)> p4vProcesses)
    {
        ArgumentNullException.ThrowIfNull(p4vProcesses);
        var processIds = new HashSet<int>();
        if (launchedProcessId > 0)
            processIds.Add(launchedProcessId);
        foreach (var process in p4vProcesses)
        {
            if (!string.IsNullOrWhiteSpace(process.MainWindowTitle)
                && process.MainWindowTitle.Contains(server, StringComparison.OrdinalIgnoreCase)
                && process.MainWindowTitle.Contains(userName, StringComparison.OrdinalIgnoreCase))
            {
                processIds.Add(process.ProcessId);
            }
        }

        return processIds.ToArray();
    }

    private static AutomationElement? FindP4vMainWindow(
        P4vWorkspaceFormRequest request,
        IReadOnlyCollection<int> processIds)
    {
        var currentProcessIds = processIds
            .Concat(GetP4vProcessIds(request))
            .Distinct()
            .ToArray();
        var candidates = FindProcessWindows(currentProcessIds)
            .Where(window => window.Current.ControlType == ControlType.Window
                && window.Current.Name.Contains("Perforce P4V", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return candidates.FirstOrDefault(window =>
                   (request.Action is P4vWorkspaceFormAction.Edit or P4vWorkspaceFormAction.Switch)
                   && IsWorkspaceActive(window, request.WorkspaceName))
               ?? candidates.FirstOrDefault(window => window.Current.ProcessId == request.ProcessId)
               ?? candidates.FirstOrDefault();
    }

    private static AutomationElement? FindProcessWindow(
        IReadOnlyCollection<int> processIds,
        Func<AutomationElement, bool> predicate) =>
        FindProcessWindows(processIds).FirstOrDefault(predicate);

    private static IEnumerable<AutomationElement> FindProcessWindows(IReadOnlyCollection<int> processIds)
    {
        var rootWindows = AutomationElement.RootElement.FindAll(
            TreeScope.Children,
            Condition.TrueCondition);
        var returned = new HashSet<string>(StringComparer.Ordinal);
        foreach (AutomationElement rootWindow in rootWindows)
        {
            if (processIds.Contains(rootWindow.Current.ProcessId)
                && rootWindow.Current.ControlType == ControlType.Window
                && returned.Add(string.Join(",", rootWindow.GetRuntimeId())))
            {
                yield return rootWindow;
            }

            var descendants = rootWindow.FindAll(TreeScope.Descendants, Condition.TrueCondition);
            foreach (AutomationElement descendant in descendants)
            {
                if (processIds.Contains(descendant.Current.ProcessId)
                    && descendant.Current.ControlType == ControlType.Window
                    && returned.Add(string.Join(",", descendant.GetRuntimeId())))
                {
                    yield return descendant;
                }
            }
        }
    }

    private static AutomationElement? FindDescendant(
        AutomationElement parent,
        Func<AutomationElement, bool> predicate)
    {
        var elements = parent.FindAll(TreeScope.Descendants, Condition.TrueCondition);
        foreach (AutomationElement element in elements)
        {
            if (predicate(element))
                return element;
        }

        return null;
    }

    private static bool IsWorkspaceActive(AutomationElement mainWindow, string workspaceName) =>
        IsWorkspaceActiveTitle(mainWindow.Current.Name, workspaceName);

    internal static bool IsWorkspaceActiveTitle(string title, string workspaceName)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(workspaceName))
            return false;

        if (title.StartsWith($"{workspaceName},", StringComparison.OrdinalIgnoreCase))
            return true;

        var workspaceTitlePrefix = $"Workspace: {workspaceName}";
        if (!title.StartsWith(workspaceTitlePrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        return title.Length == workspaceTitlePrefix.Length
            || char.IsWhiteSpace(title[workspaceTitlePrefix.Length])
            || title[workspaceTitlePrefix.Length] == ',';
    }

    private static void SetEditValue(AutomationElement form, string name, string value)
    {
        var edit = FindDescendant(form, element =>
            element.Current.ControlType == ControlType.Edit
            && string.Equals(element.Current.Name, name, StringComparison.OrdinalIgnoreCase));
        if (edit is null || !edit.Current.IsEnabled)
            throw new P4vWorkspaceFormAutomationException($"P4V's {name.TrimEnd(':')} field could not be filled.");

        try
        {
            var valuePattern = (ValuePattern)edit.GetCurrentPattern(ValuePattern.Pattern);
            valuePattern.SetValue(value);
            if (!string.Equals(valuePattern.Current.Value, value, StringComparison.Ordinal))
                throw new InvalidOperationException("P4V did not retain the suggested field value.");
        }
        catch (Exception exception) when (exception is InvalidOperationException or ElementNotAvailableException)
        {
            throw new P4vWorkspaceFormAutomationException(
                $"P4V's {name.TrimEnd(':')} field could not be filled.");
        }
    }

    private static string ReadValue(AutomationElement element)
    {
        try
        {
            return ((ValuePattern)element.GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
    }

    internal static bool ShouldAllowDisabledConnectionCommand(string commandName) =>
        string.Equals(commandName, "Switch to Workspace...", StringComparison.OrdinalIgnoreCase);

    private static void Invoke(
        AutomationElement element,
        string safeMessage,
        bool allowDisabled = false)
    {
        try
        {
            if (!allowDisabled && !element.Current.IsEnabled)
                throw new InvalidOperationException();
            ((InvokePattern)element.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }
        catch (InvalidOperationException)
        {
            throw new P4vWorkspaceFormAutomationException(safeMessage);
        }
    }

    private static void ClickTreeItem(AutomationElement item)
    {
        try
        {
            ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            return;
        }
        catch (InvalidOperationException)
        {
            // P4V's workspace selector tree does not expose SelectionItemPattern.
        }

        var bounds = item.Current.BoundingRectangle;
        if (item.Current.IsOffscreen || bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1)
            throw new P4vWorkspaceFormAutomationException("P4V's selected workspace row cannot be focused.");

        var x = (int)Math.Round(bounds.X + bounds.Width / 2);
        var y = (int)Math.Round(bounds.Y + bounds.Height / 2);
        if (!NativeMethods.SetCursorPos(x, y))
            throw new P4vWorkspaceFormAutomationException("P4V's selected workspace row cannot be focused.");
        NativeMethods.ClickLeft();
    }

    private static class NativeMethods
    {
        private const uint MouseLeftDown = 0x0002;
        private const uint MouseLeftUp = 0x0004;

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);

        internal static void ClickLeft()
        {
            mouse_event(MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
            mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
        }
    }
}
