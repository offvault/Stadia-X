[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$OutputDirectory,
    [switch]$CopyToRoot,
    [switch]$FrameworkDependent,
    [switch]$IncludeSdlReference
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$project = Join-Path $repoRoot "src\StadiaX.ControlCenter\StadiaX.ControlCenter.csproj"
if (-not (Test-Path $project)) {
    throw "C# control center project not found: $project"
}

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repoRoot "artifacts\csharp-control-center"
}

$selfContained = if ($FrameworkDependent) { "false" } else { "true" }

$dotnetCandidates = @(
    (Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1),
    (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe")
) | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -Unique

$dotnet = $dotnetCandidates | Where-Object {
    $sdks = & $_ --list-sdks 2>$null
    $LASTEXITCODE -eq 0 -and $sdks
} | Select-Object -First 1

if (-not $dotnet) {
    throw "A .NET SDK is required to build the C# control center."
}

& $dotnet publish $project `
    --configuration $Configuration `
    --runtime win-x64 `
    --self-contained $selfContained `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:PublishTrimmed=false `
    -p:DebugType=embedded `
    --output $OutputDirectory

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

if ($IncludeSdlReference) {
    $stage = Join-Path $repoRoot "artifacts\sdl-reference"
    $archive = Join-Path $stage "SDL2-2.32.10-win32-x64.zip"
    $dbBase = "https://raw.githubusercontent.com/gabomdq/SDL_GameControllerDB/8d9fefd7b810f2541f78cc7a8ccbd185bc84c7a5"
    $files = @(
        @{ Uri = "https://www.libsdl.org/release/SDL2-2.32.10-win32-x64.zip"; File = $archive; Hash = "6CF9706EEFD0A4A06DC764007934D428AFAF029FABDD408A9E646048C91E18FB" },
        @{ Uri = "$dbBase/gamecontrollerdb.txt"; File = (Join-Path $stage "gamecontrollerdb.txt"); Hash = "DD4DD9DCB458AA4FBFD9B37CCDD4884B1E2E258EDF8A16C3C4DF3E77AC5174A0" },
        @{ Uri = "$dbBase/LICENSE"; File = (Join-Path $stage "LICENSE-SDL_GameControllerDB.txt"); Hash = "97F35B302B361680EC1E891E95D2D52097BB95ABFF361434916D99DC1305F127" }
    )
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    foreach ($file in $files) {
        if (-not (Test-Path -LiteralPath $file.File) -or (Get-FileHash -LiteralPath $file.File).Hash -ne $file.Hash) {
            Invoke-WebRequest -Uri $file.Uri -OutFile $file.File
        }
        if ((Get-FileHash -LiteralPath $file.File).Hash -ne $file.Hash) {
            throw "SDL reference dependency hash mismatch: $($file.File)"
        }
    }
    Expand-Archive -LiteralPath $archive -DestinationPath $stage -Force
    $destination = Join-Path $OutputDirectory "dependencies\SDL2"
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    if ($CopyToRoot) {
        $rootSdl = Join-Path $repoRoot "dependencies\SDL2"
        New-Item -ItemType Directory -Path $rootSdl -Force | Out-Null
    }
    foreach ($name in @("SDL2.dll", "README-SDL.txt", "gamecontrollerdb.txt", "LICENSE-SDL_GameControllerDB.txt")) {
        Copy-Item -LiteralPath (Join-Path $stage $name) -Destination $destination -Force
        if ($CopyToRoot) {
            Copy-Item -LiteralPath (Join-Path $stage $name) -Destination $rootSdl -Force
        }
    }
}

if ($CopyToRoot) {
    $exe = Join-Path $OutputDirectory "StadiaX.exe"
    if (-not (Test-Path $exe)) {
        throw "Published executable not found: $exe"
    }
    Copy-Item -LiteralPath $exe -Destination (Join-Path $repoRoot "StadiaX.exe") -Force
}

Write-Host "C# Control Center: $OutputDirectory"
