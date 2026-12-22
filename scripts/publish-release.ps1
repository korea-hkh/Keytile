param(
    [switch]$SelfContained,
    [string]$Version = "1.3.0"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot "src\Keytile.App\Keytile.App.csproj"
$publishRoot = Join-Path $repoRoot "publish"
$modeTag = if ($SelfContained) { "self-contained" } else { "framework-dependent" }
$outDir = Join-Path $publishRoot "win-x64"
$zipPath = Join-Path $publishRoot "Keytile-v$Version-win-x64-$modeTag.zip"

if (Test-Path $outDir) {
    Remove-Item $outDir -Recurse -Force
}
New-Item -ItemType Directory -Path $publishRoot -Force | Out-Null

Write-Host "[1/3] Publishing Keytile v$Version ($modeTag)..." -ForegroundColor Cyan
$scFlag = if ($SelfContained) { "true" } else { "false" }

dotnet publish $csproj `
    -c Release `
    -r win-x64 `
    --self-contained $scFlag `
    -p:PublishSingleFile=false `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $outDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

Write-Host "[2/3] Creating portable ZIP: $zipPath" -ForegroundColor Cyan
if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}
Compress-Archive -Path (Join-Path $outDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

Write-Host "[3/3] Checking Inno Setup compiler (ISCC.exe)..." -ForegroundColor Cyan
$isccCandidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
    "${env:LOCALAPPDATA}\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1

if ($iscc) {
    $issPath = Join-Path $repoRoot "installer\Keytile.iss"
    & $iscc "/DAppVersion=$Version" "/DPublishDir=$outDir" $issPath
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC failed with exit code $LASTEXITCODE"
    }
    Write-Host "Installer created under $publishRoot" -ForegroundColor Green
} else {
    Write-Host "Inno Setup 6 not found. Portable ZIP is ready at: $zipPath" -ForegroundColor Yellow
    Write-Host "To build the Program Files installer, install Inno Setup 6 and run: ISCC.exe installer\Keytile.iss" -ForegroundColor Yellow
}
