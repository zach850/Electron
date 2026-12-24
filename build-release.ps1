<#
.SYNOPSIS
    Builds clean win-x64 release artifacts for Electron — Ultra-Light Native Gaming Control Center:
    1) Framework-Dependent Portable ZIP (~2.3 MB compressed, requires .NET 9 Desktop Runtime)
    2) Optionally signs outputs with local CN=Electron cert if present
    (Pass -IncludeStandalone to also build the zero-prerequisite single-file EXE.)
#>
param(
    [switch]$IncludeStandalone
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root 'Electron.Windows.csproj'
$dist = Join-Path $root 'dist'
$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
$dotnet = if ($dotnetCmd) { $dotnetCmd.Source } else { 'C:\Program Files\dotnet\dotnet.exe' }
$signScript = Join-Path $root 'sign-local.ps1'

New-Item -ItemType Directory -Force -Path $dist | Out-Null
$portableDir = Join-Path $dist 'portable'
if (Test-Path $portableDir) { Remove-Item $portableDir -Recurse -Force }

Write-Host "1/2 Building Framework-Dependent Portable Build (win-x64)..." -ForegroundColor Cyan
& $dotnet publish $proj -c Release -r win-x64 --self-contained false -o $portableDir

$hasLocalCert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue |
    Where-Object { $_.Subject -eq 'CN=Electron' -and $_.NotAfter -gt (Get-Date) }
if ($hasLocalCert -and (Test-Path $signScript)) {
    & $signScript -Files @(
        (Join-Path $portableDir 'Electron.exe'),
        (Join-Path $portableDir 'Electron.dll')
    )
}

$zipPath = Join-Path $dist 'Electron-v1.0.0-Portable-win-x64.zip'
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path "$portableDir\*" -DestinationPath $zipPath -Force

if ($IncludeStandalone) {
    Write-Host "2/2 Building Standalone Single-File Executable (win-x64)..." -ForegroundColor Cyan
    $standaloneDir = Join-Path $dist 'standalone'
    if (Test-Path $standaloneDir) { Remove-Item $standaloneDir -Recurse -Force }
    & $dotnet publish $proj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $standaloneDir
    $standaloneOut = Join-Path $dist 'Electron-v1.0.0-Standalone-win-x64.exe'
    Copy-Item (Join-Path $standaloneDir 'Electron.exe') $standaloneOut -Force
    if ($hasLocalCert -and (Test-Path $signScript)) {
        & $signScript -Files @($standaloneOut)
    }
}

Write-Host "`nRelease artifacts ready in $dist :" -ForegroundColor Green
Get-ChildItem "$dist\*.zip", "$dist\*.exe" -ErrorAction SilentlyContinue |
    Select-Object Name, @{N='MB';E={[math]::Round($_.Length/1MB,2)}} |
    Format-Table -AutoSize
