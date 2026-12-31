param(
    [switch]$SelfContained,
    [string]$Version
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue) -and (Test-Path "C:\Program Files\dotnet\dotnet.exe")) {
    $env:PATH = "C:\Program Files\dotnet;" + $env:PATH
}

$csprojPath = Join-Path $root "src\RK84Lighting.App\RK84Lighting.App.csproj"
$versionPropsPath = Join-Path $root "Directory.Build.props"
if ([string]::IsNullOrWhiteSpace($Version)) {
    if (-not (Test-Path $versionPropsPath)) {
        throw "Single-source version file not found at '$versionPropsPath'. Pass -Version or create Directory.Build.props with <Version>."
    }
    [xml]$propsXml = Get-Content $versionPropsPath
    $Version = ($propsXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "Missing <Version> element in '$versionPropsPath'."
    }
}
$Version = $Version.Trim().TrimStart('v', 'V')
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "Invalid semantic version '$Version'. Expected MAJOR.MINOR.PATCH (optional -prerelease)."
}

Write-Host "==> Building RK84 Lighting v$Version..." -ForegroundColor Cyan

Write-Host "==> Running unit tests..." -ForegroundColor Cyan
dotnet test "$root\RK84Lighting.sln" -c Release "-p:Version=$Version" --nologo
if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

$publishDir = Join-Path $root "publish\win-x64"
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

Write-Host "==> Publishing compact RK84Lighting (win-x64)..." -ForegroundColor Cyan
$sc = if ($SelfContained) { "true" } else { "false" }
$publishArgs = @(
    "publish", $csprojPath,
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", $sc,
    "-p:Version=$Version",
    "-p:PublishSingleFile=true",
    "-p:PublishReadyToRun=true",
    "-p:SatelliteResourceLanguages=en",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-o", $publishDir,
    "--nologo"
)
if ($SelfContained) {
    $publishArgs += "-p:EnableCompressionInSingleFile=true"
}
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

$iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
if (-not $iscc) {
    $isccCandidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 7\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe"
    )
    $iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $iscc) {
    throw "Inno Setup 6.6+ (ISCC.exe) not found. Install via: winget install JRSoftware.InnoSetup"
}

Write-Host "==> Building compact Windows 11 dark-mode installer..." -ForegroundColor Cyan
$isccArgs = @("/DMyAppVersion=$Version", "$root\installer\RK84Lighting.iss")
for ($attempt = 1; $attempt -le 2; $attempt++) {
    & $iscc @isccArgs
    if ($LASTEXITCODE -eq 0) { break }
    if ($attempt -lt 2) { Start-Sleep -Milliseconds 700 }
}
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed." }

$pubBytes = (Get-ChildItem $publishDir -Recurse -File | Measure-Object Length -Sum).Sum
$pubCount = (Get-ChildItem $publishDir -Recurse -File).Count
Write-Host ("==> Installed payload: {0:N2} MB ({1} file(s))" -f ($pubBytes / 1MB), $pubCount) -ForegroundColor Green
Get-ChildItem "$root\dist" | Format-Table Name, @{Label="Size (MB)";Expression={[math]::Round($_.Length / 1MB, 2)}}, LastWriteTime
