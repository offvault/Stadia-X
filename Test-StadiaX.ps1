[CmdletBinding()]
param(
    [switch]$AllowMissingBinaries,
    [switch]$Json
)

$ErrorActionPreference = "Continue"
Set-StrictMode -Version 2.0

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$logDir = Join-Path $root "logs"
if (-not (Test-Path $logDir)) {
    New-Item -ItemType Directory -Force -Path $logDir | Out-Null
}

$results = New-Object System.Collections.Generic.List[object]

function Add-Result {
    param(
        [string]$Name,
        [string]$State,
        [string]$Details
    )

    [void]$results.Add([pscustomobject]@{
        Name = $Name
        State = $State
        Details = $Details
    })
}

function Test-UsbipDriverInstalled {
    $servicePath = "HKLM:\SYSTEM\CurrentControlSet\Services\usbip2_ude"
    $clientPath = Join-Path ${env:ProgramFiles} "USBip\usbip.exe"
    if (-not (Test-Path -LiteralPath $servicePath) -or -not (Test-Path -LiteralPath $clientPath)) {
        return $false
    }
    $version = $null
    return [version]::TryParse((Get-Item -LiteralPath $clientPath).VersionInfo.FileVersion, [ref]$version) -and
        $version -ge [version]"0.9.8.0"
}

function Test-HidHideInstalled {
    $path = Join-Path ${env:ProgramFiles} "Nefarius Software Solutions\HidHide\x64\HidHideCLI.exe"
    return Test-Path -LiteralPath $path
}

function Get-Sha256 {
    param([Parameter(Mandatory = $true)][string]$Path)

    $stream = [System.IO.File]::OpenRead($Path)
    $algorithm = [System.Security.Cryptography.SHA256]::Create()
    try {
        return [System.BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace("-", "")
    } finally {
        $algorithm.Dispose()
        $stream.Dispose()
    }
}

$requiredFiles = @(
    "Test-StadiaX.ps1",
    "VERSION.txt",
    "README-WINDOWS-NATIVE.md",
    "Install-Prerequisites.ps1",
    "stadia_buttons.ini",
    "LICENSE.txt",
    "assets\StadiaX-WindowsNative.ico",
    "assets\StadiaX-WindowsNative-icon.png",
    "assets\StadiaControllerCutout.png",
    "assets\ATTRIBUTION.md",
    "dependencies\SDL2\SDL2.dll",
    "dependencies\SDL2\README-SDL.txt",
    "dependencies\SDL2\gamecontrollerdb.txt",
    "dependencies\SDL2\LICENSE-SDL_GameControllerDB.txt",
    "dependencies\THIRD-PARTY-NOTICES.txt"
)

foreach ($relativePath in $requiredFiles) {
    $path = Join-Path $root $relativePath
    Add-Result "File: $relativePath" ($(if (Test-Path $path) { "OK" } else { "MISSING" })) ($(if (Test-Path $path) { $path } else { "Required file is missing" }))
}

foreach ($relativePath in @("StadiaX.exe")) {
    $path = Join-Path $root $relativePath
    if (Test-Path $path) {
        Add-Result "Runtime: $relativePath" "OK" $path
    } elseif ($AllowMissingBinaries) {
        Add-Result "Runtime: $relativePath" "WARN" "Missing, but allowed for source/package dry run"
    } else {
        Add-Result "Runtime: $relativePath" "MISSING" "Build or download the release runtime artifact"
    }
}

$dependencies = @(
    @{
        Path = "dependencies\HidHide_1.5.230_x64.exe"
        Sha256 = "F4BBBCB82E6258641B887C74BC81C4C5F66E4AA811808DFC304347687B7605F6"
    },
    @{
        Path = "dependencies\USBip-0.9.8.0-x64.exe"
        Sha256 = "81F426741F7EE2ED991FEBE24A22DACA8400B6AE2F171054E3FB404897E15D39"
    },
    @{
        Path = "dependencies\VIIPER\viiper.exe"
        Sha256 = "813509C17016934E0ED9349C4FF03AB1AD8BA23503AA8C3A9C1B4120F4ABDD7F"
    }
)
foreach ($dependency in $dependencies) {
    $path = Join-Path $root $dependency.Path
    if (-not (Test-Path -LiteralPath $path)) {
        Add-Result "Dependency: $($dependency.Path)" "MISSING" "Bundled pinned dependency is missing"
        continue
    }

    $actualHash = Get-Sha256 -Path $path
    Add-Result "Dependency: $($dependency.Path)" ($(if ($actualHash -eq $dependency.Sha256) { "OK" } else { "MISSING" })) ($(if ($actualHash -eq $dependency.Sha256) { "Pinned SHA-256 verified" } else { "SHA-256 mismatch" }))
}

Add-Result "usbip-win2 driver" ($(if (Test-UsbipDriverInstalled) { "OK" } else { "WARN" })) "Setup installs the bundled driver and requests one restart when needed; Start retains a repair fallback"
Add-Result "HidHide driver" ($(if (Test-HidHideInstalled) { "OK" } else { "WARN" })) "Setup installs the bundled driver; Start retains a repair fallback"

$runtimePath = Join-Path $root "StadiaX.exe"
if (Test-Path -LiteralPath $runtimePath) {
    try {
        $process = Start-Process -FilePath $runtimePath -ArgumentList "--internal-self-test" -WindowStyle Hidden -PassThru
        if (-not $process.WaitForExit(60000)) {
            try { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue } catch {}
            Add-Result "Internal runtime self-test" "MISSING" "Timed out after 60 seconds"
        } else {
            Add-Result "Internal runtime self-test" ($(if ($process.ExitCode -eq 0) { "OK" } else { "MISSING" })) "Exit code $($process.ExitCode)"
        }
        $process.Dispose()
    } catch {
        Add-Result "Internal runtime self-test" "MISSING" $_.Exception.Message
    }
} elseif ($AllowMissingBinaries) {
    Add-Result "Internal runtime self-test" "WARN" "Skipped because StadiaX.exe is absent in a source-only check"
}

$missing = @($results | Where-Object { $_.State -eq "MISSING" })
$warn = @($results | Where-Object { $_.State -eq "WARN" })
$overall = if ($missing.Count -gt 0) { "FAIL" } elseif ($warn.Count -gt 0) { "WARN" } else { "OK" }

$lines = New-Object System.Collections.Generic.List[string]
[void]$lines.Add("Stadia X Windows Native self-test")
[void]$lines.Add("Created: $(Get-Date -Format o)")
[void]$lines.Add("Root: $root")
[void]$lines.Add("Overall: $overall")
[void]$lines.Add("")
foreach ($result in $results) {
    [void]$lines.Add(("{0,-34} {1,-8} {2}" -f $result.Name, $result.State, $result.Details))
}

$textPath = Join-Path $logDir "self-test.txt"
Set-Content -Path $textPath -Encoding UTF8 -Value $lines

if ($Json) {
    $jsonPath = Join-Path $logDir "self-test.json"
    [pscustomobject]@{
        Created = Get-Date
        Root = $root
        Overall = $overall
        Results = $results
    } | ConvertTo-Json -Depth 5 | Set-Content -Path $jsonPath -Encoding UTF8
}

$lines | Write-Output
exit $(if ($missing.Count -gt 0) { 1 } else { 0 })
