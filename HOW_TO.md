# Change TeaBox settings

Do this when you need to update a project's TeaBox details.

## 1. Pick your project

Choose the project from **Project workspace**, then click the gear beside it. These changes apply only to that project. If the gear is unavailable, ask your support person to check that project's setup.

![Select a project and click its gear button.](docs/images/teabox-how-to/step-1-select-project.svg)

## 2. Check the details

Check the connection and project details. For a default classic project with no matching saved connection or configured workspace, **Workspace setup in Perforce** opens automatically after the dashboard loads if no conflicts remain; closing before Import saves nothing. Otherwise, open it manually. Choose a saved connection or first-use Server/User values; if no connection is listed, project `PerforceServer` and `PerforceUserName` defaults are used when present. The editable **User** field can override a Windows-derived first-use user or selected saved-profile user for this session; the saved server stays fixed. P4V receives `-p <server> -u <user>` when used to edit a client. Workspace Setup lists locally usable clients and can create one after successful discovery finds none, using the project's `PerforceWorkspaceRoot` and `PerforceView`. New client names use the exact suggested `<WindowsUser>_<ProjectName>` name; a mismatched existing spec causes a conflict rather than a suffixed name. Creation requires authenticated Perforce access but does not sync or save TeaBox settings. Connect, discovery, Import, and initial sync require matching protected or masked credentials or a valid CLI ticket. Only explicit **Import from Perforce** saves the identity; closing before Import discards session overrides. Never use the Windows sign-in password; Perforce passwords are not stored in JSON or logs. Resolve conflicting or unreadable passwords in **Project settings**. Pick an engine folder role; if choices appear under a box, choose the right value or select **Custom**.

![Review the connection, workspace, and project fields.](docs/images/teabox-how-to/step-2-review-settings.svg)

## 3. Check the password and save

If **Keep current password** is offered, leave it selected. If saved passwords differ, choose the one that matches your project. If a saved password cannot be read, enter a replacement. For classic clients, use Workspace setup and P4V as described above; manual Save can still provision a missing client from the configured default `PerforceView`. When `PerforceStream` is configured, Save provisions a missing stream client. Save or import runs one non-force initial sync only when the project root has no top-level `.uproject` and no completed marker exists. A matching but unsynced workspace gets one initial sync; pending setup can be retried, and completed workspaces are not resynced. Click **Cancel** to leave without saving.

![Review the password choice, scroll to the bottom, and click Save.](docs/images/teabox-how-to/step-3-password-save.svg)

## Add or change a project

This part edits project configuration, not the gear dialog. New installations read loose files from the NAS `Launcher\projects` folder and keep a local copy under `D:\Launcher`. Authorized config editors can change `projects.json`, project JSON, images, scripts, and other resource folders directly on NAS. New launcher versions compare file hashes at startup and download changed files; they do not need a NAS content manifest. Older installed launchers still need the legacy manifest until upgraded. Keep braces and commas valid; if unsure, ask your support person before changing a file.

To add a project, first create its own JSON file, for example `projects/sample.json`:

```json
{
  "Name": "Sample Project",
  "Root": "{WorkspaceRoot}/work/Sample",
  "PerforceServer": "p4.example:1666",
  "PerforceUserName": "{WindowsUser}",
  "PerforceWorkspaceRoot": "D:/p4ws/{Workspace}",
  "PerforceView": "//depot/sample/... //{Workspace}/...",
  "Buttons": []
}
```

`Root` points to the project's working folder inside a workspace. `PerforceServer` is the server default; a matching saved TeaBox connection is still preferred. `PerforceUserName` is the Perforce user default; the special `{WindowsUser}` token resolves to the current Windows user name, not its password. `PerforceWorkspaceRoot` is the client-root path template; `{Workspace}` expands to the client name. `PerforceView` defines the classic client mappings. New clients use the exact suggested `<WindowsUser>_<ProjectName>` name. Resolve an occupied-name conflict rather than choosing a suffixed name. After successful discovery finds no locally usable workspace, Workspace Setup creates one using these project defaults and selects it for the current session. Creation requires authenticated Perforce access, but does not sync files or save TeaBox settings; explicit Import remains separate. You can also create one manually from Workspace Setup. Use P4V only to edit an existing client, then import the validated live spec. Do not use the Windows sign-in password. These fields are in the loose project JSON synced from NAS. Then add this entry inside the existing `Projects` list in `projects.json`:

```json
{
  "Id": "sample",
  "Config": "projects/sample.json"
}
```

Give each project a different `Id`. `Config` is a path from `projects.json` to the project's JSON file. To select the project when the launcher opens, set `DefaultProject` to its `Id`. For stream workspaces, configure the exact `PerforceStream`; for classic clients, configure `PerforceWorkspaceRoot` and `PerforceView` to control automatic and manual creation.

To change an existing project's name, folder, or buttons, follow its `Config` path and edit that project's JSON file. A project's gear is available when its JSON has a TeaBox executable path configured; a `{WorkspaceRoot}` path works before the project has synced. In TeaBox settings, Perforce details are collapsed, display-only outputs; **Perforce Setup** remains visible. Open **Workspace setup in Perforce**. It defaults to the project's saved client when locally usable and lists only clients usable on this computer; otherwise choose a local client or create one. Returning from P4V or changing the saved connection refreshes the list. Choose **Import from Perforce** to persist the live server, user, client, root, and View in TeaBox's native stores. The dashboard **Open P4V** action follows the selected saved connection for the current launcher session, without saving settings before Import. The Project Workspace area shows the latest submitted CL in the saved client's have list, or `None` when unavailable. If `p4.exe` or P4V is missing, Workspace Setup offers to download and install the latest Perforce client in progress-only mode. It shows download progress and verification/install status; Windows may still ask for administrator approval. If installation does not create the Perforce tools, the error message includes a log path under `%ProgramData%\ProjectLauncher\PerforceInstallerLogs`. The project's `TeaBox.exe` need not be present yet, but its configured path is required; Workspace setup can use a saved connection or first-use server/user values. The View preview is read-only. Do not put passwords in JSON files.

After editing project files on NAS, restart the launcher so the bootstrapper scans and syncs changes. **Refresh** only reloads the current local files; it does not fetch from NAS.

![The project list points to a separate settings file for each project.](docs/images/teabox-how-to/step-4-project-files.svg)

## Add or change an application button

Buttons are also in the project's JSON file. Put each button inside that file's `Buttons` list. This example opens a program inside the project folder:

```json
{
  "Id": "open-tool",
  "Label": "Open Tool",
  "Category": "Tools",
  "Executable": "{ProjectRoot}/Tools/MyTool.exe",
  "Arguments": [],
  "WorkingDirectory": "{ProjectRoot}"
}
```

Use a new `Id` for each button. `Label` is the words on the tile. `Executable` is the program file to open; only use a program you trust. `Category` groups related tiles. `Arguments` are extra startup values; leave `[]` if none are needed. `WorkingDirectory` is where the program starts; if omitted, the project folder is used. `Icon` is an optional picture for the tile. Without a category, buttons appear under **Applications**.

Save the JSON file and click **Refresh**. The tile appears in the selected project's actions. Clicking it opens the configured program; refreshing or opening the launcher does not run it. To change a button, edit its values. To remove it, remove its whole object from the `Buttons` list, keeping the remaining commas correct.

![A project button becomes a tile; clicking the tile opens its program.](docs/images/teabox-how-to/step-5-button-flow.svg)

## TeaBox playlist buttons

Playlist tiles are made automatically. Put a `.playlist` file in the playlist folder already set for that project, then click **Refresh**. The filename (without `.playlist`) is the tile label; the project's configured prefix is added when it runs in TeaBox. Click its tile to run it. Do not add playlist tiles to the `Buttons` list.
