$ErrorActionPreference = 'Stop'
$sourceRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $sourceRoot 'scripts\ReleaseDefaults.ps1')

function Assert-Equal {
    param($Expected, $Actual, [string]$Message)
    if ($Expected -cne $Actual) {
        throw "$Message Expected '$Expected'; got '$Actual'."
    }
}

function Assert-Throws {
    param([scriptblock]$Action, [string]$Message)
    try {
        & $Action
    }
    catch {
        return
    }

    throw $Message
}

Assert-LauncherReleaseWindowsHost -PlatformID ([System.PlatformID]::Win32NT)
$unixHostRejected = $false
try {
    Assert-LauncherReleaseWindowsHost -PlatformID ([System.PlatformID]::Unix)
}
catch {
    $unixHostRejected = $_.Exception.Message -match 'Release bundle generation requires Windows'
}
if (-not $unixHostRejected) {
    throw 'Release bundle generation must reject non-Windows hosts with a clear error.'
}

$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('LauncherReleaseDefaults-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($testRoot) | Out-Null
try {
    $missingPath = Join-Path $testRoot 'missing.json'
    $emptyDefaults = Read-LauncherReleaseDefaults -Path $missingPath
    Assert-Equal $null $emptyDefaults.UpdateSource 'Missing defaults should not select an update source.'
    Assert-Equal $null $emptyDefaults.Publish 'Missing defaults should not configure publishing.'

    $examplePath = Join-Path $sourceRoot 'scripts\release.defaults.example.json'
    $exampleDocument = [IO.File]::ReadAllText($examplePath) | ConvertFrom-Json -ErrorAction Stop
    $examplePropertyNames = @($exampleDocument.PSObject.Properties.Name | Sort-Object)
    if (($examplePropertyNames.Count -ne 2) -or (($examplePropertyNames -join ',') -cne 'Publish,UpdateSource')) {
        throw 'The example release defaults must expose only UpdateSource and Publish.'
    }
    $exampleDefaults = Read-LauncherReleaseDefaults -Path $examplePath
    Assert-Equal $null $exampleDefaults.UpdateSource 'An empty example feed base should mean no update-source default.'
    Assert-Equal $null $exampleDefaults.Publish 'An empty example destination should mean publishing is disabled.'

    $signingDefaultsPath = Join-Path $testRoot 'obsolete-signing-defaults.json'
    [IO.File]::WriteAllText($signingDefaultsPath, '{"UpdateSource":{"Provider":"FileShare","FeedBase":"","Channel":"stable"},"Publish":{"Provider":"FileShare","Destination":""},"Signing":{}}')
    Assert-Throws { Read-LauncherReleaseDefaults -Path $signingDefaultsPath } 'An obsolete Signing block should be rejected.'

    $defaultsPath = Join-Path $testRoot 'release.defaults.json'
    [IO.File]::WriteAllText($defaultsPath, @'
{
  "UpdateSource": {
    "Provider": "FileShare",
    "FeedBase": "\\\\fileserver\\launcher-feed",
    "Channel": "stable"
  },
  "Publish": {
    "Provider": "NAS",
    "Destination": "\\\\fileserver\\launcher-feed"
  }
}
'@)
    $defaults = Read-LauncherReleaseDefaults -Path $defaultsPath
    Assert-Equal 'FileShare' $defaults.UpdateSource.Provider 'The source provider should be read.'
    Assert-Equal '\\fileserver\launcher-feed' $defaults.UpdateSource.FeedBase 'The NAS root should be read literally.'
    Assert-Equal 'stable' $defaults.UpdateSource.Channel 'The channel should be read.'
    Assert-Equal 'NAS' $defaults.Publish.Provider 'The publish provider should be read.'

    $overrides = [pscustomobject]@{
        UpdateProvider = 'Artifactory'
        UpdateFeedBase = 'https://packages.example/artifactory/launcher'
        UpdateChannel = 'beta'
        Provider = 'Artifactory'
        Destination = 'https://packages.example/artifactory/launcher'
    }
    $resolved = Resolve-LauncherReleaseDefaults -Defaults $defaults -Overrides $overrides -PublishRequested $false
    Assert-Equal 'Artifactory' $resolved.UpdateSource.Provider 'Explicit source provider should override defaults.'
    Assert-Equal 'https://packages.example/artifactory/launcher' $resolved.UpdateSource.FeedBase 'Explicit source base should override defaults.'
    Assert-Equal 'beta' $resolved.UpdateSource.Channel 'Explicit channel should override defaults.'
    Assert-Equal $false $resolved.PublishRequested 'A configured or overridden destination must not publish by itself.'
    Assert-Equal $null $resolved.PublishTarget 'An unrequested publish must not expose an active target.'

    $publishFromDefaults = Resolve-LauncherReleaseDefaults -Defaults $defaults -Overrides ([pscustomobject]@{}) -PublishRequested $true
    Assert-Equal $true $publishFromDefaults.PublishRequested 'An explicit publish request should be retained.'
    Assert-Equal 'NAS' $publishFromDefaults.PublishTarget.Provider 'An explicit publish may use the configured provider.'
    Assert-Equal '\\fileserver\launcher-feed' $publishFromDefaults.PublishTarget.Destination 'An explicit publish may use the configured destination.'

    $partialSourcePath = Join-Path $testRoot 'partial-source.json'
    [IO.File]::WriteAllText($partialSourcePath, '{"UpdateSource":{"Provider":"FileShare","FeedBase":"\\\\fileserver\\feed","Channel":""}}')
    Assert-Throws { Read-LauncherReleaseDefaults -Path $partialSourcePath } 'A source with a base but no channel should be rejected.'

    $partialPublishPath = Join-Path $testRoot 'partial-publish.json'
    [IO.File]::WriteAllText($partialPublishPath, '{"Publish":{"Provider":"","Destination":"\\\\fileserver\\launcher-feed"}}')
    Assert-Throws { Read-LauncherReleaseDefaults -Path $partialPublishPath } 'A destination with no publisher should be rejected.'

    $invalidProviderPath = Join-Path $testRoot 'invalid-provider.json'
    [IO.File]::WriteAllText($invalidProviderPath, '{"UpdateSource":{"Provider":"Unknown","FeedBase":"\\\\fileserver\\feed","Channel":"stable"}}')
    Assert-Throws { Read-LauncherReleaseDefaults -Path $invalidProviderPath } 'An unsupported source provider should be rejected.'

    $invalidJsonPath = Join-Path $testRoot 'invalid-json.json'
    [IO.File]::WriteAllText($invalidJsonPath, '{ not valid json')
    Assert-Throws { Read-LauncherReleaseDefaults -Path $invalidJsonPath } 'Malformed JSON should be rejected.'

    $versionFilePath = Join-Path $sourceRoot 'version.txt'
    if (-not [IO.File]::Exists($versionFilePath)) {
        throw 'The tracked version.txt file is missing.'
    }
    $versionFromFile = [IO.File]::ReadAllText($versionFilePath).Trim()
    if ($versionFromFile -notmatch '^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$') {
        throw "version.txt must contain one SemVer version; got '$versionFromFile'."
    }

    $installerScript = [IO.File]::ReadAllText((Join-Path $sourceRoot 'scripts\ProjectLauncher.iss'))
    if ($installerScript -notmatch '(?m)^DefaultDirName=D:\\Launcher$') {
        throw 'The standalone installer must default outside the Perforce workspace to D:\Launcher.'
    }
    $taskSection = [regex]::Match($installerScript, '(?ms)^\[Tasks\]\s*(?<tasks>.*?)(?=^\[|\z)')
    if (-not $taskSection.Success) {
        throw 'The installer must declare a Tasks section for the optional desktop icon.'
    }
    $desktopTasks = @($taskSection.Groups['tasks'].Value -split '\r?\n' | Where-Object { $_ -match '^\s*Name:\s*"desktopicon"(?:;|$)' })
    if ($desktopTasks.Count -ne 1) {
        throw 'The installer must declare the desktopicon task exactly once.'
    }
    if ($desktopTasks[0] -match '(?i)\bFlags:\s*unchecked\b') {
        throw 'The desktopicon task must be selected by default.'
    }
    if ($installerScript -notmatch '(?m)^Name: "\{autodesktop\}\\Project Launcher"; Filename: "\{app\}\\LAUNCHER\.exe"; WorkingDir: "\{app\}"; Tasks: desktopicon$') {
        throw 'The desktop icon must target the automatic desktop and be guarded by Tasks: desktopicon.'
    }
    if ($installerScript -notmatch '(?m)^Name: "\{autoprograms\}\\Project Launcher"; Filename: "\{app\}\\LAUNCHER\.exe"; WorkingDir: "\{app\}"$') {
        throw 'The existing Start Menu shortcut must remain unchanged.'
    }

    $manifestFreeFeed = Join-Path $testRoot 'manifest-free-feed'
    $manifestFreeProjects = Join-Path $manifestFreeFeed 'projects'
    [IO.Directory]::CreateDirectory($manifestFreeProjects) | Out-Null
    [IO.File]::WriteAllText((Join-Path $manifestFreeProjects 'projects.json'), '{"DefaultProject":"hurricane","Projects":[{"Id":"hurricane","Config":"projects/hurricane.json"}]}')
    [IO.Directory]::CreateDirectory((Join-Path $manifestFreeProjects 'projects')) | Out-Null
    [IO.File]::WriteAllText((Join-Path $manifestFreeProjects 'projects\hurricane.json'), '{"Name":"Hurricane","Root":"../workspace","Buttons":[]}')
    $manifestFreeOutput = Join-Path $testRoot 'manifest-free-output'
    $missingInstallerCompiler = Join-Path $testRoot 'missing-ISCC.exe'
    $previousErrorActionPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $manifestFreeOutputText = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $sourceRoot 'scripts\build-release.ps1') -Version '1.2.3' -UpdateProvider 'FileShare' -UpdateFeedBase $manifestFreeFeed -UpdateChannel 'stable' -OutputDirectory $manifestFreeOutput -InstallerCompilerPath $missingInstallerCompiler 2>&1
        $manifestFreeExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }
    if (($manifestFreeExitCode -eq 0) -or
        (($manifestFreeOutputText -join [Environment]::NewLine) -notmatch 'configured Inno Setup compiler does not exist') -or
        (($manifestFreeOutputText -join [Environment]::NewLine) -match 'Project-content manifest is missing')) {
        throw 'The release preflight must accept a valid project tree without a content-manifest.json.'
    }

    $previousErrorActionPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $missingVersionOutput = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $sourceRoot 'scripts\build-release.ps1') 2>&1
        $missingVersionExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }
    if (($missingVersionExitCode -eq 0) -or (($missingVersionOutput -join [Environment]::NewLine) -notmatch 'Specify -Version')) {
        throw 'Direct PowerShell release invocation without -Version should fail with an actionable error.'
    }

    $retiredTestKeyOutputDirectory = Join-Path $testRoot 'retired-test-key-output'
    $previousErrorActionPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $retiredTestKeyOutput = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $sourceRoot 'scripts\build-release.ps1') -Version '1.2.3' -UpdateProvider 'FileShare' -UpdateFeedBase (Join-Path $testRoot 'retired-test-key-feed') -UpdateChannel 'stable' -OutputDirectory $retiredTestKeyOutputDirectory -UseTestKey 2>&1
        $retiredTestKeyExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }
    if (($retiredTestKeyExitCode -eq 0) -or
        (($retiredTestKeyOutput -join [Environment]::NewLine) -notmatch 'UseTestKey') -or
        (Test-Path -LiteralPath $retiredTestKeyOutputDirectory)) {
        throw 'The retired -UseTestKey option must fail before creating output.'
    }

    $expectedDefaultOutput = [IO.Path]::GetFullPath((Join-Path $sourceRoot 'output\release-1.2.3'))
    $actualDefaultOutput = Resolve-LauncherReleaseOutputDirectory -SourceRoot $sourceRoot -Version '1.2.3' -OutputDirectory ''
    Assert-Equal $expectedDefaultOutput $actualDefaultOutput 'The release output should default beneath output by version.'
    $customOutput = Join-Path $testRoot 'custom-output'
    Assert-Equal ([IO.Path]::GetFullPath($customOutput)) (Resolve-LauncherReleaseOutputDirectory -SourceRoot $sourceRoot -Version '1.2.3' -OutputDirectory $customOutput) 'An explicit output path should take precedence.'

    $nestedOutput = Join-Path $testRoot 'nested-output\release-1.2.3'
    $expectedStagingDirectory = Join-Path (Split-Path -Parent $nestedOutput) '.lr-test-token'
    $actualStagingDirectory = Resolve-LauncherReleaseStagingDirectory -OutputDirectory $nestedOutput -BuildToken 'test-token'
    Assert-Equal ([IO.Path]::GetFullPath($expectedStagingDirectory)) $actualStagingDirectory 'Release staging should use a short sibling path to keep Inno Setup source paths manageable.'

    $occupiedOutput = Join-Path $testRoot 'occupied-output'
    [IO.Directory]::CreateDirectory($occupiedOutput) | Out-Null
    $markerPath = Join-Path $occupiedOutput 'keep.txt'
    [IO.File]::WriteAllText($markerPath, 'keep')
    $previousErrorActionPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $releaseBuildOutput = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $sourceRoot 'scripts\build-release.ps1') -Version '1.2.3' -UpdateProvider 'FileShare' -UpdateFeedBase (Join-Path $testRoot 'feed') -UpdateChannel 'stable' -OutputDirectory $occupiedOutput 2>&1
        $releaseBuildExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }
    if (($releaseBuildExitCode -eq 0) -or
        (($releaseBuildOutput -join [Environment]::NewLine) -notmatch 'Output directory must be empty') -or
        [IO.File]::ReadAllText($markerPath) -cne 'keep') {
        throw 'The release build must reject a non-empty output directory before other work and preserve its contents.'
    }

    $releaseBatchPath = Join-Path $sourceRoot 'build-release.bat'
    $buildBatchPath = Join-Path $sourceRoot 'build.bat'
    if (-not [IO.File]::Exists($releaseBatchPath)) {
        throw 'The release batch wrapper is missing.'
    }
    if (-not [IO.File]::Exists($buildBatchPath)) {
        throw 'The primary build batch wrapper is missing.'
    }
    $batchWorkspace = Join-Path $testRoot 'batch-workspace'
    $batchScriptsDirectory = Join-Path $batchWorkspace 'scripts'
    [IO.Directory]::CreateDirectory($batchScriptsDirectory) | Out-Null
    Copy-Item -LiteralPath $releaseBatchPath -Destination (Join-Path $batchWorkspace 'build-release.bat')
    Copy-Item -LiteralPath $buildBatchPath -Destination (Join-Path $batchWorkspace 'build.bat')
    [IO.File]::WriteAllText((Join-Path $batchWorkspace 'version.txt'), '9.8.7')
    $batchStubPath = Join-Path $batchScriptsDirectory 'build-release.ps1'
    [IO.File]::WriteAllText($batchStubPath, @'
[CmdletBinding()]
param(
    [string]$Version,
    [string]$UpdateProvider,
    [string]$UpdateFeedBase,
    [string]$UpdateChannel,
    [string]$OutputDirectory
)
$workspace = Split-Path -Parent $PSScriptRoot
if (Test-Path -LiteralPath (Join-Path $workspace 'output')) {
    throw 'Output directory was not cleared before the release script started.'
}
$outsideSentinel = Join-Path $workspace 'outside-output-keep.txt'
if ([IO.File]::ReadAllText($outsideSentinel) -cne 'keep') {
    throw 'A file outside the output directory was changed.'
}
$arguments = @($Version, $UpdateProvider, $UpdateFeedBase, $UpdateChannel, $OutputDirectory) -join '|'
[IO.File]::WriteAllText((Join-Path $workspace 'arguments.txt'), $arguments)
'@)
    $batchTestPath = Join-Path $batchWorkspace 'build-release.bat'
    $buildBatchTestPath = Join-Path $batchWorkspace 'build.bat'
    $batchOutputDirectory = Join-Path $batchWorkspace 'output'
    $batchCustomOutputDirectory = Join-Path $testRoot 'batch-custom-output'
    $batchFeedDirectory = Join-Path $testRoot 'batch-feed'
    $batchArgumentsPath = Join-Path $batchWorkspace 'arguments.txt'
    $outsideBatchSentinel = Join-Path $batchWorkspace 'outside-output-keep.txt'
    [IO.File]::WriteAllText($outsideBatchSentinel, 'keep')
    function Test-BatchOutputClean {
        param([string]$OutputDirectory, [string]$SentinelPath)
        if (Test-Path -LiteralPath $OutputDirectory) { return $false }
        if (-not [IO.File]::Exists($SentinelPath)) { return $false }
        return [IO.File]::ReadAllText($SentinelPath) -ceq 'keep'
    }
    [IO.Directory]::CreateDirectory((Join-Path $batchOutputDirectory 'old-release')) | Out-Null
    [IO.File]::WriteAllText((Join-Path $batchOutputDirectory 'old-release\keep.txt'), 'old release')
    $previousErrorActionPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $batchVersionOutput = & $batchTestPath -UpdateProvider 'FileShare' -UpdateFeedBase $batchFeedDirectory -UpdateChannel 'stable' -OutputDirectory $batchCustomOutputDirectory 2>&1
        $batchVersionExitCode = $LASTEXITCODE
        if ($batchVersionExitCode -ne 0) {
            throw "The isolated release batch failed: $($batchVersionOutput -join ' ')"
        }
        $batchVersionArguments = [IO.File]::ReadAllText($batchArgumentsPath)
        [IO.Directory]::CreateDirectory((Join-Path $batchOutputDirectory 'old-release')) | Out-Null
        [IO.File]::WriteAllText((Join-Path $batchOutputDirectory 'old-release\keep.txt'), 'old release')
        $batchVersionOverrideOutput = & $batchTestPath -Version '2.3.4' -UpdateProvider 'FileShare' -UpdateFeedBase $batchFeedDirectory -UpdateChannel 'stable' -OutputDirectory $batchCustomOutputDirectory 2>&1
        $batchVersionOverrideExitCode = $LASTEXITCODE
        $batchVersionOverrideArguments = [IO.File]::ReadAllText($batchArgumentsPath)
        [IO.Directory]::CreateDirectory((Join-Path $batchOutputDirectory 'old-release')) | Out-Null
        [IO.File]::WriteAllText((Join-Path $batchOutputDirectory 'old-release\keep.txt'), 'old release')
        $null = & $batchTestPath -UnknownReleaseOption 2>&1
        $releaseBatchExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }
    if (($batchVersionExitCode -ne 0) -or
        (-not (Test-BatchOutputClean $batchOutputDirectory $outsideBatchSentinel)) -or
        ($batchVersionArguments -cne "9.8.7|FileShare|$batchFeedDirectory|stable|$batchCustomOutputDirectory")) {
        throw 'The batch wrapper must clear output before invoking PowerShell and preserve files outside output.'
    }
    if (($batchVersionOverrideExitCode -ne 0) -or
        (-not (Test-BatchOutputClean $batchOutputDirectory $outsideBatchSentinel)) -or
        ($batchVersionOverrideArguments -cne "2.3.4|FileShare|$batchFeedDirectory|stable|$batchCustomOutputDirectory")) {
        throw 'An explicit -Version argument must override version.txt, clear output, and preserve outside files.'
    }
    if (($releaseBatchExitCode -eq 0) -or (-not (Test-BatchOutputClean $batchOutputDirectory $outsideBatchSentinel))) {
        throw 'The release batch wrapper must propagate a PowerShell parameter error after clearing only output.'
    }

    [IO.Directory]::CreateDirectory((Join-Path $batchOutputDirectory 'old-release')) | Out-Null
    [IO.File]::WriteAllText((Join-Path $batchOutputDirectory 'old-release\keep.txt'), 'old release')
    $buildBatchOutput = & $buildBatchTestPath -Version '4.5.6' -UpdateProvider 'FileShare' -UpdateFeedBase $batchFeedDirectory -UpdateChannel 'stable' -OutputDirectory $batchCustomOutputDirectory 2>&1
    $buildBatchExitCode = $LASTEXITCODE
    $buildBatchArguments = [IO.File]::ReadAllText($batchArgumentsPath)
    if (($buildBatchExitCode -ne 0) -or
        (-not (Test-BatchOutputClean $batchOutputDirectory $outsideBatchSentinel)) -or
        ($buildBatchArguments -cne "4.5.6|FileShare|$batchFeedDirectory|stable|$batchCustomOutputDirectory")) {
        throw "build.bat must route to the full release pipeline, clear output, and preserve outside files. Output: $($buildBatchOutput -join ' ')"
    }

    Write-Host 'Release defaults tests passed.'
}
finally {
    if (Test-Path -LiteralPath $testRoot -PathType Container) {
        Remove-Item -LiteralPath $testRoot -Recurse -Force
    }
}
