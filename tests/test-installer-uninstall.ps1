[CmdletBinding()]
param(
    [string]$InstallerCompilerPath,
    [string]$CleanupHelperPath
)

$ErrorActionPreference = 'Stop'
$sourceRoot = Split-Path -Parent $PSScriptRoot
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('ProjectLauncherUninstall-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($testRoot) | Out-Null

function ConvertTo-NativeArgument {
    param([Parameter(Mandatory)][string]$Value)
    if ($Value -notmatch '[\s"]') { return $Value }
    return '"' + $Value.Replace('"', '\"') + '"'
}

function Invoke-CheckedNative {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][string]$Description
    )

    $argumentLine = ($Arguments | ForEach-Object { ConvertTo-NativeArgument $_ }) -join ' '
    $stdoutPath = Join-Path $testRoot ('native-' + [guid]::NewGuid().ToString('N') + '.stdout')
    $stderrPath = Join-Path $testRoot ('native-' + [guid]::NewGuid().ToString('N') + '.stderr')
    Write-Host ($Description + ': ' + $FilePath + ' ' + $argumentLine)
    $process = Start-Process -FilePath $FilePath -ArgumentList $argumentLine `
        -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath `
        -WindowStyle Hidden -PassThru -Wait
    $exitCode = $process.ExitCode
    if ($exitCode -ne 0) {
        $stdout = if ([IO.File]::Exists($stdoutPath)) { [IO.File]::ReadAllText($stdoutPath) } else { '' }
        $stderr = if ([IO.File]::Exists($stderrPath)) { [IO.File]::ReadAllText($stderrPath) } else { '' }
        throw "$Description failed with exit code $exitCode. $stdout $stderr"
    }
}

function Resolve-InnoCompiler {
    if (-not [string]::IsNullOrWhiteSpace($InstallerCompilerPath)) {
        $resolved = [IO.Path]::GetFullPath($InstallerCompilerPath)
        if (-not [IO.File]::Exists($resolved)) {
            throw "Inno Setup compiler was not found: $resolved"
        }
        return $resolved
    }

    $command = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
    if ($null -ne $command -and $command.CommandType -eq 'Application') {
        return $command.Source
    }

    $localAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    if (-not [string]::IsNullOrWhiteSpace($localAppData)) {
        $candidate = Join-Path $localAppData 'Programs\Inno Setup 6\ISCC.exe'
        if ([IO.File]::Exists($candidate)) { return $candidate }
    }

    foreach ($programFiles in @(
        [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86),
        [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles))) {
        if ([string]::IsNullOrWhiteSpace($programFiles)) { continue }
        $candidate = Join-Path $programFiles 'Inno Setup 6\ISCC.exe'
        if ([IO.File]::Exists($candidate)) { return $candidate }
    }

    throw 'Inno Setup 6 ISCC.exe was not found.'
}

function Build-FixtureInstaller {
    $payload = Join-Path $testRoot 'payload'
    $publishDirectory = Join-Path $testRoot 'cleaner-publish'
    $setupOutput = Join-Path $testRoot 'setup-output'
    [IO.Directory]::CreateDirectory((Join-Path $payload 'deps')) | Out-Null
    [IO.Directory]::CreateDirectory((Join-Path $payload 'seed-feed')) | Out-Null
    [IO.Directory]::CreateDirectory((Join-Path $payload 'projects\images')) | Out-Null
    [IO.Directory]::CreateDirectory($setupOutput) | Out-Null
    [IO.File]::WriteAllText((Join-Path $payload 'LAUNCHER.exe'), 'fixture launcher')
    [IO.File]::WriteAllText((Join-Path $payload 'launcher.json'), '{}')
    [IO.File]::WriteAllText((Join-Path $payload '.project-content-state.json'), '{}')
    [IO.File]::WriteAllText((Join-Path $payload 'deps\bootstrapper.bin'), 'fixture runtime')
    [IO.File]::WriteAllText((Join-Path $payload 'seed-feed\latest.json'), '{}')
    [IO.File]::WriteAllText((Join-Path $payload 'projects\images\seed.bin'), 'seed content')

    if ([string]::IsNullOrWhiteSpace($CleanupHelperPath)) {
        Invoke-CheckedNative -FilePath 'dotnet' -Arguments @(
            'publish',
            (Join-Path $sourceRoot 'src\Launcher.UninstallCleanup\Launcher.UninstallCleanup.csproj'),
            '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
            '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
            '-o', $publishDirectory
        ) -Description 'Publish uninstall cleanup helper'
        $cleaner = Join-Path $publishDirectory 'Launcher.UninstallCleanup.exe'
    }
    else {
        $cleaner = [IO.Path]::GetFullPath($CleanupHelperPath)
    }
    if (-not [IO.File]::Exists($cleaner)) {
        throw "The cleanup helper was not found: $cleaner"
    }
    Copy-Item -LiteralPath $cleaner -Destination (Join-Path $payload 'deps\Launcher.UninstallCleanup.exe')

    $compiler = Resolve-InnoCompiler
    $fixtureAppId = 'ProjectLauncherUninstallTest-' + [guid]::NewGuid().ToString('N')
    Invoke-CheckedNative -FilePath $compiler -Arguments @(
        "/DSetupSource=$payload",
        '/DSetupVersion=9.9.9',
        "/DSetupAppId=$fixtureAppId",
        "/DSetupOutput=$setupOutput",
        (Join-Path $sourceRoot 'scripts\ProjectLauncher.iss')
    ) -Description 'Compile fixture installer'

    $builtInstaller = Join-Path $setupOutput 'Setup.exe'
    if (-not [IO.File]::Exists($builtInstaller)) {
        throw "The fixture installer was not created: $builtInstaller"
    }
    return $builtInstaller
}

function Remove-TempTreeNoFollow {
    param([Parameter(Mandatory)][string]$Path)

    foreach ($child in [IO.Directory]::EnumerateFileSystemEntries($Path)) {
        $attributes = [IO.File]::GetAttributes($child)
        if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            if (($attributes -band [IO.FileAttributes]::Directory) -ne 0) {
                [IO.Directory]::Delete($child, $false)
            }
            else {
                [IO.File]::Delete($child)
            }
        }
        elseif (($attributes -band [IO.FileAttributes]::Directory) -ne 0) {
            Remove-TempTreeNoFollow -Path $child
        }
        else {
            [IO.File]::Delete($child)
        }
    }

    [IO.Directory]::Delete($Path, $false)
}

try {
    $InstallerPath = Build-FixtureInstaller
    $installRoot = Join-Path $testRoot 'install'
    $setupLog = Join-Path $testRoot 'setup.log'
    Invoke-CheckedNative -FilePath $InstallerPath -Arguments @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', '/TASKS=', "/DIR=$installRoot", "/LOG=$setupLog"
    ) -Description 'Install fixture launcher'
    if (-not [IO.File]::Exists((Join-Path $installRoot 'LAUNCHER.exe'))) {
        $setupDetails = if ([IO.File]::Exists($setupLog)) { [IO.File]::ReadAllText($setupLog) } else { 'No Inno log was created.' }
        throw "The fixture launcher did not install into '$installRoot'. Inno log: $setupDetails"
    }

    $dynamicContent = Join-Path $installRoot 'projects\nas-added\images'
    [IO.Directory]::CreateDirectory($dynamicContent) | Out-Null
    [IO.File]::WriteAllText((Join-Path $dynamicContent 'nas-image.bin'), 'NAS content')
    [IO.File]::WriteAllText((Join-Path $installRoot 'user-created.txt'), 'user content')
    [IO.File]::WriteAllText((Join-Path $installRoot '.project-content-staging.tmp'), 'partial update')

    $outsideRoot = Join-Path $testRoot 'outside'
    [IO.Directory]::CreateDirectory($outsideRoot) | Out-Null
    $outsideSentinel = Join-Path $outsideRoot 'must-survive.txt'
    $siblingSentinel = Join-Path $testRoot 'sibling-must-survive.txt'
    [IO.File]::WriteAllText($outsideSentinel, 'outside sentinel')
    [IO.File]::WriteAllText($siblingSentinel, 'sibling sentinel')

    $junctionPath = Join-Path $installRoot 'external-link'
    $junctionCommand = 'mklink /J "{0}" "{1}"' -f $junctionPath, $outsideRoot
    $junctionOutput = & $env:ComSpec /c $junctionCommand 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Could not create the outside-sentinel junction: $($junctionOutput -join ' ')"
    }

    $uninstaller = Get-ChildItem -LiteralPath $installRoot -Filter 'unins*.exe' -File | Select-Object -First 1
    if ($null -eq $uninstaller) {
        throw 'The fixture install did not create an uninstaller.'
    }
    $uninstallLog = Join-Path $testRoot 'uninstall.log'
    Invoke-CheckedNative -FilePath $uninstaller.FullName -Arguments @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', "/LOG=$uninstallLog"
    ) -Description 'Uninstall fixture launcher'

    if ([IO.Directory]::Exists($installRoot)) {
        $remaining = @(Get-ChildItem -LiteralPath $installRoot -Force -ErrorAction SilentlyContinue | ForEach-Object FullName)
        $uninstallDetails = if ([IO.File]::Exists($uninstallLog)) { [IO.File]::ReadAllText($uninstallLog) } else { 'No Inno uninstaller log was created.' }
        throw "Uninstall left the install directory behind. Remaining entries: $($remaining -join ', '). Inno log: $uninstallDetails"
    }
    if ([IO.File]::ReadAllText($outsideSentinel) -cne 'outside sentinel') {
        throw 'The outside sentinel changed during uninstall.'
    }
    if ([IO.File]::ReadAllText($siblingSentinel) -cne 'sibling sentinel') {
        throw 'A sibling outside the install directory changed during uninstall.'
    }

    Write-Host 'Installer uninstall safety test passed: {app} was removed and outside sentinels survived.'
}
finally {
    if ([IO.Directory]::Exists($testRoot)) {
        try { Remove-TempTreeNoFollow -Path $testRoot } catch { }
    }
}
