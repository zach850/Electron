<#
.SYNOPSIS
    One-line installer & uninstaller for Electron (https://github.com/zach850/Electron).
.EXAMPLE
    irm https://raw.githubusercontent.com/zach850/Electron/main/install.ps1 | iex
.EXAMPLE
    .\install.ps1 -Uninstall
#>
param(
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$repo = 'zach850/Electron'
$installDir = Join-Path $env:LOCALAPPDATA 'Electron'
$shortcutPath = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Electron.lnk'

if ($Uninstall) {
    Write-Host "Uninstalling Electron..." -ForegroundColor Yellow
    Get-Process -Name Electron,PresentMon -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    schtasks /Delete /TN "ElectronGamingAutoStart" /F 2>$null | Out-Null
    Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "ElectronGaming" -ErrorAction SilentlyContinue
    if (Test-Path $shortcutPath) { Remove-Item $shortcutPath -Force }
    if (Test-Path $installDir) { Remove-Item $installDir -Recurse -Force }
    Write-Host "Electron removed. (Settings remain in $env:LOCALAPPDATA\ElectronNative if you reinstall later.)" -ForegroundColor Green
    return
}

Write-Host "Installing Electron from github.com/$repo ..." -ForegroundColor Cyan

# 1. Check .NET 9 Desktop Runtime (required for the ~2.3 MB portable build)
$hasNet9Desktop = $false
try {
    $runtimes = & dotnet --list-runtimes 2>$null
    if ($runtimes -match 'Microsoft\.WindowsDesktop\.App 9\.') { $hasNet9Desktop = $true }
} catch { }

if (-not $hasNet9Desktop) {
    Write-Host ".NET 9 Windows Desktop Runtime not detected. Installing via winget..." -ForegroundColor Yellow
    try {
        winget install --id Microsoft.DotNet.DesktopRuntime.9 --silent --accept-package-agreements --accept-source-agreements
    } catch {
        Write-Host "Could not auto-install .NET 9 Desktop Runtime via winget." -ForegroundColor Red
        Write-Host "Please install it from: https://dotnet.microsoft.com/en-us/download/dotnet/9.0 (Windows Desktop Runtime x64)" -ForegroundColor Yellow
    }
}

# 2. Fetch latest release metadata from GitHub
$headers = @{ 'User-Agent' = 'Electron-Installer/1.0' }
$release = Invoke-RestMethod -Uri "https://api.github.com/repos/$repo/releases/latest" -Headers $headers
$asset = $release.assets | Where-Object { $_.name -like '*Portable-win-x64.zip' } | Select-Object -First 1

if (-not $asset) {
    throw "Could not find a Portable-win-x64.zip asset in the latest release ($($release.tag_name))."
}

$zipTemp = Join-Path $env:TEMP $asset.name
Write-Host "Downloading $($asset.name) ($([math]::Round($asset.size / 1MB, 2)) MB)..." -ForegroundColor Cyan
Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zipTemp -Headers $headers

# 3. Stop running instance if updating & extract cleanly
Get-Process -Name Electron,PresentMon -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
if (Test-Path $installDir) { Remove-Item $installDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $installDir | Out-Null
Expand-Archive -Path $zipTemp -DestinationPath $installDir -Force
Set-Content -Path (Join-Path $installDir 'version.txt') -Value $release.tag_name -NoNewline
Remove-Item $zipTemp -Force -ErrorAction SilentlyContinue

# 4. Create Start Menu shortcut so Windows Search & Taskbar pinning work out of the box
$exePath = Join-Path $installDir 'Electron.exe'
$wsh = New-Object -ComObject WScript.Shell
$sc = $wsh.CreateShortcut($shortcutPath)
$sc.TargetPath = $exePath
$sc.WorkingDirectory = $installDir
$sc.IconLocation = "$exePath,0"
$sc.Description = 'Electron — Ultra-Lightweight Native PC Gaming & GPU Control Center'
$sc.Save()

# 5. Ensure Electron opens automatically on Windows startup (Admin Task Scheduler when elevated, else HKCU Run)
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($isAdmin) {
    Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "ElectronGaming" -ErrorAction SilentlyContinue
    $taskXml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <Triggers><LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers>
  <Principals><Principal id="Author"><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context="Author"><Exec><Command>$exePath</Command><WorkingDirectory>$installDir</WorkingDirectory></Exec></Actions>
</Task>
"@
    $tmpXml = Join-Path $env:TEMP 'electron-autostart.xml'
    Set-Content -Path $tmpXml -Value $taskXml -Encoding Unicode
    schtasks /Create /TN "ElectronGamingAutoStart" /XML "$tmpXml" /F 2>$null | Out-Null
    Remove-Item $tmpXml -Force -ErrorAction SilentlyContinue
} else {
    Set-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "ElectronGaming" -Value "`"$exePath`"" -ErrorAction SilentlyContinue
}

Write-Host "`nElectron $($release.tag_name) installed to: $installDir" -ForegroundColor Green
Write-Host "Auto-start enabled — Electron will open automatically when Windows starts." -ForegroundColor Green
Write-Host "Start Menu shortcut created — press Win and search 'Electron' (right-click to Pin to Taskbar)." -ForegroundColor Green
Write-Host "Launching Electron..." -ForegroundColor Cyan
Start-Process -FilePath 'explorer.exe' -ArgumentList $shortcutPath
