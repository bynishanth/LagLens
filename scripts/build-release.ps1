param(
    [switch]$SkipTests,
    [switch]$SkipInstaller
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$version = "1.0.0"
$pubDir = Join-Path $root "publish\win-x64-selfcontained"
$relDir = Join-Path $root "releases"

Write-Host "==> LagLens Release Build v$version" -ForegroundColor Cyan

if (-not $SkipTests) {
    Write-Host "==> Running Release tests..." -ForegroundColor Cyan
    dotnet test "$root\LagLens.sln" -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "Tests failed." }
}

if (Test-Path $pubDir) { Remove-Item $pubDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $relDir | Out-Null

Write-Host "==> Publishing self-contained win-x64 executable..." -ForegroundColor Cyan
dotnet publish "$root\src\LagLens.App\LagLens.App.csproj" `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -o $pubDir --nologo
if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

# Portable ZIP
$zipPath = Join-Path $relDir "LagLens-$version-win-x64-portable.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Write-Host "==> Creating portable ZIP: $zipPath" -ForegroundColor Cyan
Copy-Item "$root\LICENSE","$root\PRIVACY.md","$root\THIRD_PARTY_NOTICES.md","$root\README.md" -Destination $pubDir -Force -ErrorAction SilentlyContinue
Compress-Archive -Path "$pubDir\*" -DestinationPath $zipPath -Force

# Installer (Inno Setup 6)
if (-not $SkipInstaller) {
    $iscc = @(
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1

    if ($iscc) {
        Write-Host "==> Building Windows installer with Inno Setup: $iscc" -ForegroundColor Cyan
        & $iscc "$root\installer\LagLens.iss"
        if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed." }
    } else {
        Write-Warning "Inno Setup (ISCC.exe) not found; skipping installer build."
    }
}

Write-Host "==> Release artifacts:" -ForegroundColor Green
Get-ChildItem $relDir | Select-Object Name, @{N='SizeMB';E={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize
