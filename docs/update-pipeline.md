# Standalone Launcher distribution and updates

New deployments use a per-user installer defaulting to `D:\Launcher\LAUNCHER.exe`, outside the `D:\p4hur` Perforce workspace. The adjacent `launcher.json` selects the app feed and local `projects.json`; the bootstrapper refreshes project content from the sibling NAS `Launcher\projects` tree before launching the latest healthy app version from the per-user cache. Existing Perforce installations remain supported during migration.

**Trust boundary:** App-feed SHA-256 checks package integrity against `latest.json`; the bootstrapper computes SHA-256 for loose NAS project files and compares them with local content. Hashes detect corruption or changes, not publisher identity. NAS Windows identity and narrowly scoped write ACLs remain the trust boundary; Artifactory app feeds use HTTPS and repository permissions.

## What goes where

### Local installer and NAS project content

A release build produces the installer, app feed, and legacy Perforce payload:

```text
output/release-<version>/
  Setup.exe  # per-user standalone installer
  update-bundle/                       # app binaries only
    stable/latest.json
    stable/packages/Launcher-<version>-win-x64.zip
  perforce-launcher/                   # legacy deployment only
    LAUNCHER.exe
    launcher.json
    deps/...
    seed-feed/stable/...

NAS/Launcher/
  stable/latest.json
  stable/packages/Launcher-<version>-win-x64.zip
  projects/projects.json
  projects/theme.json                  # optional
  projects/projects/...
  projects/images/...
  projects/scripts/...
  projects/<other-resource-folders>/...
```

The installer seeds the flat local layout at `D:\Launcher\` with the runtime and current loose NAS project files. It preserves the local descriptor, project content, and unrelated files on upgrades. Project content is not archived: editors work directly in `NAS/Launcher/projects/`; new bootstrappers scan and sync the loose tree without a NAS manifest. During migration, older bootstrapper installs still require the legacy manifest until upgraded.

Uninstall removes every file under the selected `{app}` directory, including the descriptor, NAS-synced files, content-state/staging files, and user-created files, then removes the empty install directory. The no-follow cleanup never traverses junctions or symlinks into their targets and never deletes outside `{app}`. `%APPDATA%` TeaBox settings, `%LOCALAPPDATA%` deployment caches, and Perforce workspaces outside `{app}` are not part of the install tree and remain untouched. If the install path is unsafe or a file is locked, uninstall reports the remaining directory instead of claiming cleanup completed.

The generated `launcher.json` is a non-secret deployment descriptor. It identifies the deployment, locates the master project index relative to the `Launcher` folder, and selects the update source:

```json
{
  "DeploymentId": "hurricane",
  "ConfigIndex": "projects.json",
  "UpdateSource": {
    "Provider": "FileShare",
    "FeedBase": "\\\\fileserver\\launcher-feed",
    "Channel": "stable"
  }
}
```

Use the same stable `DeploymentId` for releases of the same deployment. Use a different ID for separately configured deployments so their per-user caches and single-instance locks are isolated. `ConfigIndex` resolves from the `Launcher` folder; child project paths and optional `theme.json` follow the existing `projects.json` rules. Project JSON paths that use `{WorkspaceRoot}` resolve from the saved Perforce workspace root, while ordinary relative assets remain relative to the JSON file.

NAS owns the loose project-content tree. On each launcher start, new bootstrapper versions recursively scan it, compute per-file SHA-256 hashes, and stage only missing or changed files. `.project-content-state.json` remains local and records which files were managed; stale files are removed only when they were previously synced, while user-created files are preserved. **Refresh** reloads local files but does not contact NAS. Offline or invalid scans leave the last-good local files in place. During migration, older bootstrappers still use the legacy NAS manifest; remove it only after those installs are upgraded.

#### First-time Perforce workspace setup

Projects may declare a `PerforceStream` or a default classic `PerforceView`; the Hurricane default is `//rnd/proto/unreal/... //{Workspace}/...`. For P4V-driven classic setup, the dedicated Workspace Setup window lists saved server/user connections from TeaBox `Branches.xml` and queries workspaces from Perforce. Use **Open P4V** to create or edit a client and its mapping, then **Import from Perforce** to re-read its spec and overwrite TeaBox connection, client, root, and View values. Import preserves protected TeaBox passwords; it never sends a password to P4V or modifies the Perforce client spec. Opening and refreshing the setup window do not write settings.

After import, the existing guarded first-sync behavior applies: a non-force sync runs only when the configured project root lacks a top-level `.uproject` and no completed marker exists. Pending setups retry, completed workspaces are not resynced, and the workspace root must not overlap the Launcher installation directory. The manual TeaBox Save path remains available for existing stream/client provisioning configurations.

#### Legacy Perforce transition

Keep the old Perforce entry point available only during migration. New users install `Setup.exe` to `D:\Launcher`, outside the Perforce workspace; do not submit new project-content files or the standalone runtime to Perforce. Retire the legacy `D:\p4hur\Launcher` directory from the Perforce view after migration. Continue publishing app binaries to `Launcher\stable`; edit project files directly in `Launcher\projects` and regenerate the manifest after each approved content change.

### NAS or Artifactory: unsigned app-update feed

The generated `update-bundle` layout is:

```text
update-bundle/
  stable/
    latest.json
    packages/
      Launcher-<version>-win-x64.zip
```

The `perforce-launcher/seed-feed` uses the same app-package layout for legacy deployments. The standalone installer includes an app seed feed and loose NAS project files. No project-data ZIP, `.sig` file, or `.test-key-only` marker is used.

Each schema-v2 `latest.json` has these fields:

| Field | Meaning |
| --- | --- |
| `SchemaVersion` | Integer `2`. |
| `Channel` | Feed channel, `stable`. |
| `Version` | Release version. |
| `RuntimeIdentifier` | `win-x64`. |
| `PackagePath` | Path relative to the channel directory, e.g. `packages/Launcher-1.2.3-win-x64.zip`. |
| `PackageBytes` | Package size in bytes. |
| `PackageSha256` | 64-character hexadecimal SHA-256 of the package. |

The package is a self-contained `win-x64` app payload. It excludes project/theme JSON, Perforce metadata, and credentials. The launcher requires the Microsoft Edge WebView2 Evergreen Runtime; if WebView2 is missing, it reports the prerequisite and stops.

Copy the *contents* of `update-bundle` to the NAS feed root, or upload them to the Artifactory generic repository, preserving the `stable` directory. `UpdateFeedBase` is the repository/share root before the channel directory. For NAS, it is an absolute local path or UNC share root; access uses the user's Windows identity. For Artifactory, use an HTTPS generic-repository base URI without `/stable`, embedded credentials, query, or fragment. Users need read permission and an approved read token already provisioned in Windows Credential Manager. Release maintainers need write/deploy permission. Never place tokens in `launcher.json`, release defaults, or Perforce.

### Project-content scanning and local state

New bootstrappers enumerate the loose files under `Launcher\projects` directly. They validate safe relative paths, reject reparse points, require a valid root `projects.json`, and compute SHA-256 hashes for comparison. No `content-manifest.json` is required on NAS. The scan is staged and configuration-validated before local changes are applied; a scan that changes mid-sync leaves the last-good local tree intact.

The local `.project-content-state.json` stores the inventory of files previously synced. It authorizes cleanup only for files managed by an earlier successful sync; unrelated local files are preserved. During migration, older installed bootstrappers still need the root NAS `content-manifest.json`. Keep it until those installs have received the 1.0.15 Setup upgrade, then remove it from NAS.

## Runtime, offline fallback, and rollback

The installed `LAUNCHER.exe` is the supported entry point. Do not start a versioned `Launcher.App.exe` directly because that bypasses the app update check. The bootstrapper checks the app feed, synchronizes project content into the install root, and passes the local root `projects.json` path to the app.

If NAS is unavailable, the last good local project files remain in place. If the app feed is unavailable, the last healthy cached app is used; on a first launch without a cached app, the installer-provided seed feed is used. App updates stage under `%LOCALAPPDATA%\ProjectLauncher\deployments\<DeploymentId>`; candidates pass manifest, package, archive, and health checks before activation. The cache retains the active and previous healthy app versions.

## Build and publish a release

Release generation runs on Windows for WPF `win-x64` publishing and handle-bound configuration validation. Building the setup executable also requires Inno Setup 6 (`ISCC.exe`); pass `-InstallerCompilerPath` if it is not on `PATH` or in a standard install location.

Run from the repository root. Put one `major.minor.patch` version in tracked `version.txt`; an explicit `-Version` overrides it for a one-off build. `build-release.bat` clears the entire repository `output` tree, then creates the installer, app update bundle, and legacy Perforce payload in `output\release-<version>`. Copy any previous release artifacts you need elsewhere before running it. Direct `scripts/build-release.ps1` does not clear output and rejects a nonempty target. Set `UpdateSource.FeedBase` to the NAS `Launcher` root and `Channel` to `stable`; the standalone project updater scans the sibling `projects` folder directly.

For release defaults, copy `scripts/release.defaults.example.json` to the Git-ignored `scripts/release.defaults.json`. The only supported top-level sections are `UpdateSource` and `Publish`; configure the app feed and optional publish target. A configured publish target does not enable publishing. The defaults must not contain secrets.

New bootstrapper releases do not use or require a NAS project manifest. During migration only, older installed bootstrappers still require `content-manifest.json`; keep it current until those installations receive the 1.0.15 Setup upgrade. The legacy command below updates that compatibility file without uploading project content. After rollout, remove the NAS manifest and retire the command.

```powershell
dotnet run --project .\src\Launcher.Release\Launcher.Release.csproj -- manifest-project-content --content-directory "\\server\share\Launcher\projects"
```

`-DeploymentId` defaults to `project-launcher`; use a distinct stable ID for each separately configured deployment. `ConfigIndex` defaults to root `projects.json` in the standalone install. `-UpdateProvider`, `-UpdateFeedBase`, and `-UpdateChannel` can override the app feed for a one-off release.

App-feed publishing is opt-in. Add `-Publish` to publish the app-only `update-bundle` to NAS/Artifactory, or provide both `-Provider` and `-Destination` to override it. The immutable app package is written first and `stable/latest.json` last. Project content remains loose on NAS and is scanned directly by new bootstrappers; it is not archived or included in app-feed publication. Keep NAS project-folder write ACLs restricted. Artifactory app-package immutability still depends on repository permissions, not the publisher (see below).

### Artifactory package immutability

The Artifactory publisher uploads to a generic repository with HTTP PUT. The [Deploy Artifact API](https://docs.jfrog.com/artifactory/reference/deployArtifact) documents PUT and checksum headers but no create-only precondition, so the client cannot independently guarantee that a versioned package is not replaced. Before enabling production publishing, configure and verify repository permissions as follows:

- On `stable/packages/**`, grant release maintainers `Deploy/Cache` so they can upload packages, but withhold `Delete/Overwrite`. Ensure no broader or overlapping permission target grants those maintainers `Delete/Overwrite` on package paths.
- Give mutable `stable/latest.json` its own narrowly scoped permission target that allows overwrite, so releases can advance the manifest without granting package replacement rights.

See the official [JFrog permission documentation](https://docs.jfrog.com/administration/docs/permissions) for permission targets and the distinction between `Deploy/Cache` and `Delete/Overwrite`. This repository policy is a production deployment prerequisite; this guide does not claim that any live Artifactory repository is configured.
