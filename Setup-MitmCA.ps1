<#
.SYNOPSIS
    Generates (if missing) and trusts the mitmproxy Root CA certificate for local HTTPS interception.
    By default installs into CurrentUser\Root (interactive Windows prompt, no admin required).
    Use -MachineStore from an elevated prompt to also install into LocalMachine\Root.
#>
[CmdletBinding()]
param(
    [switch]$MachineStore
)

$ErrorActionPreference = "Stop"
$mitmdump = "d:\GameDownload\BlueArchive\tools\mitm-venv\Scripts\mitmdump.exe"
$certDir = Join-Path $env:USERPROFILE ".mitmproxy"
$cerPath = Join-Path $certDir "mitmproxy-ca-cert.cer"

if (!(Test-Path $mitmdump)) {
    throw "mitmdump not found at $mitmdump"
}

if (!(Test-Path $cerPath)) {
    Write-Host "Generating mitmproxy CA certificate in $certDir ..." -ForegroundColor Cyan
    $p = Start-Process -FilePath $mitmdump -ArgumentList "-p", "18089", "--set", "termlog_verbosity=error" -PassThru -WindowStyle Hidden
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline -and !(Test-Path $cerPath)) {
        Start-Sleep -Milliseconds 300
    }
    if (!$p.HasExited) { $p.Kill() }
    if (!(Test-Path $cerPath)) {
        throw "Failed to generate $cerPath"
    }
}

Write-Host "Certificate ready: $cerPath" -ForegroundColor Green

if ($MachineStore) {
    Write-Host "Installing into LocalMachine\Root (requires Administrator)..." -ForegroundColor Yellow
    & certutil.exe -addstore Root $cerPath
} else {
    Write-Host "Installing into CurrentUser\Root (confirm the Windows security dialog if shown)..." -ForegroundColor Yellow
    & certutil.exe -user -addstore Root $cerPath
}
exit $LASTEXITCODE
