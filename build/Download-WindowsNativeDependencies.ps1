[CmdletBinding()]
param(
    [string]$OutputDirectory
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repoRoot "dependencies"
}
$output = New-Item -ItemType Directory -Force -Path $OutputDirectory
New-Item -ItemType Directory -Force -Path (Join-Path $output.FullName "VIIPER") | Out-Null

$dependencies = @(
    @{
        Name = "HidHide_1.5.230_x64.exe"
        Url = "https://github.com/nefarius/HidHide/releases/download/v1.5.230.0/HidHide_1.5.230_x64.exe"
        Sha256 = "F4BBBCB82E6258641B887C74BC81C4C5F66E4AA811808DFC304347687B7605F6"
        Publisher = "Nefarius Software Solutions"
    },
    @{
        Name = "USBip-0.9.8.0-x64.exe"
        Url = "https://github.com/vadimgrn/usbip-win2/releases/download/v.0.9.8.0/USBip-0.9.8.0-x64.exe"
        Sha256 = "81F426741F7EE2ED991FEBE24A22DACA8400B6AE2F171054E3FB404897E15D39"
        Publisher = "Cloudyne Systems"
    },
    @{
        Name = "VIIPER\viiper.exe"
        Url = "https://github.com/Alia5/VIIPER/releases/download/v0.10.1/viiper-windows-amd64.exe"
        Sha256 = "813509C17016934E0ED9349C4FF03AB1AD8BA23503AA8C3A9C1B4120F4ABDD7F"
        Publisher = $null
    },
    @{
        Name = "VIIPER\licenses.txt"
        Url = "https://raw.githubusercontent.com/Alia5/VIIPER/v0.10.1/LICENSE.txt"
        Sha256 = "F24EE094842DC3347A7A06B71373573CE18F6DCB935C81E95623723EE22E6CA6"
        Publisher = $null
    }
)

foreach ($dependency in $dependencies) {
    $path = Join-Path $output.FullName $dependency.Name
    $valid = $false
    if (Test-Path -LiteralPath $path) {
        $valid = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -eq $dependency.Sha256
    }
    if (-not $valid) {
        $temporaryPath = "$path.download"
        Remove-Item -LiteralPath $temporaryPath -Force -ErrorAction SilentlyContinue
        Invoke-WebRequest -Uri $dependency.Url -OutFile $temporaryPath
        $actualHash = (Get-FileHash -LiteralPath $temporaryPath -Algorithm SHA256).Hash
        if ($actualHash -ne $dependency.Sha256) {
            Remove-Item -LiteralPath $temporaryPath -Force -ErrorAction SilentlyContinue
            throw "SHA-256 verification failed for $($dependency.Name)."
        }
        Move-Item -LiteralPath $temporaryPath -Destination $path -Force
    }

    if ($dependency.Publisher) {
        $signature = Get-AuthenticodeSignature -LiteralPath $path
        if ($signature.Status -ne [System.Management.Automation.SignatureStatus]::Valid -or
            $signature.SignerCertificate.Subject -notlike "*$($dependency.Publisher)*") {
            throw "Authenticode verification failed for $($dependency.Name): $($signature.Status)"
        }
    }
    Write-Host "Verified dependency: $($dependency.Name)"
}

@"
Bundled Windows Native dependencies

HidHide 1.5.230 - MIT
https://github.com/nefarius/HidHide/releases/tag/v1.5.230.0

VIIPER 0.10.1 standalone server - GPL-3.0
https://github.com/Alia5/VIIPER/releases/tag/v0.10.1
https://github.com/Alia5/VIIPER/tree/v0.10.1

VIIPER C# Client 0.10.1 - MIT
https://www.nuget.org/packages/Viiper.Client/0.10.1

usbip-win2 0.9.8.0 - BSD-2-Clause
https://github.com/vadimgrn/usbip-win2/releases/tag/v.0.9.8.0

The signed driver setup and the original VIIPER release files are included unchanged. Their SHA-256 hashes are pinned in build/Download-WindowsNativeDependencies.ps1.
"@ | Set-Content -LiteralPath (Join-Path $output.FullName "THIRD-PARTY-NOTICES.txt") -Encoding UTF8

Write-Host "Windows Native dependencies: $($output.FullName)"
