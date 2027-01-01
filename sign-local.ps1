<#
.SYNOPSIS
    Creates (once) a local self-signed Authenticode certificate ("CN=Electron"),
    installs its public certificate into LocalMachine Root & TrustedPublisher
    so Windows UAC shows "Verified publisher: Electron" (blue banner), and
    signs the given target executable(s).
#>
param(
    [string[]]$Files = @(
        (Join-Path $PSScriptRoot 'bin\Release\net9.0-windows\Electron.exe'),
        (Join-Path $PSScriptRoot 'bin\Release\net9.0-windows\Electron.dll')
    ),
    [switch]$SkipIfNoCert,
    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'

# 1. Reuse or create local CodeSigning certificate in CurrentUser\My
$cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue |
    Where-Object { $_.Subject -eq 'CN=Electron' -and $_.NotAfter -gt (Get-Date) } |
    Sort-Object NotAfter -Descending |
    Select-Object -First 1

if (-not $cert) {
    if ($SkipIfNoCert) { return }
    if (-not $Quiet) { Write-Host "Creating local Code Signing certificate (CN=Electron)..." -ForegroundColor Cyan }
    $cert = New-SelfSignedCertificate `
        -Type CodeSigningCert `
        -Subject 'CN=Electron' `
        -FriendlyName 'Electron Gaming Local Signing' `
        -KeyAlgorithm RSA `
        -KeyLength 2048 `
        -HashAlgorithm SHA256 `
        -NotAfter (Get-Date).AddYears(5) `
        -CertStoreLocation 'Cert:\CurrentUser\My'
}

# 2. Ensure LocalMachine\Root & LocalMachine\TrustedPublisher trust the public cert (needed for Windows UAC blue banner + logo!)
$inRoot = Get-ChildItem Cert:\LocalMachine\Root -ErrorAction SilentlyContinue | Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
$inPub  = Get-ChildItem Cert:\LocalMachine\TrustedPublisher -ErrorAction SilentlyContinue | Where-Object { $_.Thumbprint -eq $cert.Thumbprint }

if ((-not $inRoot -or -not $inPub) -and -not $SkipIfNoCert) {
    $cerPath = Join-Path $env:TEMP 'electron-local-signing.cer'
    Export-Certificate -Cert $cert -FilePath $cerPath -Force | Out-Null

    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    $installCmd = "Import-Certificate -FilePath '$cerPath' -CertStoreLocation Cert:\LocalMachine\Root | Out-Null; Import-Certificate -FilePath '$cerPath' -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null"

    if ($isAdmin) {
        Invoke-Expression $installCmd
    } else {
        Write-Host "Installing public cert into Trusted Root & Trusted Publishers (accept UAC once)..." -ForegroundColor Yellow
        Start-Process -FilePath 'powershell.exe' -ArgumentList "-NoProfile -ExecutionPolicy Bypass -Command `"$installCmd`"" -Verb RunAs -Wait
    }
    Remove-Item $cerPath -Force -ErrorAction SilentlyContinue
}

# 3. Sign each target binary with SHA256 Authenticode (split comma-joined strings passed via powershell -File)
$expandedFiles = $Files | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim().Trim('"') } | Where-Object { $_ }
foreach ($f in $expandedFiles) {
    if (Test-Path $f) {
        try {
            $sig = Set-AuthenticodeSignature -FilePath $f -Certificate $cert -HashAlgorithm SHA256
            if (-not $Quiet) {
                Write-Host "Signed $(Split-Path -Leaf $f) -> $($sig.Status) ($($sig.SignerCertificate.Subject))" -ForegroundColor Green
            }
        } catch {
            if (-not $SkipIfNoCert) { throw }
        }
    }
}
