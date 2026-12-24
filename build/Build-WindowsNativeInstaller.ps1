[CmdletBinding()]
param(
    [string]$Version = $env:GITHUB_REF_NAME,
    [string]$PackageDirectory,
    [string]$OutputDirectory,
    [string]$InnoSetupCompiler
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repoRoot "dist"
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = "local-windows-native-" + (Get-Date -Format "yyyyMMdd-HHmmss")
}

$safeVersion = $Version -replace '[^\w\.\-]+', '-'
$outputPrefix = "Stadia-X-Windows-Native"
$appName = "Stadia X Windows Native"
$appId = "{{BB64BA63-E156-47D9-B4FC-F79E384419C3}"
$distRoot = New-Item -ItemType Directory -Force -Path $OutputDirectory

if ([string]::IsNullOrWhiteSpace($PackageDirectory)) {
    $PackageDirectory = Join-Path $distRoot.FullName "$outputPrefix-$safeVersion"
}

if (-not (Test-Path $PackageDirectory)) {
    throw "Windows Native package directory not found: $PackageDirectory. Run Package-WindowsNative.ps1 first."
}

function Find-InnoSetupCompiler {
    param([string]$RequestedPath)

    if (-not [string]::IsNullOrWhiteSpace($RequestedPath)) {
        if (Test-Path $RequestedPath) { return (Resolve-Path $RequestedPath).Path }
        throw "Inno Setup compiler not found at requested path: $RequestedPath"
    }

    $command = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }

    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace(${env:ProgramFiles(x86)})) {
        $candidates += (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe")
    }
    if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        $candidates += (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe")
    }
    $localAppData = [Environment]::GetFolderPath("LocalApplicationData")
    if (-not [string]::IsNullOrWhiteSpace($localAppData)) {
        $candidates += (Join-Path $localAppData "Programs\Inno Setup 6\ISCC.exe")
    }

    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) { return $candidate }
    }

    throw "ISCC.exe was not found. Install Inno Setup 6, or let GitHub Actions install it."
}

$sourceDir = (Resolve-Path $PackageDirectory).Path
$outputDir = $distRoot.FullName
$issPath = Join-Path $PSScriptRoot "StadiaX-WindowsNative.iss"
$iscc = Find-InnoSetupCompiler $InnoSetupCompiler

$requiredFiles = @(
    "StadiaX.exe",
    "VERSION.txt",
    "README-WINDOWS-NATIVE.md",
    "Install-Prerequisites.ps1",
    "Test-StadiaX.ps1",
    "LICENSE.txt",
    "assets\StadiaX-WindowsNative.ico",
    "assets\StadiaX-WindowsNative-icon.png",
    "assets\StadiaControllerCutout.png",
    "assets\ATTRIBUTION.md",
    "dependencies\HidHide_1.5.230_x64.exe",
    "dependencies\USBip-0.9.8.0-x64.exe",
    "dependencies\VIIPER\viiper.exe",
    "dependencies\VIIPER\licenses.txt",
    "dependencies\THIRD-PARTY-NOTICES.txt"
)
foreach ($relativePath in $requiredFiles) {
    $path = Join-Path $sourceDir $relativePath
    if (-not (Test-Path $path)) {
        throw "Windows Native installer source is incomplete. Missing: $relativePath"
    }
}

$setupPath = Join-Path $outputDir "$outputPrefix-$safeVersion-Setup.exe"
$setupHashPath = "$setupPath.sha256"
if (Test-Path $setupPath) { Remove-Item -LiteralPath $setupPath -Force }
if (Test-Path $setupHashPath) { Remove-Item -LiteralPath $setupHashPath -Force }

Write-Host "Building Windows Native installer from $sourceDir"
& $iscc `
    "/DMyAppVersion=$safeVersion" `
    "/DMyAppName=$appName" `
    "/DMyAppId=$appId" `
    "/DMyInstallDirName=$appName" `
    "/DMyShortcutName=$appName" `
    "/DMyOutputPrefix=$outputPrefix" `
    "/DSourceDir=$sourceDir" `
    "/DOutputDir=$outputDir" `
    $issPath

if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup build failed with exit code $LASTEXITCODE"
}

if (-not (Test-Path $setupPath)) {
    throw "Windows Native installer was not created: $setupPath"
}

$hash = Get-FileHash -Algorithm SHA256 -Path $setupPath
"$($hash.Hash)  $(Split-Path -Leaf $setupPath)" | Set-Content -Encoding ASCII -Path $setupHashPath

Write-Host "Windows Native installer: $setupPath"
Write-Host "SHA256:                   $setupHashPath"
