# Project Launcher

A .NET 10 WPF desktop launcher with an embedded WebView2 dashboard for project-specific application buttons and optional TeaBox playlists. The installed launcher keeps `projects.json`, `theme.json`, project JSON, and resource folders locally, then refreshes them as loose files from NAS. App-binary updates remain separate and do not contain project content.

For a quick end-user walkthrough, see [HOW_TO.md](HOW_TO.md).

## Requirements and entry point

The app runs on Windows x64 and requires the Microsoft Edge WebView2 Evergreen Runtime. Building from source requires the .NET 10 SDK. Published app versions are self-contained for `win-x64`; WebView2 remains a machine prerequisite.

For new deployments, the standalone installer is the user's first entry point. It installs the launcher to `D:\Launcher` by default, outside the current `D:\p4hur` Perforce workspace. It creates a Start Menu shortcut and lets you select an optional desktop shortcut during setup; installation does not require administrator privileges. The installed `LAUNCHER.exe` reads its adjacent `launcher.json`, updates the app from the configured feed, refreshes project files from the NAS, then launches the newest healthy app version from `%LOCALAPPDATA%\ProjectLauncher\deployments\<DeploymentId>`. App versions are staged and rolled back in that per-user cache. Do not run a versioned `Launcher.App.exe` directly, because that bypasses update checks.

The local launcher directory keeps the flat layout `LAUNCHER.exe`, `deps/`, `launcher.json`, `projects.json`, `theme.json`, `projects/`, `images/`, `scripts/`, and other project resource folders. At startup, the bootstrapper recursively scans the sibling NAS `Launcher\projects` tree, computes per-file SHA-256 hashes, and stages only changed or missing files before the app reads root `projects.json`. The local `.project-content-state.json` tracks managed files; stale files are removed only if previously synced, while user-created files are preserved. If NAS is unavailable or changes during a scan, the last-good local content remains. **Refresh** reloads local files; the next launcher start checks NAS again. During migration, keep the old NAS `content-manifest.json` for earlier bootstrapper installs; new versions ignore it. Remove it only after those installs are upgraded. Keep the install directory outside the Perforce workspace root.

The NAS layout is `Launcher\stable\latest.json` plus `Launcher\stable\packages\Launcher-<version>.zip` for app binaries, and `Launcher\projects\` for editable loose project content. There is no project-data ZIP or project manifest in the target design: the bootstrapper scans the loose tree and compares SHA-256 hashes directly. NAS access uses the user's Windows identity and the share's write ACLs remain the content trust boundary; hashes detect corruption but do not authenticate the publisher. If the app feed is offline, the last healthy cached app is used.

The release output no longer includes the legacy `perforce-launcher/` folder; it is built only as an intermediate installer payload. New deployments use the standalone installer and NAS project-content tree instead of submitting launcher/config copies to Perforce.

## Test mode

To inspect the published UI without starting configured applications or playlists, pass a temporary fixture index:

```bat
output\app\Launcher.App.exe --test-mode --config-index "C:\path\to\temporary\projects.json"
```

Test mode displays **TEST MODE** results for clicked actions and never starts them. Use a temporary fixture config for smoke checks, not a real project index.

## Build and package

Run `dotnet test Launcher.sln` to execute the .NET tests.

### App-only developer build

`build.bat` runs the complete release pipeline, including the app update bundle, legacy payload, and standalone installer. For an app-only developer build, run `build.ps1` directly; it publishes only `Launcher.App` to `output\app` and does not create an update feed.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Version 1.0.1
```

`-Version` defaults to `1.0.0`. A stable `major.minor.patch` version maps to `major.minor.patch.0` (for example, `1.0.1` becomes `1.0.1.0`). The package is self-contained for `win-x64`, excludes project configuration and Perforce files, and requires WebView2 Evergreen Runtime. Check it with `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tests\test-csharp-publish.ps1 -OutputPath .\output\app`.

### Standalone installer and NAS content

Release generation runs on Windows for WPF `win-x64` publishing. Building the installer also requires Inno Setup 6 (`ISCC.exe`); pass `-InstallerCompilerPath` if it is not on `PATH` or installed in its standard location.

Set one `major.minor.patch` value in tracked [`version.txt`](version.txt), then run `build.bat` or `build-release.bat`; both build the full release. Each batch wrapper clears the entire repository `output` folder first, so copy any earlier artifacts you need elsewhere before running it. The output mirrors the NAS `Launcher` root: copy `Setup.exe` and the `stable/` app feed folder there as-is:

```text
output/release-1.2.3/
  Setup.exe                         # standalone per-user installer
  stable/                           # app update feed channel (binaries only)
    latest.json
    packages/Launcher-1.2.3-win-x64.zip
```

The installer defaults to `D:\Launcher\`, outside the `D:\p4hur` Perforce workspace. It seeds the launcher runtime and current loose project files from NAS, and preserves `launcher.json`, local project content, and unrelated files during upgrades. Uninstall removes every file under the selected install folder, including `launcher.json`, NAS-synced content, state/staging files, and user-created content, then removes the empty folder; copy anything you want to keep first. Cleanup is confined to that folder: `%APPDATA%` TeaBox settings, the `%LOCALAPPDATA%` app-version cache, and Perforce workspaces outside it remain untouched. Junctions and symlinks are removed without following their targets; if the install path is unsafe or a file is locked, cleanup stops and reports the remaining install folder. The installer does not submit or sync files in Perforce.

Project content is edited directly under `Launcher\projects\` on NAS. The folder contains root `projects.json`, optional `theme.json`, `projects\`, `images\`, `scripts\`, and other resource folders. New bootstrapper versions scan this loose tree at startup, compare file hashes, and sync changed files without a NAS manifest. Their local `.project-content-state.json` tracks ownership, so stale synced files can be removed without deleting user-created files.

During migration only, older installed bootstrappers still require `content-manifest.json`. Keep it current until those installations are upgraded; then remove it from NAS. The legacy command for maintaining that file is:

```powershell
dotnet run --project .\src\Launcher.Release\Launcher.Release.csproj -- manifest-project-content --content-directory "\\server\share\Launcher\projects"
```

The app feed (`stable/`) and the installer's seed feed each contain only `stable/latest.json` and the immutable app ZIP; project files are loose NAS files, not part of either feed. No `.sig` file or `.test-key-only` marker is generated. The app schema-v2 `latest.json` contains these fields:

- `SchemaVersion`: integer `2`.
- `Channel`: feed channel, normally `stable`.
- `Version`: release version.
- `RuntimeIdentifier`: `win-x64`.
- `PackagePath`: package path relative to the channel directory, for example `packages/Launcher-1.2.3-win-x64.zip`.
- `PackageBytes`: package size in bytes.
- `PackageSha256`: hexadecimal SHA-256 of the package.

**Trust boundary:** SHA-256 verifies app packages against `latest.json` and compares local project files with the loose NAS files; it does not authenticate the publisher/editor. The trust model relies on HTTPS for Artifactory app feeds, Windows identity authentication for NAS, and restricted NAS write ACLs.

#### App update feed and legacy migration

For a new standalone deployment, set `UpdateFeedBase` to the `Launcher` NAS root. The bootstrapper reads `Launcher\stable\latest.json` for app binaries and scans the sibling `Launcher\projects` tree directly for project content. Project-content auto-update currently requires a NAS/FileShare app update source; Artifactory remains available for app-only deployments.

Release builds no longer emit `perforce-launcher/`; users still on the legacy Perforce entry point keep their existing copy until migrated. New users install `Setup.exe` to `D:\Launcher`, outside the Perforce workspace; do not submit new project-content snapshots or the standalone install into Perforce. Retire `D:\p4hur\Launcher` from the Perforce view after migration. Keep the selected project workspace root separate from, and non-overlapping with, the Launcher installation.

`launcher.json` still selects the app feed and local `ConfigIndex`. Set `-DeploymentId` to a stable ID for each installation; it scopes the per-user app cache. New standalone installs keep `projects.json` at the install root.

`UpdateFeedBase` is the **repository/share root before the app channel folder**. For a standalone NAS install, use the `Launcher` share root such as `\\server\share\Launcher`. The app updater reads `stable\latest.json`; the new project updater scans the sibling `projects` folder directly. Older bootstrappers still need the legacy content manifest until upgraded. NAS access uses the user's Windows identity. Artifactory app feeds still use an HTTPS generic-repository base URL without `/stable`, credentials, query, or fragment, but loose project-content auto-update is currently NAS/FileShare only.

For release configuration, copy `scripts/release.defaults.example.json` to the Git-ignored `scripts/release.defaults.json` and configure `UpdateSource` and optional `Publish`. `UpdateSource` must use the NAS/FileShare feed root for standalone project-content updates. `build-release.bat` reads `version.txt`, clears the entire repository `output` folder, and creates the app feed, legacy payload, and Inno Setup installer under `output\release-<version>`. Direct `scripts/build-release.ps1` invocation does not clear output and rejects a nonempty target. Neither path publishes the app feed unless `-Publish` is specified. `-DeploymentId` defaults to `project-launcher`; use a distinct stable ID for each deployment.

Publishing is opt-in. Add `-Publish` to publish only the app feed (`stable/`) to the configured NAS/Artifactory target, or supply both `-Provider` and `-Destination` to override it. The publisher writes the versioned package first and `stable/latest.json` last; a rejected package upload stops publication before the manifest is sent. The NAS FileShare publisher rejects an existing package path. Artifactory's generic-repository publisher uses HTTP PUT and cannot independently guarantee create-only package writes ([Deploy Artifact API](https://docs.jfrog.com/artifactory/reference/deployArtifact)). Before publishing to production Artifactory, configure and verify repository permissions: grant release maintainers `Deploy/Cache` on `stable/packages/**` but withhold `Delete/Overwrite` there, and use a separate narrowly scoped permission target for `stable/latest.json` that allows overwrite. Ensure no broader target grants those maintainers overwrite access to package paths. See [JFrog permission documentation](https://docs.jfrog.com/administration/docs/permissions). This is a deployment prerequisite; it does not assert that any live repository is configured. The batch tool never submits files to Perforce; new deployments use the standalone installer and NAS content tree.

## 1. Fill in `projects.json`

`projects.json` is the master index. It selects the default project and points to each project's JSON file. `Config` paths are relative to the folder containing `projects.json`:

```json
{
  "DefaultProject": "hurricane",
  "Theme": "dark",
  "Projects": [
    {
      "Id": "hurricane",
      "Config": "projects/hurricane.json"
    },
    {
      "Id": "sandstorm",
      "Config": "projects/sandstorm.json"
    }
  ]
}
```

Master fields:

- `DefaultProject` (required): the `Id` of the project selected when the page opens.
- `Projects` (required, nonempty array): the projects available in the selector.
- `Projects[].Id` (required): a stable, unique identifier. Use the same value for `DefaultProject` when selecting it as the default.
- `Projects[].Config` (required): path to that project's JSON file, relative to `projects.json`.
- `Theme` (optional): initial launcher theme, either `"dark"` (default) or `"light"`. The theme button switches between modes and remembers the choice in that browser; its saved choice takes precedence over this default.

### Edit theme colors

`theme.json` sits beside `projects.json` and defines the dark and light palettes. Edit known token values to customize the page; values may be CSS colors or paint values such as gradients and shadows. Omitted tokens keep the built-in CSS value.

```json
{
  "dark": {
    "ink": "#f3f4f1",
    "canvas": "#090b10",
    "xbox-green": "#9bf00b"
  },
  "light": {
    "ink": "#1d252b",
    "canvas": "#f4f6f8",
    "xbox-green": "#107c10"
  }
}
```

Token names correspond to the CSS variables in `src/Launcher.App/wwwroot/index.html` without the leading `--`. Supported names are `ink`, `muted`, `canvas`, `panel`, `tile`, `rule`, `xbox-green`, `xbox-glow`, `error`, `success`, `page-background`, `backdrop-scrim`, `brand-ink`, `badge-background`, `workspace-background`, `workspace-shadow`, `field-background`, `tile-background`, `tile-shadow`, `tile-hover-background`, `tile-hover-border`, `tile-hover-shadow`, `art-border`, `index-border`, `index-background`, `empty-background`, `empty-border`, `dialog-background`, `dialog-shadow`, `dialog-scrim`, `close-background`, and `footer-ink`. Each palette must include at least one known token. If `theme.json` is missing, malformed, or contains an unknown token, the launcher keeps its built-in palettes. Click **Refresh** after editing the file.

To add a project, create its per-project JSON file, then add an `{ "Id", "Config" }` entry to `Projects`. Use a different ID for each project. If a project JSON is missing or invalid, the launcher shows an error for that project while leaving the other projects available.

## 2. Fill in each project JSON

The project JSON contains that project's name and root, custom application buttons, optional TeaBox playlist discovery, and artwork. Filesystem paths in this file are relative to the directory containing this project JSON; artwork fields may also use absolute HTTP(S) URLs.

Example `projects/hurricane.json`:

```json
{
  "Name": "Hurricane",
  "Root": "../../project/Hurricane",
  "BackgroundImage": "../../project/Hurricane/Data/Images/Hurricane.png",
  "Buttons": [
    {
      "Id": "open-editor",
      "Label": "Open Editor",
      "Category": "Development",
      "Executable": "{ProjectRoot}/Tools/Editor.exe",
      "Icon": "../../project/Hurricane/Data/Images/Editor.png",
      "Arguments": [
        "--project",
        "{ProjectRoot}/Hurricane.uproject"
      ],
      "WorkingDirectory": "{ProjectRoot}"
    }
  ],
  "TeaBox": {
    "Executable": "../../project/Hurricane/Tools/Teabox/TeaBox.com",
    "PlaylistDirectory": "../../project/Hurricane/Tools/Teabox/Playlists/Hurricane",
    "PlaylistPrefix": "Shared- "
  },
  "PlaylistImages": {
    "0 - Setup": "../../project/Hurricane/Data/Images/setup.png"
  }
}
```

A hosted image can be used in any artwork field, for example `"BackgroundImage": "https://example.com/background.png?width=1200"`. Query strings are preserved.

Required project fields:

- `Name` (string): project name shown in the selector.
- `Root` (path): project or workspace root. It is also the default working directory for application buttons.

Optional project fields:

- `PerforceStream` (string): optional full Perforce stream path, such as `//depot/Hurricane/main`. When present, saving the project's TeaBox settings provisions a missing stream workspace.
- `PerforceServer` (string): optional first-use server default. A matching saved TeaBox connection is still preferred; this field does not contain credentials.
- `PerforceUserName` (string): optional first-use Perforce user default. The literal token `{WindowsUser}` resolves to the current Windows user name; it does not read or store the Windows sign-in password.
- `PerforceWorkspaceRoot` (path template): optional suggested local client `Root:` for a new classic client. `{Workspace}` expands to the proposed client name. Use a unique subfolder under `D:\p4ws`; this is separate from project `Root`, which points inside the client workspace.
- `PerforceView` (string): optional classic client View, with one mapping per line. The `{Workspace}` token is replaced by the workspace name. Workspace Setup applies this View when it creates a classic client; the live client spec remains authoritative after creation/import.
- `Buttons` (array): application buttons shown in the dashboard. Omit it or use `[]` if there are no custom buttons.
- `TeaBox` (object): enables automatic discovery of TeaBox playlists. Omit it for a custom-button-only project.
- `BackgroundImage` (path or HTTP(S) URL): image used as the project's background.
- `PlaylistImages` (object): maps exact playlist basenames, without `.playlist`, to tile-image paths or HTTP(S) URLs. This is a project-level field beside `Buttons` and `TeaBox`.

### Application button fields

Each object in `Buttons` has:

- `Id` (required string): unique within that project's button list and used to identify the action.
- `Label` (required string): text shown on the button.
- `Category` (optional string): section title for the button. Buttons with the same category are grouped together; missing or blank values use `Applications`.
- `Executable` (required path): the local executable to start.
- `Arguments` (optional array of strings): command-line arguments in order. Use `[]` or omit this field for no arguments.
- `WorkingDirectory` (optional path): directory to use when starting the executable. If omitted, `Root` is used.
- `Icon` (optional path or HTTP(S) URL): image shown on that application tile instead of the `APP` fallback. Set one `Icon` value inside each `Buttons` entry that should have artwork.

`Executable` and `WorkingDirectory` may be absolute paths. Relative executable, working-directory, and local artwork paths resolve from the project JSON. Artwork URLs must be absolute HTTP(S) URLs. The launcher starts configured executables directly, without running arbitrary shell commands. Application buttons return as soon as the process starts; they do not wait for it to exit.

### Dashboard operation log

The fixed **Operation log** bar opens a scrollable history of the latest 100 dashboard action launches for the current Launcher session. Dashboard actions can run in parallel, and each action result appears in its own short-lived notice. Each operation can show standard output and error live in its entry. TeaBox playlists stream output until they exit; detached application actions return as soon as the process starts while Launcher monitors that process's output in the background. Each stream is capped at 32,768 characters, and credential-labeled lines are redacted. Applications that write only to their own files or UI may have no console output. The history is memory-only and is cleared when Launcher exits; Clear removes completed entries with inactive output while retaining running entries and entries with active output monitors. Command arguments and Perforce login output are not added to the log.

### Path placeholders

In `Root`, artwork paths, `TeaBox` paths, an application's `Executable`, each `Arguments` entry, and `WorkingDirectory`, you may use:

- `{ProjectRoot}` — the resolved `Root` path.
- `{ProjectConfigDirectory}` — the directory containing the per-project JSON.
- `{WorkspaceRoot}` — the user-selected local Perforce workspace root. Use it for game files and tools that live in the workspace rather than beside the Launcher config.

Use `{WorkspaceRoot}` for game files and tools that sync through Perforce; use ordinary relative paths for assets beside the Launcher content tree. For example, `"{WorkspaceRoot}/Tools/Editor.exe"` remains correct when users choose different workspace roots. Placeholders are replaced before the program starts. Arguments are an array so spaces and quotes can be passed as part of an individual argument.

### Optional TeaBox settings

When `TeaBox` is present, all of these fields are required:

- `Executable`: path to that project's `TeaBox.com`.
- `PlaylistDirectory`: directory containing `.playlist` files.
- `PlaylistPrefix`: text prepended to a playlist basename for TeaBox's `RunPlaylist -playlist` value. It may be an empty string.

The launcher finds `.playlist` files in that directory and creates one button per file. The filename without `.playlist` is the button label. For example, `0 - Setup.playlist` with prefix `Shared- ` runs the TeaBox playlist `Shared- 0 - Setup`. Application buttons and discovered playlist buttons can coexist in the same project. Application buttons appear in category sections in the order each category first appears in `Buttons`; TeaBox playlists appear together in a separate **TeaBox playlists** section.

`PlaylistImages` is outside the `TeaBox` object. Its keys must exactly match playlist basenames, such as `"0 - Setup"`. Each configured image replaces the playlist number on that tile; if the image is missing, the number remains.

### Configure native TeaBox settings

For a project with a configured TeaBox executable path, select it and use the gear button beside the project selector to open its TeaBox settings dialog. A `{WorkspaceRoot}` path is valid before the workspace or TeaBox executable exists, so users can configure first-use settings before syncing. The dialog edits TeaBox's native settings; it does not start TeaBox or assume every project uses the same TeaBox installation directory.

The launcher reads and updates two native stores:

- The current user's branch settings at `%APPDATA%\Ubisoft\TeaBox\Branches.xml`.
- The selected project's options at `.teabox\DeployConfig\TeaBoxProperties.xml`, resolved from the directory containing that project's configured TeaBox executable. This location is derived from each project's configured executable, not from a launcher-wide or shared TeaBox install path.

The dialog combines the Perforce server, user, workspace, workspace root, and View from both stores. Perforce values are collapsed by default and shown as static, non-editable outputs; they are not focusable controls, though their text can be selected for copying. **Perforce Setup** remains visible. If both stores have different values for one of those fields, choose the branch value, project-options value, or enter a custom value. Every conflict must be resolved before saving. Missing stores or project entries are created on the first save. Project folder name and engine folder are stored in the project options file. Save is enabled only when required values are filled in, the engine-folder role and password action are selected, and every displayed conflict is resolved; **Cancel** closes the dialog without saving.

Use **Workspace setup in Perforce** for automatic classic-client creation and validated Import; P4V remains available for Edit. The default classic-client project automatically opens Workspace Setup after the dashboard loads when it has neither a matching saved `Branches.xml` profile nor a configured workspace and has no unresolved Perforce conflicts; closing before Import saves nothing, so it can prompt again next launch. The window lists saved connections from `Branches.xml`; when none exist, it shows first-use Server/User fields prefilled from resolved TeaBox settings or project defaults, plus a blank masked Perforce Password field. The **User** field can override a Windows-derived first-use user or the selected saved-profile user for the current Workspace Setup session. When a saved profile is selected, its server remains selected, and P4V receives `-p <server> -u <user>`. This saved-profile override is distinct from the existing no-profile first-use defaults and Create flow. A protected Perforce password is reused only when it matches the exact server/user identity; otherwise, enter the password for that identity in the masked field. Workspace Setup never auto-connects. Press **Connect** for the exact active server/user identity before discovery or creation; a matching protected password is reused only after that explicit action, and a valid CLI ticket is also accepted. The Connect button remains visible for saved and first-use profiles, and Create stays disabled until Connect succeeds. If neither a matching password nor valid ticket works, Connect prompts for a Perforce password; Windows sign-in credentials are never read or used. Windows sign-in credentials are never read or used. Conflicting or unreadable protected passwords must be resolved in **Project settings**. Only a validated explicit **Import** persists the identity in TeaBox's native stores; first-use values and any session user override are discarded if the window closes before Import. The window lists only clients owned by the selected user whose Host is blank/current and whose Root exists locally. It defaults to this project's saved workspace when that client is locally usable; otherwise it selects a sole local client or lets you choose/create. Returning from P4V or changing the connection refreshes the list automatically. Create uses the exact suggested `<WindowsUser>_<ProjectName>` name. It reuses only a matching client; if that name is occupied by a mismatched spec, it fails rather than choosing an alternate name. The final pre-submit check narrows but cannot eliminate a race because `p4 client -i` can create or edit a client. It applies `PerforceWorkspaceRoot` and `PerforceView` through `p4 client -o` / `p4 client -i`, auto-creates only after explicit Connect and successful discovery finds no locally usable workspace, and selects the result for this session. It does not sync files or save TeaBox settings before explicit Import. Edit revalidates the selected live spec, switches to that client in P4V, and opens its editor only if P4V can use it on this computer; a Host/Root mismatch is reported without changing the spec. The installed `p4v.exe` accepts `-c` and opens with that workspace active, but ignores `P4CLIENT`. Dashboard **Open P4V** passes server, user and the saved workspace (`-p -u -c`), then falls back to selecting the workspace through P4V only if the window title does not match. It reuses a single matching P4V window and does not read passwords or write TeaBox settings. If P4V rejects the saved client because its Host or Root is not usable on this computer, Launcher reports the incompatibility and does not change the client spec. The action follows the last selected connection for the current launcher session; it does not write TeaBox settings until Import. Launcher creates new clients through the validated CLI flow and uses P4V only to edit existing clients; Import reads the live spec and saves the identity in TeaBox. Import updates TeaBox server, user, client, and root in both native stores, records the View locally, and preserves an existing protected password; a newly entered password is protected before Import writes it. The Project Workspace area also shows the latest submitted CL in the saved client's have list; it refreshes on project selection and launcher focus, and shows `None` when no result is available.

Choose an engine-folder role. **Programmer** uses `src\Engine`; **Non-programmer** uses `Engine`. **Custom** lets you enter another engine folder. If no role is saved yet, select a role before saving.

Passwords are never stored in launcher JSON. A saved password is protected with Windows DPAPI for the current Windows user and written to TeaBox's two native settings stores. Perforce login and workspace provisioning still use that saved password, so the password resolver remains available; you do not need to re-enter it for normal login. Its controls are collapsed by default and open when credentials need resolution. The dialog displays only a masked saved-password status and never fills the password back into the form. Keep the current password, choose which store's password to keep if the two differ, or explicitly replace it by entering it again.

### Perforce login and first-use workspace setup

The launcher locates `p4.exe` on `PATH` or in standard Perforce install folders. Workspace Setup checks for both `p4.exe` and P4V; if either is missing, it asks before downloading the latest x64 P4V package. The installer runs in progress-only mode with visible installer progress; Workspace Setup also shows download percentage and verification/install status. The download comes from Perforce's official file host, uses the current WinGet package metadata and SHA-256, and must pass Perforce Authenticode signature validation before it runs. The machine-wide install may require Windows administrator approval (UAC); WinGet itself does not need to be installed. If Perforce exits without creating the expected tools, the failure message provides a diagnostic log path under `%ProgramData%\ProjectLauncher\PerforceInstallerLogs`. No TeaBox executable is required to create the workspace. With a saved Branches.xml profile, Launcher reuses the project's matching protected credentials; when no profile exists, Workspace Setup uses project Server/User defaults in a temporary native session and reuses a matching protected Perforce password without display. Workspace creation and discovery require successful Perforce access for the exact active server/user identity (matching protected or masked credentials, or a valid CLI ticket); otherwise Connect is required. The Windows sign-in password is never used. The temporary connection is not saved until Import; conflicting or unreadable protected passwords must be resolved in Project settings. `p4 login` receives the password through standard input and leaves ticket handling to the CLI. Login failures do not block project selection.

For classic clients, Workspace Setup automatically creates a client after successful discovery finds no locally usable workspace, and selects it for the current session. Creation uses the project's `PerforceWorkspaceRoot` and `PerforceView`; new client names are exactly `<WindowsUser>_<ProjectName>`. If that name is occupied by a mismatched spec, Launcher fails instead of adding a suffix. You can edit the session-only new-workspace root before Connect/Create; Launcher uses that path as-is, creates missing folders, and does not save the override to project JSON or TeaBox settings. Creation requires authenticated Perforce access and does not sync files or save TeaBox settings. You can also create a workspace manually from Workspace Setup. Its editable **Workspace root** field appears after **Perforce connection** and before **Available workspaces**, starts with the `PerforceWorkspaceRoot` suggestion, and applies only to the current setup session. **Create workspace** stays disabled until **Connect** succeeds. Launcher uses the field for the new client's local root and creates missing folders without saving the override to project JSON or TeaBox settings. Use P4V only to edit an existing client. Explicit Import revalidates the live spec and is the only Workspace Setup action that saves connection settings; the View is retained in the local retry marker, not TeaBox XML. The existing TeaBox Save provisioning path remains available for projects configured with `PerforceStream` or a default `PerforceView`.

Initial setup performs one non-force sync only when the configured project root lacks a top-level `.uproject` and no completed setup marker exists. A Pending setup always retries, even if a partial sync created files; completed workspaces are not resynced. Workspace roots must not overlap the selected Launcher installation directory. During the initial sync, Workspace Setup shows an indeterminate progress bar with “The first sync may take a while...”; the window remains responsive, and the bar clears when sync completes, fails, or is canceled. If initial sync fails, the imported settings remain saved and workspace setup can be retried. The `p4` password is reloaded from protected native settings and supplied only to `p4 login` through standard input; it is never passed as a command-line argument or included in status/response text. The input encoding follows `P4CHARSET`: UTF-8 when it starts with `utf8`, otherwise the Windows ANSI code page.

## Artwork and path rules

Local project-file paths—including `Root`, `BackgroundImage`, `PlaylistImages` values, `TeaBox` paths, `Buttons[].Executable`, `Buttons[].WorkingDirectory`, and `Buttons[].Icon`—normally resolve relative to that project's JSON. `{WorkspaceRoot}` paths instead resolve from the user's saved Perforce workspace root, allowing NAS project JSON to live under `D:\Launcher\projects` while game files remain under a separate workspace such as `D:\p4hur`. The master `Config` path alone resolves relative to `projects.json`. Image URLs must be absolute HTTP(S) URLs and are used as-is, including their query strings.

BMP, PNG, JPG/JPEG, and WebP files are supported for local backgrounds, playlist tiles, and application icons. Local images are served only from explicitly configured paths through the launcher. HTTP(S) artwork URLs load directly in the browser; the launcher does not proxy or cache them. Remote image hosts must be reachable from the browser, and inaccessible or non-image URLs use the existing background or tile fallback.

Project files are trusted local configuration. Add a button only when you intend its executable to run after a user clicks it. The browser submits only project and action IDs; it cannot supply executable paths or arguments, and the launcher never starts an action when the page loads.
