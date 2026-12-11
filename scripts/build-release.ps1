[CmdletBinding()]
param(
    [string]$Version,

    [string]$OutputDirectory,

    [string]$DeploymentId = 'project-launcher',

    [string]$ConfigIndex = 'projects.json',

    [string]$InstallerCompilerPath,

    [string]$Destination,

    [ValidateSet('NAS', 'Artifactory')]
    [string]$Provider,

    [ValidateSet('NAS', 'FileShare', 'Artifactory')]
    [string]$UpdateProvider,

    [string]$UpdateFeedBase,

    [string]$UpdateChannel,

    [switch]$Publish
)

$ErrorActionPreference = 'Stop'
$sourceRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
. (Join-Path $sourceRoot 'scripts\ReleaseDefaults.ps1')
Assert-LauncherReleaseWindowsHost

function Resolve-LauncherInstallerCompiler {
    param([string]$ConfiguredPath)

    if (-not [string]::IsNullOrWhiteSpace($ConfiguredPath)) {
        $candidate = [IO.Path]::GetFullPath($ConfiguredPath)
        if (-not [IO.File]::Exists($candidate)) {
            throw "The configured Inno Setup compiler does not exist: $candidate"
        }
        return $candidate
    }

    $command = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
    if ($null -ne $command -and $command.CommandType -eq 'Application') {
        return $command.Source
    }

    $localAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    if (-not [string]::IsNullOrWhiteSpace($localAppData)) {
        $candidate = Join-Path $localAppData 'Programs\Inno Setup 6\ISCC.exe'
        if ([IO.File]::Exists($candidate)) {
            return $candidate
        }
    }

    foreach ($programFiles in @(
        [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86),
        [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles))) {
        if ([string]::IsNullOrWhiteSpace($programFiles)) {
            continue
        }
        $candidate = Join-Path $programFiles 'Inno Setup 6\ISCC.exe'
        if ([IO.File]::Exists($candidate)) {
            return $candidate
        }
    }

    throw 'Inno Setup 6 compiler ISCC.exe was not found. Install Inno Setup 6 or pass -InstallerCompilerPath.'
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    throw 'Specify -Version <major.minor.patch> to build a release.'
}

$outputRoot = $null
$workRoot = $null
$releaseCliProject = Join-Path $sourceRoot 'src\Launcher.Release\Launcher.Release.csproj'
$publishVersionPattern = '^(?<major>0|[1-9]\d*)\.(?<minor>0|[1-9]\d*)\.(?<patch>0|[1-9]\d*)(?:-(?:(?:0|[1-9]\d*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9]\d*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*))*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$'
$versionMatch = [regex]::Match($Version, $publishVersionPattern)
if (-not $versionMatch.Success) {
    throw "Version '$Version' is not a valid SemVer value."
}
$assemblyVersion = '{0}.{1}.{2}.0' -f $versionMatch.Groups['major'].Value, $versionMatch.Groups['minor'].Value, $versionMatch.Groups['patch'].Value

$hasExplicitProvider = -not [string]::IsNullOrWhiteSpace($Provider)
$hasExplicitDestination = -not [string]::IsNullOrWhiteSpace($Destination)
if (-not $Publish.IsPresent -and $hasExplicitProvider -ne $hasExplicitDestination) {
    throw 'Specify both -Provider and -Destination to publish, or use -Publish with a configured target.'
}
$publishRequested = $Publish.IsPresent -or ($hasExplicitProvider -and $hasExplicitDestination)
$releaseDefaults = Read-LauncherReleaseDefaults -Path (Join-Path $sourceRoot 'scripts\release.defaults.json')
$releaseOverrides = [pscustomobject]@{
    UpdateProvider = $UpdateProvider
    UpdateFeedBase = $UpdateFeedBase
    UpdateChannel = $UpdateChannel
    Provider = $Provider
    Destination = $Destination
}
$resolvedReleaseDefaults = Resolve-LauncherReleaseDefaults `
    -Defaults $releaseDefaults `
    -Overrides $releaseOverrides `
    -PublishRequested $publishRequested
$defaultUpdateSource = $resolvedReleaseDefaults.UpdateSource
if ($null -eq $defaultUpdateSource) {
    throw 'An update source is required. Configure UpdateSource in scripts/release.defaults.json or pass -UpdateProvider, -UpdateFeedBase, and -UpdateChannel.'
}
if ($publishRequested) {
    $Provider = $resolvedReleaseDefaults.PublishTarget.Provider
    if ($Provider -eq 'FileShare') {
        $Provider = 'NAS'
    }
    $Destination = $resolvedReleaseDefaults.PublishTarget.Destination
}

$outputRoot = Resolve-LauncherReleaseOutputDirectory `
    -SourceRoot $sourceRoot `
    -Version $Version `
    -OutputDirectory $OutputDirectory

if (($Destination -and -not $Provider) -or ($Provider -and -not $Destination)) {
    throw 'Specify both -Destination and -Provider to publish, or neither to build locally.'
}

if (Test-Path -LiteralPath $outputRoot -PathType Container) {
    if (Get-ChildItem -LiteralPath $outputRoot -Force | Select-Object -First 1) {
        throw "Output directory must be empty: $outputRoot"
    }
}
else {
    [IO.Directory]::CreateDirectory($outputRoot) | Out-Null
}

if ($defaultUpdateSource.Provider -notin @('FileShare', 'NAS')) {
    throw 'Project-content auto-update currently requires a NAS/FileShare app update source.'
}
$ProjectContentDirectory = [IO.Path]::GetFullPath((Join-Path $defaultUpdateSource.FeedBase 'projects'))
if (-not [IO.Directory]::Exists($ProjectContentDirectory)) {
    throw "Project-content NAS directory does not exist: $ProjectContentDirectory"
}
$installerCompiler = Resolve-LauncherInstallerCompiler -ConfiguredPath $InstallerCompilerPath

Push-Location $sourceRoot
try {
    Write-Host 'Running solution tests...'
    & dotnet test Launcher.sln -m:1
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet test Launcher.sln failed with exit code $LASTEXITCODE."
    }

    Write-Host 'Running package validation tests...'
    & (Join-Path $sourceRoot 'tests\test-package-validation.ps1')
    if ($LASTEXITCODE -ne 0) {
        throw "Package validation tests failed with exit code $LASTEXITCODE."
    }

    $buildToken = [guid]::NewGuid().ToString('N')
    $workRoot = Resolve-LauncherReleaseStagingDirectory -OutputDirectory $outputRoot -BuildToken $buildToken
    $appPublishDirectory = Join-Path $workRoot 'app'
    $bootstrapperPublishDirectory = Join-Path $workRoot 'bootstrapper'
    $shimPublishDirectory = Join-Path $workRoot 'shim'
    $feedDirectory = Join-Path $workRoot 'feed'
    $perforceLauncherDirectory = Join-Path $workRoot 'perforce-launcher'
    $standalonePayloadDirectory = Join-Path $workRoot 'standalone-installer-payload'
    [IO.Directory]::CreateDirectory($workRoot) | Out-Null

    $publishCommon = @(
        '-c', 'Release',
        '-r', 'win-x64',
        '--self-contained', 'true',
        "-p:Version=$Version",
        "-p:AssemblyVersion=$assemblyVersion",
        "-p:FileVersion=$assemblyVersion",
        "-p:InformationalVersion=$Version",
        '-p:DebugType=None',
        '-p:DebugSymbols=false'
    )

    Write-Host "Publishing Launcher.App $Version..."
    & dotnet publish (Join-Path $sourceRoot 'src\Launcher.App\Launcher.App.csproj') @publishCommon -o $appPublishDirectory
    if ($LASTEXITCODE -ne 0) {
        throw "Launcher.App publish failed with exit code $LASTEXITCODE."
    }

    Write-Host 'Validating the app publish directory...'
    . (Join-Path $sourceRoot 'scripts\PackageValidation.ps1')
    Assert-LauncherPackageContents -OutputPath $appPublishDirectory

    Write-Host 'Publishing the stable bootstrapper...'
    & dotnet publish (Join-Path $sourceRoot 'src\Launcher.Bootstrapper\Launcher.Bootstrapper.csproj') @publishCommon -o $bootstrapperPublishDirectory
    if ($LASTEXITCODE -ne 0) {
        throw "Launcher.Bootstrapper publish failed with exit code $LASTEXITCODE."
    }

    Write-Host 'Publishing the single-file launcher shim...'
    & dotnet publish (Join-Path $sourceRoot 'src\Launcher.Shim\Launcher.Shim.csproj') @publishCommon -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $shimPublishDirectory
    if ($LASTEXITCODE -ne 0) {
        throw "Launcher shim publish failed with exit code $LASTEXITCODE."
    }

    Write-Host 'Smoke-testing the published app in non-executing test mode...'
    $expectedWindowTitle = 'Project Launcher - v' + (($Version -split '\+', 2)[0])
    & (Join-Path $sourceRoot 'tests\test-csharp-publish.ps1') `
        -OutputPath $appPublishDirectory `
        -ExpectedAssemblyVersion $assemblyVersion `
        -ExpectedWindowTitle $expectedWindowTitle
    if ($LASTEXITCODE -ne 0) {
        throw "The published app smoke test failed with exit code $LASTEXITCODE."
    }

    $packageArguments = @(
        'run', '--project', $releaseCliProject, '--configuration', 'Release', '--no-launch-profile', '--',
        'package',
        '--app-publish-directory', $appPublishDirectory,
        '--version', $Version,
        '--output-directory', $feedDirectory
    )

    Write-Host 'Creating the unsigned stable app feed...'
    & dotnet @packageArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Release package creation failed with exit code $LASTEXITCODE."
    }

    Write-Host 'Creating the Perforce launcher folder...'
    $bundleArguments = @(
        'run', '--project', $releaseCliProject, '--configuration', 'Release', '--no-launch-profile', '--',
        'perforce-bundle',
        '--shim-publish-directory', $shimPublishDirectory,
        '--bootstrapper-publish-directory', $bootstrapperPublishDirectory,
        '--feed-directory', $feedDirectory,
        '--config-source-directory', $sourceRoot,
        '--output-directory', $perforceLauncherDirectory,
        '--deployment-id', $DeploymentId,
        '--config-index', $ConfigIndex,
        '--default-update-provider', $defaultUpdateSource.Provider,
        '--default-update-feed-base', $defaultUpdateSource.FeedBase,
        '--default-update-channel', $defaultUpdateSource.Channel
    )
    & dotnet @bundleArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Perforce launcher bundle creation failed with exit code $LASTEXITCODE."
    }

    Write-Host 'Validating the Perforce launcher package layout...'
    & (Join-Path $sourceRoot 'tests\test-perforce-launcher-publish.ps1') `
        -ShimPublishDirectory $shimPublishDirectory `
        -PerforceLauncherDirectory $perforceLauncherDirectory
    if ($LASTEXITCODE -ne 0) {
        throw "The Perforce launcher publish smoke test failed with exit code $LASTEXITCODE."
    }

    Write-Host 'Creating the standalone installer payload from NAS project files...'
    $standaloneArguments = @(
        'run', '--project', $releaseCliProject, '--configuration', 'Release', '--no-launch-profile', '--',
        'standalone-bundle',
        '--runtime-directory', $perforceLauncherDirectory,
        '--content-directory', $ProjectContentDirectory,
        '--output-directory', $standalonePayloadDirectory
    )
    & dotnet @standaloneArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Standalone installer payload creation failed with exit code $LASTEXITCODE."
    }

    Write-Host 'Publishing the no-follow uninstall cleanup helper...'
    $uninstallCleanupPublishDirectory = Join-Path $workRoot 'uninstall-cleanup'
    & dotnet publish (Join-Path $sourceRoot 'src\Launcher.UninstallCleanup\Launcher.UninstallCleanup.csproj') `
        -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=None -p:DebugSymbols=false `
        -o $uninstallCleanupPublishDirectory
    if ($LASTEXITCODE -ne 0) {
        throw "Uninstall cleanup helper publish failed with exit code $LASTEXITCODE."
    }

    $uninstallCleanupExecutable = Join-Path $uninstallCleanupPublishDirectory 'Launcher.UninstallCleanup.exe'
    if (-not [IO.File]::Exists($uninstallCleanupExecutable)) {
        throw "The uninstall cleanup helper was not published: $uninstallCleanupExecutable"
    }
    Copy-Item -LiteralPath $uninstallCleanupExecutable -Destination (Join-Path $standalonePayloadDirectory 'deps\Launcher.UninstallCleanup.exe')

    Write-Host 'Compiling the per-user standalone installer...'
    $installerArguments = @(
        "/DSetupSource=$standalonePayloadDirectory",
        "/DSetupVersion=$Version",
        "/DSetupOutput=$workRoot",
        (Join-Path $sourceRoot 'scripts\ProjectLauncher.iss')
    )
    & $installerCompiler @installerArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup compilation failed with exit code $LASTEXITCODE."
    }

    $installerPath = Join-Path $workRoot "Setup.exe"
    if (-not [IO.File]::Exists($installerPath)) {
        throw "Inno Setup did not create the expected installer: $installerPath"
    }

    Write-Host 'Running the isolated install/uninstall safety smoke test...'
    & (Join-Path $sourceRoot 'tests\test-installer-uninstall.ps1') `
        -InstallerCompilerPath $installerCompiler `
        -CleanupHelperPath $uninstallCleanupExecutable
    if ($LASTEXITCODE -ne 0) {
        throw "Installer uninstall safety smoke test failed with exit code $LASTEXITCODE."
    }

    if ($Destination) {
        Write-Host "Publishing the app update feed to $Provider..."
        $publishArguments = @(
            'run', '--project', $releaseCliProject, '--configuration', 'Release', '--no-launch-profile', '--',
            'publish',
            '--feed-directory', $feedDirectory,
            '--provider', $Provider,
            '--destination', $Destination
        )
        & dotnet @publishArguments
        if ($LASTEXITCODE -ne 0) {
            throw "Feed publishing failed with exit code $LASTEXITCODE."
        }
    }

    # The output mirrors the NAS feed root: the channel folder (for example stable/) plus Setup.exe.
    $feedEntries = @(Get-ChildItem -LiteralPath $feedDirectory -Force)
    if ($feedEntries.Count -eq 0 -or ($feedEntries | Where-Object { -not $_.PSIsContainer })) {
        throw "The app feed must contain only channel folders: $feedDirectory"
    }
    $publishedInstallerPath = Join-Path $outputRoot 'Setup.exe'
    foreach ($feedEntry in $feedEntries) {
        [IO.Directory]::Move($feedEntry.FullName, (Join-Path $outputRoot $feedEntry.Name))
    }
    [IO.File]::Move($installerPath, $publishedInstallerPath)

    foreach ($feedEntry in $feedEntries) {
        Write-Host "App feed channel: $(Join-Path $outputRoot $feedEntry.Name)"
    }
    Write-Host "Standalone installer: $publishedInstallerPath"
}
finally {
    if ($workRoot -and (Test-Path -LiteralPath $workRoot -PathType Container)) {
        Remove-Item -LiteralPath $workRoot -Recurse -Force
    }
    Pop-Location
}
