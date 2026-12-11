[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ShimPublishDirectory,
    [Parameter(Mandatory)][string]$PerforceLauncherDirectory
)

$ErrorActionPreference = 'Stop'

function Assert-Equal {
    param($Expected, $Actual, [string]$Message)
    if ($Expected -cne $Actual) {
        throw "$Message Expected '$Expected'; got '$Actual'."
    }
}

$shimRoot = [IO.Path]::GetFullPath($ShimPublishDirectory)
$bundleRoot = [IO.Path]::GetFullPath($PerforceLauncherDirectory)
$shimPath = Join-Path $shimRoot 'LAUNCHER.exe'
$packagedShimPath = Join-Path $bundleRoot 'LAUNCHER.exe'
$bootstrapperPath = Join-Path $bundleRoot 'deps\Launcher.Bootstrapper.exe'

if (-not [IO.File]::Exists($shimPath)) {
    throw "The shim publish directory does not contain LAUNCHER.exe: $shimPath"
}
if (-not [IO.File]::Exists($packagedShimPath)) {
    throw "The Perforce bundle does not contain LAUNCHER.exe: $packagedShimPath"
}
if (-not [IO.File]::Exists($bootstrapperPath)) {
    throw "The Perforce bundle does not contain deps\Launcher.Bootstrapper.exe: $bootstrapperPath"
}

$shimFiles = @(Get-ChildItem -LiteralPath $shimRoot -File -Recurse)
if (($shimFiles.Count -ne 1) -or ($shimFiles[0].Name -cne 'LAUNCHER.exe')) {
    throw 'The shim publish directory must contain only the single-file LAUNCHER.exe.'
}

foreach ($requiredFile in @(
    'launcher.json',
    'projects.json',
    'seed-feed\stable\latest.json')) {
    if (-not [IO.File]::Exists((Join-Path $bundleRoot $requiredFile))) {
        throw "The Perforce bundle is missing its root file: $requiredFile"
    }
}
if (-not [IO.Directory]::Exists((Join-Path $bundleRoot 'projects'))) {
    throw 'The Perforce bundle is missing the root projects directory.'
}

$dependencyFiles = @(Get-ChildItem -LiteralPath (Join-Path $bundleRoot 'deps') -File -Recurse)
if (-not ($dependencyFiles | Where-Object { $_.Extension -ieq '.dll' })) {
    throw 'The bootstrapper dependency payload does not contain any DLL files under deps/.'
}
if (Get-ChildItem -LiteralPath $bundleRoot -File | Where-Object { $_.Extension -ieq '.dll' }) {
    throw 'Bootstrapper DLLs must not be copied beside the root LAUNCHER.exe.'
}
if (Get-ChildItem -LiteralPath $bundleRoot -File -Recurse | Where-Object { $_.Extension -ieq '.pdb' }) {
    throw 'The Perforce launcher bundle must not contain PDB files.'
}

$publishedShimHash = (Get-FileHash -LiteralPath $shimPath -Algorithm SHA256).Hash
$packagedShimHash = (Get-FileHash -LiteralPath $packagedShimPath -Algorithm SHA256).Hash
Assert-Equal $publishedShimHash $packagedShimHash 'The Perforce bundle must contain the just-published shim.'

# Runtime argument forwarding is covered by LauncherShimTests. Avoid launching a single-file apphost from PowerShell here; on this host that process never reaches managed Main.
Write-Host 'Perforce launcher package layout smoke test passed.'
