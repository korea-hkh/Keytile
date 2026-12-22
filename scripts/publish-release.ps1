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

Write-Host "[1/4] Publishing Keytile v$Version ($modeTag)..." -ForegroundColor Cyan
$scFlag = if ($SelfContained) { "true" } else { "false" }

dotnet publish $csproj `
    -c Release `
    -r win-x64 `
    --self-contained $scFlag `
    -p:Version=$Version `
    -p:PublishSingleFile=false `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $outDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

Write-Host "[2/4] Creating portable ZIP: $zipPath" -ForegroundColor Cyan
if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipStream = [System.IO.File]::Open($zipPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
try {
    $archive = New-Object System.IO.Compression.ZipArchive($zipStream, [System.IO.Compression.ZipArchiveMode]::Create, $false)
    try {
        $baseFull = (Resolve-Path $outDir).Path.TrimEnd('\') + '\'
        Get-ChildItem -Path $outDir -Recurse -File | ForEach-Object {
            $relPath = $_.FullName.Substring($baseFull.Length).Replace('\', '/')
            $entry = $archive.CreateEntry($relPath, [System.IO.Compression.CompressionLevel]::Optimal)
            $entryStream = $entry.Open()
            try {
                $srcStream = [System.IO.File]::Open($_.FullName, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete)
                try {
                    $srcStream.CopyTo($entryStream)
                } finally {
                    $srcStream.Dispose()
                }
            } finally {
                $entryStream.Dispose()
            }
        }
    } finally {
        $archive.Dispose()
    }
} finally {
    $zipStream.Dispose()
}

Write-Host "[3/4] Checking Inno Setup compiler (ISCC.exe)..." -ForegroundColor Cyan
$isccCandidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
    "${env:LOCALAPPDATA}\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
$setupExePath = Join-Path $publishRoot "Keytile-Setup-v$Version-x64.exe"

if ($iscc) {
    $issPath = Join-Path $repoRoot "installer\Keytile.iss"
    & $iscc "/DAppVersion=$Version" "/DPublishDir=$outDir" $issPath
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC failed with exit code $LASTEXITCODE"
    }
    Write-Host "Installer created: $setupExePath" -ForegroundColor Green
} else {
    Write-Host "Inno Setup 6 not found. Portable ZIP is ready at: $zipPath" -ForegroundColor Yellow
    Write-Host "To build the Program Files installer, install Inno Setup 6 and run: ISCC.exe installer\Keytile.iss" -ForegroundColor Yellow
}

Write-Host "[4/4] Generating SHA256SUMS.txt..." -ForegroundColor Cyan
$checksumTargets = @()
if (Test-Path $setupExePath) {
    $checksumTargets += $setupExePath
}
if (Test-Path $zipPath) {
    $checksumTargets += $zipPath
}

$checksumLines = foreach ($file in $checksumTargets) {
    $hash = (Get-FileHash -Path $file -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $(Split-Path -Leaf $file)"
}

$checksumPath = Join-Path $publishRoot "SHA256SUMS.txt"
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($checksumPath, (($checksumLines -join "`n") + "`n"), $utf8NoBom)
Write-Host "Checksums written: $checksumPath" -ForegroundColor Green
